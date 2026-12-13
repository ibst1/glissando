using Glissando.Host;
using Windows.Devices.Bluetooth.Advertisement;

namespace Glissando.Phone;

/// <summary>
/// All of this PC's screen satellites (phones, Raspberry Pis and other Linux machines): finds them over
/// Bluetooth, links to each, matches each to its entry in Settings.Satellites by the id in its hello, and stands
/// between them and the input code, which knows only "the phone": where the cursor crosses, the hub picks the
/// satellite at that edge, and from then on sends everything there until the pointer comes back.
/// Satellites announce themselves by the service UUID alone, and phones change their Bluetooth address every few
/// minutes, so a satellite is only known once it has logged in. One that turns out to be no entry's (another PC's,
/// or not added here) is let go at once, so the PC it belongs to can have it, and left alone for a while.
/// </summary>
public sealed class SatelliteHub : IDisposable
{
    private readonly Settings _s;
    private readonly InputCapture _capture;
    private readonly Client.InputInjector _injector;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Dictionary<ulong, PhoneLink> _links = [];
    private readonly Dictionary<ulong, long> _notMine = [];   // address -> until (TickCount64)
    private byte[]? _key;
    private Crypto? _sealer;
    private BluetoothLEAdvertisementWatcher? _watcher;

    // The satellite being driven, and where its edge is.
    private volatile PhoneLink? _active;
    private Rectangle _enteredFrom;
    private int _segment, _segments = 1;
    private volatile bool _viaPeer;   // it lies at the other PC's screen (FromPeer): _enteredFrom is in that PC's pixels

    /// <summary>The running hub, for the settings dialog to draw (null when no satellite is in use).</summary>
    public static SatelliteHub? Current { get; private set; }

    public event Action? StateChanged;
    /// <summary>A satellite's PhoneMirrorState (sharing its screen or not, and where), on its Bluetooth thread.</summary>
    public event Action<PhoneLink, byte[]>? MirrorStateReceived;

    internal void OnMirrorState(PhoneLink link, byte[] state) => MirrorStateReceived?.Invoke(link, state);

    internal void OnLayoutState(PhoneLink link) => StateChanged?.Invoke();

    /// <summary>The settings changed: every linked satellite hears where things stand around it now.</summary>
    public void SendLayouts()
    {
        foreach (var l in Linked()) l.SendLayout();
    }

    /// <summary>Opens pairing on the satellite of this entry for a computer beyond it, for three minutes.</summary>
    public bool PairBeyond(SatelliteScreen e)
    {
        if (LinkOf(e) is not { } link) return false;
        link.SendLayout(pairNow: true);
        return true;
    }

    /// <summary>The satellites linked now that are one of this PC's entries.</summary>
    public PhoneLink[] Linked() { lock (_gate) return _links.Values.Where(l => l.Authenticated && l.Entry != null).ToArray(); }
    public string Status { get; private set; } = "off";

    public SatelliteHub(Settings s, InputCapture capture, Client.InputInjector injector)
    {
        _s = s;
        _capture = capture;
        _injector = injector;
        _capture.PhoneCrossing = Cross;
        _capture.PhoneOutput += OnOutput;
        // The chain: the other PC drives this one, and this PC's cursor goes on over to a satellite.
        _injector.PhoneCrossing = Cross;
        _injector.PhoneOutput += OnOutput;
        Current = this;
    }

    public bool AnyLinked { get { lock (_gate) return _links.Values.Any(l => l.Entry != null && l.Authenticated); } }

    /// <summary>The live link of a settings entry (or of the dialog's copy of it), if it is linked now.</summary>
    public PhoneLink? LinkOf(SatelliteScreen e)
    {
        lock (_gate) return _links.Values.FirstOrDefault(l => l.Authenticated && l.Entry is { } x && x.Key == e.Key);
    }

    /// <summary>The name last heard from an entry's satellite, from the live settings (the dialog's copy may predate it).</summary>
    public string NameOf(SatelliteScreen e) => _s.Satellites.FirstOrDefault(x => x.Key == e.Key)?.Name ?? e.Name;

    public void Start()
    {
        if (_s.Satellites.Count == 0) { SetStatus("off"); return; }
        if (string.IsNullOrEmpty(_s.Passphrase)) { SetStatus("no passphrase"); return; }
        _ = Task.Run(() =>
        {
            _key = Crypto.DeriveKey(_s.Passphrase);
            _sealer = new Crypto(_key, isCentral: true, channel: 2);
            if (_cts.IsCancellationRequested) return;
            var w = _watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            w.AdvertisementFilter.Advertisement.ServiceUuids.Add(PhoneLink.Service);
            w.Received += (_, e) => Found(e.BluetoothAddress);
            w.Stopped += (_, e) => { if (!_cts.IsCancellationRequested) Log.Warn($"satellites: scanning stopped ({e.Error})"); };
            w.Start();
            SetStatus("looking");
        });
        _ = Task.Run(() => TickAsync(_cts.Token));
    }

    private async Task TickAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
            PhoneLink[] links;
            lock (_gate) links = _links.Values.ToArray();
            bool driving = _capture.RemotePhone || _injector.Relaying;
            foreach (var l in links) l.Tick(driving && l == _active);
            // Scanning keeps going only while some entry is not linked: a found satellite is connected to at once.
            if (_watcher is { } w && w.Status == BluetoothLEAdvertisementWatcherStatus.Stopped && Wanted() && !ct.IsCancellationRequested)
                try { w.Start(); } catch { }
        }
    }

    private bool Wanted()
    {
        lock (_gate) return _s.Satellites.Any(e => !_links.Values.Any(l => l.Entry == e));
    }

    private void Found(ulong address)
    {
        if (_key == null || _sealer == null || _cts.IsCancellationRequested) return;
        PhoneLink link;
        lock (_gate)
        {
            if (_links.ContainsKey(address)) return;
            if (_notMine.TryGetValue(address, out var until) && Environment.TickCount64 < until) return;
            if (!_s.Satellites.Any(e => !_links.Values.Any(l => l.Entry == e))) return;   // every entry has its link
            link = new PhoneLink(this, address, _key, _sealer);
            _links[address] = link;
        }
        _ = Task.Run(async () =>
        {
            SetStatus("connecting");
            // Not logged in within 15 s: not a satellite of ours (another passphrase), or not answering.
            _ = Task.Delay(TimeSpan.FromSeconds(15), _cts.Token).ContinueWith(_ =>
            {
                if (!link.Authenticated && !_cts.IsCancellationRequested) { NotMine(address, 2); link.Drop(); }
            }, TaskScheduler.Default);
            await link.RunAsync(_cts.Token);
            Gone(link);
        });
    }

    private void NotMine(ulong address, int minutes)
    {
        lock (_gate) _notMine[address] = Environment.TickCount64 + minutes * 60_000L;
    }

    /// <summary>A satellite logged in: which entry is it?</summary>
    internal void OnLoggedIn(PhoneLink link)
    {
        SatelliteScreen? entry;
        bool claimed = false;
        lock (_gate)
        {
            bool Taken(SatelliteScreen e) => _links.Values.Any(l => l != link && l.Entry == e);
            entry = _s.Satellites.FirstOrDefault(e => e.Id == link.Id && !Taken(e));
            if (entry == null && !_s.Satellites.Any(e => e.Id == link.Id))
            {
                // Added on the Screens tab and not yet found: the first satellite of ours to log in is it.
                entry = _s.Satellites.FirstOrDefault(e => e.Id == "" && !Taken(e));
                if (entry != null) { entry.Id = link.Id; claimed = true; }
            }
            if (entry != null)
            {
                link.Entry = entry;
                if (link.Name != "" && entry.Name != link.Name) { entry.Name = link.Name; claimed = true; }
            }
        }
        if (entry == null)
        {
            Log.Info($"satellite {link.Label}: not one of this PC's screens; letting it go");
            NotMine(link.Address, 10);
            link.Drop();
            return;
        }
        if (claimed) { try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); } }
        link.SendLayout();
        Log.Info($"satellite {link.Label}: at the {entry.Edge} edge of screen {(entry.Monitor == 0 ? "any" : entry.Monitor)}");
        SetStatus("linked");
    }

    private void Gone(PhoneLink link)
    {
        lock (_gate) { if (_links.TryGetValue(link.Address, out var l) && l == link) _links.Remove(link.Address); }
        if (_active == link)
        {
            _capture.ReleasePhone();
            _injector.EndRelay(null);
            _active = null;
        }
        bool was = link.Entry != null;
        link.Dispose();
        if (was) { Log.Info($"satellite {link.Label}: link down"); SetStatus("link lost"); }
        else StateChanged?.Invoke();
    }

    // ---- crossing ----

    /// <summary>The edges in use: each entry with its part of a shared edge (entries at the same edge of the same
    /// screen split it, in the order they were added).</summary>
    private (SatelliteScreen Entry, int Segment, int Segments)[] Places()
    {
        var list = _s.Satellites.ToArray();
        return list.Select(e =>
        {
            var same = list.Where(o => o.Edge == e.Edge && o.Monitor == e.Monitor && o.OnPeer == e.OnPeer).ToList();
            return (e, same.IndexOf(e), same.Count);
        }).ToArray();
    }

    private Crossing? Cross(Point p, int dx, int dy)
    {
        PhoneLink[] linked;
        lock (_gate) linked = _links.Values.Where(l => l.Authenticated && l.Entry != null).ToArray();
        if (linked.Length == 0) return null;
        foreach (var (e, seg, segs) in Places())
        {
            if (e.OnPeer) continue;   // at the other PC's screen: that PC says when (FromPeer)
            var link = linked.FirstOrDefault(l => l.Entry == e);
            if (link == null) continue;
            if (PhoneLink.FindCrossing(_capture.Layout.Mine, e.Monitor, e.Edge, p, dx, dy, out var from, seg, segs) is Crossing c)
            {
                _active = link;
                _viaPeer = false;
                _enteredFrom = from;
                _segment = seg;
                _segments = segs;
                return c;
            }
        }
        return null;
    }

    private void OnOutput(Frame f) => _active?.Output(f);

    /// <summary>The satellites lying at the other PC's screens and linked now, for Frame.PhonePlace; the tag is the
    /// entry's place in the list.</summary>
    public IReadOnlyList<PeerSatellite> PeerPlacements()
    {
        PhoneLink[] linked;
        lock (_gate) linked = _links.Values.Where(l => l.Authenticated && l.Entry != null).ToArray();
        var list = _s.Satellites;
        var out_ = new List<PeerSatellite>();
        foreach (var (e, seg, segs) in Places())
        {
            int tag = list.IndexOf(e);
            if (!e.OnPeer || tag < 0 || tag > 255 || !linked.Any(l => l.Entry == e)) continue;
            out_.Add(new PeerSatellite((byte)tag, e.Edge, e.Monitor, seg, segs));
        }
        return out_;
    }

    /// <summary>The other PC's cursor went over its edge to one of these satellites (Target.Y = its tag): drive it
    /// from here (<paramref name="driving"/>: this PC drove the other PC there), or relay the other PC's own mouse to
    /// it. False if it cannot be driven now.</summary>
    public bool FromPeer(Crossing c, bool driving)
    {
        var list = _s.Satellites;
        int tag = c.Target.Y;
        if (tag < 0 || tag >= list.Count || list[tag] is not { OnPeer: true } e) return false;
        PhoneLink? link;
        lock (_gate) link = _links.Values.FirstOrDefault(l => l.Authenticated && l.Entry == e);
        if (link == null) return false;
        var peer = _capture.Layout.Peer;
        int i = Array.FindIndex(peer, m => m.Number == e.Monitor);
        if (i < 0) return false;
        var place = Places().First(p => p.Entry == e);
        _active = link;
        _viaPeer = true;
        _enteredFrom = peer[i].Bounds;
        _segment = place.Segment;
        _segments = place.Segments;
        var enter = new Crossing(c.Dir, new Point(c.Target.X, 0));
        Log.Info($"satellite {link.Label}: entered from the other PC's screen {e.Monitor}{(driving ? "" : " (its own mouse)")}");
        return driving ? _capture.SwitchToPhone(enter) : _injector.StartPeerRelay(enter);
    }

    internal void OnReturn(PhoneLink link, ushort along)
    {
        if (link != _active || link.Entry is not { } e) return;
        var back = PhoneLink.ReturnCrossing(_enteredFrom, e.Edge, along, _segment, _segments);
        if (_capture.RemotePhone)
        {
            Log.Info($"satellite {link.Label}: pointer came back{(_viaPeer ? " onto the other PC's screen" : "")}");
            if (_viaPeer) _capture.SwitchToPeer(back); else _capture.OnPhoneReturn(back);
        }
        else if (_injector.Relaying) _injector.EndRelay(back);
    }

    private void SetStatus(string s)
    {
        Status = s;
        StateChanged?.Invoke();
    }

    /// <summary>One line for the tray menu.</summary>
    public string Describe()
    {
        if (_s.Satellites.Count == 0) return "Satellites: none";
        int linked;
        lock (_gate) linked = _links.Values.Count(l => l.Authenticated && l.Entry != null);
        var driving = (_capture.RemotePhone || _injector.Relaying) ? _active : null;
        return driving != null ? $"Driving {driving.Label}"
            : $"Satellites: {linked} of {_s.Satellites.Count} linked{(linked < _s.Satellites.Count ? $" ({Status})" : "")}";
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _watcher?.Stop(); } catch { }
        PhoneLink[] links;
        lock (_gate) { links = _links.Values.ToArray(); _links.Clear(); }
        foreach (var l in links) l.Dispose();
        _capture.ReleasePhone();
        _injector.EndRelay(null);
        _capture.PhoneOutput -= OnOutput;
        _injector.PhoneOutput -= OnOutput;
        _capture.PhoneCrossing = null;
        _injector.PhoneCrossing = null;
        if (Current == this) Current = null;
    }
}
