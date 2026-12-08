using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Glissando.Client;
using Glissando.Host;
using Glissando.Transport;

namespace Glissando;

public interface IClipboardAccess
{
    string? GetText();
    void SetText(string text);

    /// <summary>The clipboard's picture as PNG, or as JPEG if the PNG is over <paramref name="maxBytes"/>; null
    /// when there is no picture (or text is present, which travels instead) or it is too big even as JPEG.</summary>
    byte[]? GetImage(int maxBytes);

    /// <summary>Put an encoded picture (PNG or JPEG) on the clipboard.</summary>
    void SetImage(byte[] encoded);

    /// <summary>Files and folders copied (or, <paramref name="move"/>, cut) in Explorer; null when there are none.</summary>
    string[]? GetFiles(out bool move) { move = false; return null; }

    /// <summary>Put files on the clipboard as Explorer does, so Ctrl+V pastes (or, cut, moves) them.</summary>
    void SetFiles(string[] paths, bool move) { }
}

/// <summary>
/// Ties transport, crypto, handshake, keepalive and both input halves together. Both PCs run the
/// same code: whichever PC's own cursor crosses an edge that leads to the other takes control.
/// </summary>
public sealed class Session : IDisposable
{
    public event Action? StateChanged;
    /// <summary>The other PC runs another build (its name, its version). Once per version it reports.</summary>
    public event Action<string, string>? VersionMismatch;
    private string? _mismatchSeen;

    /// <summary>Raised when placement or the peer's monitors were adopted from the other PC (settings already saved).</summary>
    public event Action? SettingsChanged;

    /// <summary>The other PC asked to see this PC's screen numbers (Identify on its Screens tab). Raised on the
    /// receive thread.</summary>
    public event Action? IdentifyRequested;
    /// <summary>Win+Alt+M meant for this PC (pressed here, or on the other PC with its keyboard typing here):
    /// mirror this PC's active window, or stop. Raised on the hook or a receive thread.</summary>
    public event Action? MirrorHotkey;

    /// <summary>The other PC's hello came in another protocol version (until one in ours does).</summary>
    private volatile bool _peerTooOld;

    /// <summary>Ask the other PC to show its screen numbers on its screens. Null when sent, else why not, for the dialog.</summary>
    public string? SendIdentify()
    {
        if (Authenticated)
        {
            Enqueue(Frame.Identify());
            return null;
        }
        // Linked but not talking: a build from before Identify (hello version 9) cannot show numbers either.
        return _peerTooOld
            ? "The other PC runs an older Glissando: give it this build (dist\\Glissando.exe) to show its numbers too."
            : "The other PC is not linked: only this PC's numbers.";
    }

    public string TransportStatus { get; private set; } = "starting";
    public bool Linked => _channel.IsLinked;
    public bool Authenticated { get; private set; }
    public string PeerName { get; private set; } = "";

    /// <summary>The other PC's build id from its Hello, e.g. "0.3.8+1a2b3c4".</summary>
    public string PeerVersion { get; private set; } = "";

    /// <summary>The newer build the other PC has downloaded and waits to restart into ("" = none, or it never said).</summary>
    public string PeerPendingUpdate { get; private set; } = "";

    /// <summary>The other PC has a newer build ready than this PC runs: fetch it too, so both restart together.</summary>
    public event Action<string>? PeerUpdateReady;

    /// <summary>The other PC's tray restarts both PCs: restart this one too.</summary>
    public event Action? RestartRequested;

    public void RestartTogether()
    {
        Log.Info("restarting both PCs (from this PC's tray)");
        if (Authenticated) Send(new Frame(FrameType.RestartTogether, []));
    }
    private string _announcedUpdate = "";

    /// <summary>Tell the other PC which newer build this PC has ready (null: none), now and after every relink.</summary>
    public void AnnounceUpdate(string? version)
    {
        _announcedUpdate = version ?? "";
        if (Authenticated) Send(new Frame(FrameType.UpdateReady, Encoding.UTF8.GetBytes(_announcedUpdate)));
    }
    public bool Controlling => _capture.RemotePeer;
    public bool Controlled => _injector.Active;

    // ---- a phone at an edge of the other PC's screens ----
    // The phone talks to one PC only (the phone PC). Placed at the other PC's screen, that PC sees its cursor reach
    // the edge - driven from here, or by its own mouse - and says so with PhoneCross; the phone PC then drives the
    // phone (or relays the other PC's input to it), and the way back lands on the other PC's edge again.

    /// <summary>Satellite PC: its phones and Pis lying at the other PC's screens and linked now.</summary>
    public Func<IReadOnlyList<PeerSatellite>>? PhonePlacement { get; set; }

    /// <summary>Satellite PC: the other PC's cursor went over to a satellite (Target.X along its edge, Target.Y its
    /// tag); driving = this PC drove it there. True if the satellite took it.</summary>
    public Func<Crossing, bool, bool>? PeerPhoneReached { get; set; }

    /// <summary>The other PC's phones and Pis lying at edges of my screens, linked now.</summary>
    private volatile PeerSatellite[] _peerPhones = [];

    /// <summary>Tell the other PC where the phone lies, if on its screens (on change, and when linked).</summary>
    public void SendPhonePlace()
    {
        if (!Authenticated) return;
        Send(Frame.PhonePlace(PhonePlacement?.Invoke() ?? []));
    }

    /// <summary>The cursor goes over to one of the other PC's satellites here: Target.X along its edge, Target.Y its tag.</summary>
    private Crossing? PeerPhoneCrossing(MonitorRect[] mine, Point p, int dx, int dy)
    {
        foreach (var sat in _peerPhones)
            if (Phone.PhoneLink.FindCrossing(mine, sat.Monitor, sat.Edge, p, dx, dy, out _, sat.Segment, sat.Segments) is Crossing c)
                return new Crossing(c.Dir, new Point(c.Target.X, sat.Tag));
        return null;
    }

    /// <summary>User asked to keep the cursor on this PC (Win+Alt+K or the tray menu). Not persisted.</summary>
    public bool Locked { get; private set; }

    /// <summary>Latest measured round trip to the peer in milliseconds, 0 until a pong has arrived.</summary>
    public double RttMs { get; private set; }

    /// <summary>This PC's Windows session is locked (lock screen). Nothing is captured or injected meanwhile.</summary>
    public bool LocalLocked { get; private set; }

    /// <summary>The other PC reported its session locked; crossing over is pointless until it is unlocked.</summary>
    public bool PeerLocked { get; private set; }

    /// <summary>The other PC pings slowly because it is idle; allow it more silence before declaring it lost.</summary>
    public bool PeerPowerSaving { get; private set; }

    /// <summary>Nobody has touched the other PC's own mouse or keyboard for a minute (Status bit 4). Lets a
    /// pending update restart while the PCs are linked and one drives the other, which is nearly always.</summary>
    public bool PeerAway { get; private set; }

    /// <summary>Nobody has touched this PC's own mouse or keyboard for a minute; told to the peer.</summary>
    public bool LocalAway => Native.IdleMs() >= AwayMs;
    internal const uint AwayMs = 60_000;
    private bool _awaySent;

    /// <summary>What the other PC last said about its own Bluetooth (kept after the link drops: that is when it
    /// matters, the PC that cannot link is the one to fix), and when.</summary>
    public Transport.BleHealth.Verdict PeerBluetooth { get; private set; }
    private long _peerBluetoothAt;

    private bool _powerSaving;
    private int _detachPending;
    private long _lastDetachLog;

    private readonly Settings _s;
    private readonly IChannel _channel;
    private readonly InputCapture _capture;
    private readonly InputInjector _injector;
    private readonly IClipboardAccess _clipboard;
    // The windows this PC mirrors to the other one, by mirror id (the first byte of every mirror frame).
    private readonly Dictionary<byte, Mirror.MirrorSender> _mirrors = [];
    private readonly object _mirrorGate = new();
    private byte _lastMirrorId;
    private Crypto? _crypto;

    // The UDP pixel path (see UdpPixelLink): optional, beside BLE, with a crypto of its own nonce space.
    private readonly UdpPixelLink? _udp;
    private Crypto? _cryptoUdp;
    private long _lastUdpTick;

    /// <summary>True while mirror pixels can travel over the shared IP network instead of BLE.</summary>
    public bool UdpUp => _udp?.Up ?? false;

    /// <summary>The shared networks this PC is on, and whether the path may use each (tray menu).</summary>
    internal UdpPixelLink.NetworkHere[] NetworksHere => _udp == null ? [] : UdpPixelLink.NetworksHere;

    /// <summary>Mark or unmark a network as home (by its Windows name); takes effect at once.</summary>
    public void SetHomeNetwork(string name, bool home)
    {
        var list = _s.HomeNetworks;
        list.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        if (home) list.Add(name);
        UdpPixelLink.HomeNetworks = [.. list];
        Log.Info(home ? $"udp: \"{name}\" marked as a home network" : $"udp: \"{name}\" no longer a home network");
        _udp?.Refresh();
        StateChanged?.Invoke();
    }

    /// <summary>True while a network cable runs straight between the two PCs and answers: then everything but
    /// the control plane goes over it, ahead of Bluetooth (see <see cref="Enqueue"/>).</summary>
    public bool CableUp => _udp is { Up: true, Direct: true } && Authenticated;

    // When this PC's addresses last changed (0 = no change pending): the peer hears the new ones in a Hello a
    // moment later, once the burst of change events has settled.
    private long _addressesChangedAt;

    /// <summary>Raised on the receive thread with each incoming window-mirroring frame; the tray marshals it to
    /// the UI thread and into a MirrorReceiver.</summary>
    public event Action<Frame>? MirrorReceived;

    /// <summary>One of this program's own windows (a viewer of the other PC's window) was dragged over the edge
    /// to the PC it mirrors: the tray closes that mirror, so the original shows there again.</summary>
    public event Action<IntPtr, bool>? OwnWindowDraggedOut;   // the viewer, and whether this PC's own mouse carries it

    private volatile byte _carryId;
    private long _leftRemoteAt;   // the mirror whose viewer follows the pointer on the other PC, 0 if none

    /// <summary>A window was dragged over the edge to the other PC: mirror it there (hidden here), its viewer
    /// following the pointer until the drag ends. Windows cannot move a window between computers; this is how
    /// it looks as if they could.</summary>
    private void CarryOut(IntPtr hwnd, bool endsHere)
    {
        if (!Authenticated || hwnd == IntPtr.Zero) return;
        if (Mirror.WindowCapture.ProcessId(hwnd) == (uint)Environment.ProcessId) { OwnWindowDraggedOut?.Invoke(hwnd, endsHere); return; }
        if (!IsMirroring(hwnd) && !StartMirror(hwnd)) return;
        Mirror.MirrorSender? m;
        lock (_mirrorGate) m = _mirrors.Values.FirstOrDefault(x => x.Hwnd == hwnd);
        if (m == null) return;
        Log.Info($"mirror #{m.Id}: \"{m.Title}\" dragged over the edge; its viewer follows the pointer on {PeerName}");
        if (endsHere) _carryId = m.Id;   // the drop happens on this PC's mouse: we say when (see HeldButtonReleasedWhileRemote)
        m.PauseForCarry(true);
        Send(Frame.MirrorCarry(m.Id, true));
    }

    /// <summary>A viewer here, carried back over the edge to the PC it mirrors: that PC gets the window back under
    /// its pointer; with this PC's own mouse doing the drag, its held button goes along so the drag goes on.</summary>
    public void CarryHome(byte id, bool endsHere)
    {
        Send(Frame.MirrorDropped(id, home: true));
        if (endsHere) _capture.TransferHeldButton(1);
    }

    /// <summary>The viewer on the other PC was dropped (home = false) or dragged back here (home = true).</summary>
    private void OnMirrorDropped(byte id, bool home)
    {
        Mirror.MirrorSender? m;
        lock (_mirrorGate) _mirrors.TryGetValue(id, out m);
        if (m == null) return;
        m.PauseForCarry(false);
        if (!home) return;
        Log.Info($"mirror #{m.Id}: \"{m.Title}\" dragged back to this PC; the window takes the pointer again");
        var h = m.Hwnd;
        StopMirror(h);
        Mirror.MirrorTarget.PlaceUnderCursor(h);
        // Dragged home with this PC's own mouse (it was controlling the other PC): its button is still held, but
        // Windows here never saw it go down. Press it for Windows now, on the title bar under the pointer; the
        // real release then ends the drag.
        if (_capture.PhysicalLeftDown && !Native.IsDown(Native.VK_LBUTTON))
            Native.Send(Native.Mouse(Native.MOUSEEVENTF_LEFTDOWN));
    }

    /// <summary>True while this PC is mirroring at least one of its windows to the other PC.</summary>
    public bool Mirroring { get { lock (_mirrorGate) return _mirrors.Count > 0; } }

    private Mirror.MirrorSender[] Mirrors { get { lock (_mirrorGate) return [.. _mirrors.Values]; } }

    /// <summary>The windows mirrored now, with their titles, oldest first.</summary>
    public (IntPtr Hwnd, string Title)[] MirroredWindows => Mirrors.OrderBy(m => m.Id).Select(m => (m.Hwnd, m.Title)).ToArray();

    public bool IsMirroring(IntPtr hwnd) => Mirrors.Any(m => m.Hwnd == hwnd);

    /// <summary>True while this window is mirrored and invisible on this PC.</summary>
    public bool MirrorHidden(IntPtr hwnd) => Mirrors.Any(m => m.Hwnd == hwnd && m.Hidden);

    /// <summary>Start mirroring the given window to the peer, beside any already mirrored. False if it already is.</summary>
    public bool StartMirror(IntPtr hwnd)
    {
        Mirror.MirrorSender m;
        lock (_mirrorGate)
        {
            if (_mirrors.Values.Any(x => x.Hwnd == hwnd)) return false;
            // Ids go round 1..255 rather than restarting at 1, so a late frame of a mirror just stopped is never
            // taken for a new one (the viewer also ignores an id for a few seconds after its End).
            byte id = _lastMirrorId;
            do id = (byte)(id == 255 ? 1 : id + 1); while (_mirrors.ContainsKey(id));
            _lastMirrorId = id;
            m = new Mirror.MirrorSender(hwnd, id, () => { lock (_mirrorGate) return _mirrors.Count; }, Enqueue, () => Volatile.Read(ref _queued),
                slowLink: !_channel.IsCentral, hide: _s.HideMirroredWindow, udpUp: () => UdpUp, sendUdp: SendUdp, cableUp: () => CableUp);
            m.Gone += gone => StopMirror(gone.Hwnd);
            _mirrors[id] = m;
        }
        m.Start();
        // The window's DalSegno identity goes along, so the DalSegno on the other PC places the mirror under it
        // (DalSegnoLink). Asked off this thread: DalSegno may be the one waiting here (a /mirror rule).
        byte mid = m.Id;
        _ = Task.Run(() =>
        {
            try
            {
                string identity = DalSegnoLink.IdentityOf(hwnd);
                if (identity.Length == 0) return;
                Log.Info($"mirror #{mid}: DalSegno identity \"{identity}\"");
                for (int i = 0; i < 3; i++) Enqueue(Frame.MirrorIdentity(mid, identity)); // redundant, like MirrorBegin
            }
            catch (Exception ex) { Log.Warn("DalSegno identity: " + ex.Message); }
        });
        // Started with the other PC's mouse over here (the tray menu clicked from there): that mouse goes on
        // driving this PC, so the window it just hid must not catch its clicks.
        if (_injector.Active) { Mirror.WindowHider.SetClickThrough(true); Mirror.WindowHider.StepAside(); }
        Log.Info($"mirror #{m.Id}: started for window {hwnd:X} \"{m.Title}\"");
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Viewer side: an interaction with the mirror (pointer, click, wheel, key) for the source PC.</summary>
    public void SendMirrorInput(Frame f)
    {
        if (!Authenticated) return;
        // Pasting into a mirror pastes the other PC's clipboard: bring it this PC's first (V or Insert going down;
        // SendClipboard skips an unchanged one). Queued ahead of the key, so it is there when the key lands.
        if (_s.SyncClipboard && f.Type == FrameType.MirrorKey && f.Payload.Length >= 6 && (f.Payload[5] & 1) == 0
            && f.U16(1) is 0x56 or 0x2D)
            SendClipboard();
        Send(f);
    }

    public void StopMirror(IntPtr hwnd)
    {
        Mirror.MirrorSender? m;
        lock (_mirrorGate)
        {
            m = _mirrors.Values.FirstOrDefault(x => x.Hwnd == hwnd);
            if (m != null) _mirrors.Remove(m.Id);
        }
        if (m == null) return;
        m.Stop();
        Log.Info($"mirror #{m.Id}: stopped");
        StateChanged?.Invoke();
    }

    public void StopAllMirrors()
    {
        foreach (var m in Mirrors) StopMirror(m.Hwnd);
    }
    private readonly Channel<Frame> _queue = Channel.CreateUnbounded<Frame>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _myNonce = new byte[16];
    private byte[]? _peerNonce; // the peer's last Hello nonce: a new one means a new Hello from it
    private long _lastPeer, _lastSend, _lastHello, _lastMoveSend;
    private long _lastSendOk, _lastRawRx;   // the link itself carries packets each way (whatever they hold)

    // Sender statistics, logged every 2 s while this PC controls the other one: where does the time go when
    // driving lags? Glissando's own queue growing means SendAsync is slow (the stack makes us wait); a short
    // queue with fast sends and a long round trip means the stack takes packets faster than the radio sends
    // them (2026-10-06: RS -> LU lagged up to 3.5 s whichever PC was central).
    private int _stMoves, _stKeys, _stOther, _stFailed, _stMaxQueued, _stBytes, _stPackets, _stBatched;

    private void CountSent(FrameType t) { lock (_relGate) CountSentLocked(t); }
    private void CountSentLocked(FrameType t)
    {
        if (t == FrameType.MouseMove) _stMoves++;
        else if (t is FrameType.Key or FrameType.TypedKey or FrameType.MouseButton) _stKeys++;
        else _stOther++;
    }
    private double _stSendMs, _stMaxSendMs;
    private long _stSince = Stopwatch.GetTimestamp();
    // The receiving side of the same question: how long does applying a frame take here (decrypting it and,
    // above all, SendInput, which waits on every low-level input hook on this PC)?
    private int _rxN, _rxSlow;

    /// <summary>Longest wait for the UI thread (which runs our own low-level hooks) since the last stats line;
    /// measured by the tray.</summary>
    public static int UiLagMaxMs;
    private double _rxMs, _rxMaxMs;
    private bool _noAuthExplained;
    private long _lastPong, _lastLivePing, _lastOneWayReconnect;   // is the peer HEARING us? see TimerLoop
    private int _pingsSincePong;
    private long _linkedSince;   // when the current link came up, for the stuck-handshake watchdog
    private long _lastActivePing, _lastRttLog, _lastPeriodicHello, _lastOffCheck;
    private uint _lastOff;
    private string _lastHelloSummary = "";
    private double _lastRttLogged;
    private int _queued;
    private byte _clipId;
    private string? _lastClipboardSent;
    private readonly Dictionary<byte, (byte total, byte[]?[] chunks)> _clipIn = [];
    private string _setupKey = "";
    private uint _lastStaleView, _lastOtherDesk;
    private long _refusedPlacement = -1;

    /// <summary>The screen setup changed (start, displays added or removed, the peer's monitors arrived): bring
    /// in the placement remembered for it, or remember the current one for a setup seen for the first time.</summary>
    private void ReconcilePlacement(string why)
    {
        var mine = Layout.MyMonitors();
        // Screens turned off (Layout.OffScreens) have not moved: nothing to put back.
        if (why != "start" && Layout.OffScreens() == 0 && RestoreArrangement(mine)) return;
        var key = Layout.SetupKey(mine, PeerName ?? "", _s.OtherMonitorList);
        bool peerSwapped = false;
        string? borrowed = null;
        if (!Authenticated && !_s.Placements.ContainsKey(key))
        {
            // The other PC is not here to say what it has: go by this PC's screens (see DeskForMyScreens).
            var desk = Layout.DeskForMyScreens(_s.Placements.Select(kv => (kv.Key, kv.Value.Name, kv.Value.Updated)), mine, PeerName ?? "");
            if (desk != null && Layout.TryParseSetupKey(desk, out _, out var nameThere, out var peerThere))
            {
                peerSwapped = !peerThere.SequenceEqual(_s.OtherMonitorList);
                _s.OtherMonitorList = peerThere;
                // Only the other PC's side comes from that desk; this PC's screens are as they stand. Taking the
                // whole key filed a rearrangement made while the other PC was away under the old arrangement, and
                // every start moved the screens back to it (2026-10-21).
                key = Layout.SetupKey(mine, nameThere, peerThere);
                borrowed = desk;
            }
        }
        if (key == _setupKey) return;
        var previous = _setupKey;
        _setupKey = key;
        // A remembered placement that puts the other PC's screens on top of ours was never right for this desk (one
        // taken from the other PC before Layout.IsUsable was checked, 2026-12-03): forget it and place afresh.
        if (_s.Placements.TryGetValue(key, out var remembered) && !Layout.IsUsable(mine, _s.OtherMonitorList, new Point(remembered.PeerX, remembered.PeerY),
                Layout.ParseShifts(mine, remembered.MyShifts), Layout.ParseShifts(_s.OtherMonitorList, remembered.PeerShifts)))
        {
            Log.Info($"screen setup ({why}): the placement remembered for this desk, other PC at ({remembered.PeerX},{remembered.PeerY}), puts its screens on top of this PC's or beside none; forgetting it");
            _s.Placements.Remove(key);
        }
        if (_s.RecallPlacement(key, out bool changed))
        {
            Log.Info($"screen setup ({why}): recalled placement, other PC at ({_s.PeerX},{_s.PeerY}){(changed ? "" : " (as now)")}");
            _s.MarkUsed(key);
            try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
            if (!changed && !peerSwapped) return;
            RebuildLayout();
            SettingsChanged?.Invoke();
            if (Linked) SendHello();
        }
        else if (Layout.IsCompleteSetupKey(key))
        {
            // Not seen in this exact arrangement. If exactly one remembered desk has the same physical screens
            // on both PCs, it is almost certainly this desk (a monitor renumbered or nudged): take its placement.
            // With several candidates, do not guess - keep the current placement and let the Desks tab offer them -
            // unless the other PC's side was just borrowed from one of them (DeskForMyScreens chose it).
            var matches = _s.Placements.Keys.Where(k => k != key && Layout.SameScreens(k, key)).ToArray();
            // Straight from a desk with the same screens (a screen renumbered when a PC restarted, nudged by Windows,
            // or rearranged from the Screens tab): this is still that desk, and the placement in use - the newest -
            // carries over. A remembered desk's placement may be months old: taking it on a renumbering moved the
            // other PC out of the corner it had just been put in, and sent that over as if it were the edit
            // (2026-10-17).
            bool sameDeskAsBefore = Layout.IsCompleteSetupKey(previous) && Layout.SameScreens(previous, key);
            string? pick = matches.Length == 1 ? matches[0] : borrowed != null && matches.Contains(borrowed) ? borrowed : null;
            // No remembered desk with these screens on each PC, but one where all of them stood - some plugged into
            // the other PC then: they have not moved, so neither has the other PC (see Layout.PlaceByPanels).
            if (pick == null && !sameDeskAsBefore
                && Layout.PlaceByPanels(_s.Placements.Where(kv => kv.Key != key).Select(kv => (kv.Key, new Point(kv.Value.PeerX, kv.Value.PeerY), kv.Value.PeerShifts, kv.Value.MyShifts, kv.Value.Updated)),
                    mine, _s.OtherMonitorList) is { } placed)
            {
                var (byPanels, fromDesk) = placed;
                var from = _s.Placements[fromDesk];
                // As an edit made now: a placement the other PC carried here from another desk must not win over it.
                _s.PeerX = byPanels.X; _s.PeerY = byPanels.Y; _s.PlacementUpdated = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), from.Updated);
                _s.PeerShifts = ""; _s.MyShifts = "";
                _s.RememberPlacement(key);
                try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
                Log.Info($"screen setup ({why}): new, but every screen here stood at a remembered desk{(from.Name != "" ? $" (\"{from.Name}\")" : "")}: placing the other PC by them, at ({byPanels.X},{byPanels.Y})");
                RebuildLayout();
                SettingsChanged?.Invoke();
                if (Linked) SendHello();
                return;
            }
            if (pick != null && !sameDeskAsBefore)
            {
                var only = _s.Placements[pick];
                // Same panels, moved (rearranged in Display settings, perhaps from Glissando's own Screens tab): the
                // other PC still stands beside the panel it stood beside, so carry the placement by that panel.
                var carriedOrigin = Layout.CarryPlacement(new Point(only.PeerX, only.PeerY), pick, key) ?? new Point(only.PeerX, only.PeerY);
                carriedOrigin = Layout.MakeUsable(mine, _s.OtherMonitorList, carriedOrigin, Layout.ParseShifts(mine, only.MyShifts), Layout.ParseShifts(_s.OtherMonitorList, only.PeerShifts));
                _s.PeerX = carriedOrigin.X; _s.PeerY = carriedOrigin.Y; _s.PlacementUpdated = only.Updated;
                _s.PeerShifts = only.PeerShifts; _s.MyShifts = only.MyShifts;
                _s.RememberPlacement(key);
                if (_s.Placements.TryGetValue(key, out var np)) np.Name = only.Name;
                try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
                Log.Info($"screen setup ({why}): new arrangement, but one remembered desk has the same screens on both PCs{(only.Name != "" ? $" (\"{only.Name}\")" : "")}: using its placement, other PC at ({_s.PeerX},{_s.PeerY})");
                RebuildLayout();
                SettingsChanged?.Invoke();
                if (Linked) SendHello();
            }
            // Remember a new desk only with the other PC linked: without it its monitor list is the last desk's,
            // and the placement in use belongs to that desk too.
            else if (_s.PeerX is int px && _s.PeerY is int py && (Authenticated || sameDeskAsBefore))
            {
                // The placement in use belongs to the previous desk. Coming from a provisional key (the other PC's
                // monitors just arrived) it is this desk's own; coming from another complete desk it is carried
                // over by a screen the two share - or, with none, not filed at all: the docked placement stored
                // as is under the laptop-alone desk put the other PC at a corner (2026-10-09).
                Point? carried = Layout.IsCompleteSetupKey(previous) ? Layout.CarryPlacement(new Point(px, py), previous, key) : new Point(px, py);
                if (carried is Point raw)
                    carried = Layout.MakeUsable(mine, _s.OtherMonitorList, raw, Layout.ParseShifts(mine, _s.MyShifts), Layout.ParseShifts(_s.OtherMonitorList, _s.PeerShifts));
                if (carried is not Point c)
                {
                    // The placement in use is another desk's: start from the default rather than leave its numbers
                    // standing against screens they were never meant for.
                    Log.Info($"screen setup ({why}): new, and not the previous desk with screens added or removed; not remembering a placement for it - place the other PC on the Screens tab");
                    _s.PeerX = null; _s.PeerY = null; _s.PeerShifts = ""; _s.MyShifts = "";
                    RebuildLayout();
                    SettingsChanged?.Invoke();
                    if (Linked) SendHello();
                    return;
                }
                bool moved = c != new Point(px, py);
                _s.PeerX = c.X; _s.PeerY = c.Y;
                _s.RememberPlacement(key);
                if (sameDeskAsBefore && _s.Placements.TryGetValue(previous, out var was) && _s.Placements.TryGetValue(key, out var now) && now.Name == "")
                {
                    now.Name = was.Name;
                    now.NameUpdated = was.NameUpdated;
                }
                try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
                Log.Info($"screen setup ({why}): new; remembering " + (moved ? $"the placement carried over from the previous desk, other PC at ({c.X},{c.Y})" : "the current placement") + " for it"
                    + (sameDeskAsBefore ? " (same screens as the desk before)" : matches.Length > 1 ? $" ({matches.Length} remembered desks have the same screens - pick one on the Desks tab)" : ""));
                if (!moved) return;
                RebuildLayout();
                SettingsChanged?.Invoke();
                if (Linked) SendHello();
            }
        }
    }

    private string _restoreTried = "";
    private long _restoreTriedAt;

    /// <summary>This PC's screens came back in another arrangement than when last in use (Windows after sleep):
    /// put them back in Windows. True when a move was made; the display change it causes brings the restored
    /// arrangement back here, and its desk with it. Tried once per arrangement a minute, so a Windows that will not
    /// take it cannot loop.</summary>
    private bool RestoreArrangement(MonitorRect[] mine)
    {
        var moves = Layout.ArrangementToRestore(_s.Placements.Select(kv => (kv.Key, kv.Value.Used != 0 ? kv.Value.Used : kv.Value.Updated)), mine, _setupKey);
        if (moves == null) return false;
        string sig = Layout.MonitorSignature(mine);
        long now = Environment.TickCount64;
        if (sig == _restoreTried && now - _restoreTriedAt < 60_000) return false;
        _restoreTried = sig; _restoreTriedAt = now;
        Log.Info("screen setup: this PC's screens are back, but not where they were when last in use; moving them back in Windows: "
            + string.Join(", ", moves.Select(m => $"{m.Number}@({m.TopLeft.X},{m.TopLeft.Y})")));
        var error = DisplayArrangement.Apply(moves);
        if (error == null) return true;
        Log.Warn("display arrangement: " + error);
        return false;
    }

    public Session(Settings s, IChannel channel, InputCapture capture, InputInjector injector, IClipboardAccess clipboard)
    {
        _s = s;
        _channel = channel;
        _capture = capture;
        _injector = injector;
        _injector.AnyPhysicalKeyDown = capture.AnyPhysicalKeyDown;
        _clipboard = clipboard;
        // Do not start controlling while the peer is still feeding us injected moves: right after it hands
        // control back, its trailing moves land on our return edge, and reading that injected cursor as our
        // own would start a crossing war. This clears within ~150 ms of the peer's last frame, so a real
        // handover (the peer has actually stopped) stays responsive.
        _capture.CanEnter = () => Authenticated && _s.CaptureEnabled && !Locked && !LocalLocked && !PeerLocked
            && !_injector.Active && !PeerRecentlyInjected();
        // Every state change (link, authentication, control, lock, settings) re-evaluates where the keyboard goes,
        // as does the first movement of this PC's own mouse while the keys are away (raised only then, not per move).
        StateChanged += UpdateKeyForwarding;
        _capture.LocalMouseWhileForwarding += () => { UpdateKeyForwarding(); StateChanged?.Invoke(); };
        // The other PC's keyboard follows the mouse used last, but cannot see this PC's mouse at home: a touch of
        // its own touchpad while typing took its keys back for good, until this mouse visited it again (RS's
        // mouse, LU's keyboard, 2026-12-08). Tell it when this mouse is used here, at most once a second.
        // Every modifier is let go when the keyboard switches PC (Sebastian, 2026-12-08), here and over there.
        _capture.KeysSwitched += toPeer => KeyboardSwitched(toPeer ? "keys to the other PC" : "keys back here", tellPeer: !toPeer);
        _capture.EnteredRemote += () => KeyboardSwitched("controlling the other PC", tellPeer: false);
        _capture.LeftRemote += () => KeyboardSwitched("control of the other PC ended", tellPeer: true);
        _capture.ForwardedWinOnlyHeld = () => _injector.ForwardedWinOnlyHeld;
        _capture.ForwardedWinUsed += _injector.MarkWinUsed;
        _capture.LocalMouseWhilePointerAway += () =>
        {
            PointerBackHere();
            if (!Authenticated || Locked || LocalLocked || PeerLocked) return;
            _capture.EnterWherePeerCursorIs();
        };
        _capture.LocalMouseUsed += () =>
        {
            long now = Stopwatch.GetTimestamp();
            // Not when the pointer is over there: this mouse is about to drive it there (OnePointer).
            if (_capture.PointerAway) return;
            if (!Authenticated || !_s.KeyboardFollowsCursor || now - _ownMouseSentAt < Stopwatch.Frequency) return;
            _ownMouseSentAt = now;
            Send(Frame.OwnMouse());
        };

        if (s.UdpMirror)
        {
            try
            {
                UdpPixelLink.AllowDomainNetworks = s.NetworkAtWork;
                UdpPixelLink.HomeNetworks = [.. s.HomeNetworks];
                _udp = new UdpPixelLink();
                _udp.Received += OnUdpReceived;
                _udp.UpChanged += up => { if (!up) Log.Info("udp: mirror pixels back on BLE"); StateChanged?.Invoke(); };
                _udp.DirectChanged += direct =>
                {
                    Log.Info(direct ? "cable: a cable runs straight to the other PC; input, mirror and clipboard go over it ahead of Bluetooth"
                                    : "cable: gone; back on the network path or Bluetooth");
                    StateChanged?.Invoke();
                };
                _udp.AddressesChanged += () => Interlocked.Exchange(ref _addressesChangedAt, Stopwatch.GetTimestamp());
                Log.Info($"udp: pixel path listening on port {_udp.LocalPort}");
            }
            catch (Exception ex) { Log.Warn("udp: pixel path unavailable: " + ex.Message); _udp = null; }
        }

        _printOut = new Printing.PrintSender(Enqueue, SendUdpOnly, () => Volatile.Read(ref _queued), () => Authenticated, () => RttMs);
        _printOut.ProgressChanged += () => StateChanged?.Invoke();
        _printOut.Finished += (job, ok, message) => PrintFinished?.Invoke(job, ok, message);
        _printIn = new Printing.PrintReceiver(() => _s.AcceptPrintJobs, Enqueue);
        _printIn.Notice += (text, error) => PrintNotice?.Invoke(text, error);
        _files.Notice += (text, error) => PrintNotice?.Invoke(text, error);
        _printIn.FileArrived = _files.Arrived;
        _files.ClipboardFilesReady += (batch, top, move) =>
        {
            try { _clipboard.SetFiles(top, move); }
            catch (Exception ex) { Log.Warn("clipboard files write: " + ex.Message); }
        };
        _files.CutPasted += batch =>
        {
            var p = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p, batch);
            Send(new Frame(FrameType.FileCutDone, p));
        };
    }

    // ---- printing on the other PC (see Printing.PrintFrames) ----

    private readonly Printing.PrintSender _printOut;
    private readonly Printing.PrintReceiver _printIn;
    private readonly Printing.FileTransfer _files = new();

    /// <summary>Files and folders for Downloads\Glissando on the other PC (tray menu, Send to).</summary>
    public int SendFiles(IEnumerable<string> items, bool fromOutbox = false, string? root = null)
    {
        var jobs = Printing.FileTransfer.DownloadJobs(items, fromOutbox, root);
        foreach (var j in jobs) _printOut.Add(j);
        return jobs.Count;
    }
    private byte _printersId;
    private (byte id, byte[]?[] chunks)? _printersIn;

    /// <summary>The other PC's printers, from its Printers frames since it was last authenticated: its default
    /// ("" if none) and all of them (none: it does not take print jobs). Null: it has not said (an older build).</summary>
    public (string Default, string[] All)? PeerPrinters { get; private set; }

    /// <summary>Raised when PeerPrinters changes (on the receive thread).</summary>
    public event Action? PeerPrintersChanged;

    /// <summary>A file sent to the other PC to print was printed there (true) or not, with the reason.</summary>
    public event Action<Printing.PrintJob, bool, string>? PrintFinished;

    /// <summary>A job from the other PC was printed here or failed: (text, is an error).</summary>
    public event Action<string, bool>? PrintNotice;

    /// <summary>The file being sent to the other PC's printer and how far it has got ("" when none).</summary>
    public string PrintProgress => _printOut.Progress;

    public int PrintsPending => _printOut.Pending;

    /// <summary>Print a PDF or a picture on the other PC; printer "" = its default.</summary>
    public void Print(Printing.PrintJob job) => _printOut.Add(job);

    /// <summary>Tell the other PC this PC's printers again (after "print here" was switched on or off).</summary>
    public void AnnouncePrinters() { if (Authenticated) _ = Task.Run(SendPrinters); }

    private void SendPrinters()
    {
        try
        {
            var (def, all) = _s.AcceptPrintJobs ? Printing.DocumentPrinter.Printers() : ("", []);
            byte id = ++_printersId;
            foreach (var f in Printing.PrintFrames.Printers(id, def, all)) Enqueue(f);
            Log.Info(_s.AcceptPrintJobs ? $"printers sent: {all.Length}, default \"{def}\"" : "printers sent: none (printing from the other PC is off)");
        }
        catch (Exception ex) { Log.Warn("listing printers: " + ex.Message); }
    }

    // ---- DalSegno's rules (DalSegnoLink) ----

    private byte _dalSegnoRulesId;
    private (byte id, byte[]?[] chunks)? _dalSegnoRulesIn;

    /// <summary>The other PC's DalSegno rules arrived whole (on the receive thread).</summary>
    public event Action<string>? PeerDalSegnoRules;

    /// <summary>The other PC was authenticated: the link is up (on the thread that authenticated it).</summary>
    public event Action? AuthenticatedNow;

    /// <summary>Send this PC's DalSegno rules, as DalSegno handed them over, to the other PC. False when unlinked.</summary>
    public bool SendDalSegnoRules(string text)
    {
        if (!Authenticated) return false;
        try
        {
            byte id = ++_dalSegnoRulesId;
            int n = 0;
            foreach (var f in Frame.DalSegnoRules(id, text)) { Enqueue(f); n++; }
            Log.Info($"DalSegno rules sent to {PeerName}: {text.Length} characters in {n} frame(s)");
            return true;
        }
        catch (Exception ex) { Log.Warn("DalSegno rules: " + ex.Message); return false; }
    }

    private void ReceiveDalSegnoRules(Frame f)
    {
        if (f.Payload.Length < 3) return;
        byte id = f.Payload[0], index = f.Payload[1], total = f.Payload[2];
        if (total == 0 || index >= total) return;
        if (_dalSegnoRulesIn is not { } cur || cur.id != id || cur.chunks.Length != total)
            _dalSegnoRulesIn = cur = (id, new byte[]?[total]);
        cur.chunks[index] = f.Payload[3..];
        if (cur.chunks.Any(c => c == null)) return;
        _dalSegnoRulesIn = null;
        string text = Encoding.UTF8.GetString(cur.chunks.SelectMany(c => c!).ToArray());
        Log.Info($"DalSegno rules from {PeerName}: {text.Length} characters");
        PeerDalSegnoRules?.Invoke(text);
    }

    private void ReceivePrinters(Frame f)
    {
        if (f.Payload.Length < 3) return;
        byte id = f.Payload[0], index = f.Payload[1], total = f.Payload[2];
        if (total == 0 || index >= total) return;
        if (_printersIn is not { } cur || cur.id != id || cur.chunks.Length != total)
            _printersIn = cur = (id, new byte[]?[total]);
        cur.chunks[index] = f.Payload[3..];
        if (cur.chunks.Any(c => c == null)) return;
        _printersIn = null;
        var lines = Encoding.UTF8.GetString(cur.chunks.SelectMany(c => c!).ToArray()).Split('\n');
        PeerPrinters = lines.Length < 2 ? ("", []) : (lines[0], lines[1..]);
        Log.Info($"{PeerName} has {PeerPrinters.Value.All.Length} printer(s), default \"{PeerPrinters.Value.Default}\"");
        PeerPrintersChanged?.Invoke();
    }

    /// <summary>A frame over UDP only; false when that path is not up (the caller then queues it on BLE).</summary>
    private bool SendUdpOnly(Frame f)
    {
        var c = _cryptoUdp;
        return c != null && _udp is { Up: true } && _udp.Send(c.Seal(f.Encode()));
    }

    /// <summary>A pixel frame for the peer: over UDP when that path is up, else queued on BLE like everything.</summary>
    private void SendUdp(Frame f)
    {
        var c = _cryptoUdp;
        if (c == null || _udp == null || !_udp.Up || !_udp.Send(c.Seal(f.Encode()))) Enqueue(f);
    }

    /// <summary>A datagram on the UDP path: only what decrypts with the session key counts, and the first one
    /// from an endpoint makes that endpoint the peer. Probes carry nothing; everything else is an app frame.</summary>
    private void OnUdpReceived(byte[] packet, System.Net.IPEndPoint from)
    {
        var c = _cryptoUdp;
        if (c == null || _udp == null) return;
        if (!c.Open(packet, out var plain)) return;
        if (!Frame.TryDecode(plain, out var f)) return;
        _udp.Confirm(from);
        _lastPeer = Stopwatch.GetTimestamp();
        if (f.Type == FrameType.UdpProbe) return;
        lock (_rxGate)
        {
            if (IsDuplicate(f)) return;
            HandleApp(f);
        }
    }

    /// <summary>"Keyboard follows the cursor": this PC's keys go to the other PC only while linked and
    /// authenticated, neither side locked, and the other PC's cursor not on this PC (then they type here).
    /// While this PC controls the other, the ordinary remote path carries the keys instead.</summary>
    private void UpdateKeyForwarding()
    {
        _capture.KeyboardFollowsCursor = _s.KeyboardFollowsCursor;
        _capture.ForwardKeys = _s.KeyboardFollowsCursor && Authenticated && !Locked && !LocalLocked && !PeerLocked && !_injector.Active
            && PeerMouseUsedLast();
    }

    /// <summary>The keyboard moved between the PCs: after a moment (a remapper lets go of what it made of a key
    /// first), release here every modifier this keyboard does not hold; and when the keys stop going to the other
    /// PC, have it do the same there.</summary>
    private void KeyboardSwitched(string why, bool tellPeer)
    {
        if (tellPeer && Authenticated && !_capture.ToPhone) Send(new Frame(FrameType.KeyboardLeft, []));
        Task.Delay(300).ContinueWith(_ => _injector.ReleaseModifiersOnSwitch(why, vk => _capture.PhysicallyHeld(vk)));
    }

    private const string PointerAwayOwner = "pointer on the other PC";

    /// <summary>The pointer is no longer (only) on the other PC: show this PC's own again.</summary>
    private void PointerBackHere()
    {
        if (!_capture.PointerAway) return;
        _capture.PointerAway = false;
        CursorHider.Restore(PointerAwayOwner);
    }

    // When the other PC's mouse was last heard from: its cursor arriving, moving here, or leaving.
    private long _lastPeerMouseTicks;
    private long _ownMouseSentAt;

    /// <summary>The keyboard follows the mouse used last. A mouse on this PC (2026-09-29: the user plugged one
    /// in and could no longer type on this PC) keeps the keys here from its first movement; the other PC's
    /// mouse, whose life at home this PC cannot see, takes them back with its next visit here. Neither used
    /// yet: the other PC's, which is what the setting is for.</summary>
    private bool PeerMouseUsedLast() => _lastPeerMouseTicks >= _capture.LastLocalMouseTicks;

    private bool PeerRecentlyInjected()
    {
        long t = _injector.LastInputTicks;
        return t != 0 && Stopwatch.GetTimestamp() - t < Stopwatch.Frequency * 150 / 1000;
    }

    /// <summary>Windows locked or unlocked this session.</summary>
    public void SetLocalLocked(bool locked)
    {
        if (LocalLocked == locked) return;
        LocalLocked = locked;
        Log.Info(locked ? "session locked" : "session unlocked");
        if (locked)
        {
            _capture.Release();
            _injector.Deactivate();
        }
        if (Authenticated) SendStatus();
        StateChanged?.Invoke();
    }

    private void SendStatus()
    {
        // bits 2-3: this PC's Bluetooth verdict (BleHealth), so the other PC can say which PC needs the cure
        // bit 4: nobody at this PC for a minute (older builds ignore it)
        _awaySent = LocalAway;
        byte flags = (byte)((LocalLocked ? 1 : 0) | (_powerSaving ? 2 : 0) | ((int)Transport.BleHealth.Current << 2) | (_awaySent ? 16 : 0));
        Send(new Frame(FrameType.Status, [flags]));
    }

    /// <summary>Ctrl+Alt+J: jump to the middle of the other PC's first screen without touching an edge.</summary>
    private void Jump()
    {
        var layout = _capture.Layout;
        if (layout.Peer.Length == 0) return;
        var m = layout.Peer.MinBy(p => p.Number == 0 ? int.MaxValue : p.Number).Bounds;
        var center = new Point(m.X + m.Width / 2, m.Y + m.Height / 2);
        _capture.EnterAt(new Crossing(Dir.Right, center));
    }

    /// <summary>Everything worth pasting into a bug report; the passphrase is masked.</summary>
    public string Diagnostics(string adapterInfo)
    {
        var layout = _capture.Layout;
        var sb = new StringBuilder();
        sb.AppendLine($"Glissando {Program.VersionLong} on {Environment.MachineName}, {Environment.OSVersion}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}; peer build: {(string.IsNullOrEmpty(PeerVersion) ? "unknown" : PeerVersion)}");
        sb.AppendLine($"Bluetooth: {adapterInfo}");
        sb.AppendLine($"Transport: {TransportStatus}; linked={Linked} role={(Linked ? (_channel.IsCentral ? "central" : "peripheral") : "-")} authenticated={Authenticated} peer='{PeerName}' rtt={RttMs:F0} ms");
        sb.AppendLine($"Bluetooth health: this PC {Transport.BleHealth.Describe(Transport.BleHealth.Current)}{(Transport.BleHealth.LastSign != "" ? $" (last sign: {Transport.BleHealth.LastSign})" : "")}; {PeerName} {Transport.BleHealth.Describe(PeerBluetooth)}");
        sb.AppendLine($"State: controlling={Controlling} controlled={Controlled} keysForwarded={_capture.ForwardKeys} locked={Locked} sessionLocked={LocalLocked} peerLocked={PeerLocked} powerSaving={_powerSaving} peerPowerSaving={PeerPowerSaving} idle={Native.IdleMs() / 1000} s");
        sb.AppendLine($"Counters: movesForwarded={Interlocked.Read(ref _capture.MovesForwarded)} rejectedPackets={Rejected} queued={Volatile.Read(ref _queued)} dedupSeen={_dedupSeen.Count}");
        sb.AppendLine(_udp == null ? "UDP pixel path: off" : $"UDP pixel path: port {_udp.LocalPort} up={_udp.Up} cable={_udp.Direct} peer={_udp.Peer?.ToString() ?? "-"} sent={_udp.SentBytes / 1024} kB received={_udp.ReceivedBytes / 1024} kB");
        sb.AppendLine($"Printing: acceptHere={_s.AcceptPrintJobs} peerPrinters={(PeerPrinters is { } pp ? $"{pp.All.Length}, default \"{pp.Default}\"" : "unknown")} folderPrinter=\"{_s.PrintPrinter}\" pending={PrintsPending} {PrintProgress}");
        sb.AppendLine($"Settings: ble={_s.Ble} capture={_s.CaptureEnabled} clipboard={_s.SyncClipboard} hideCursor={_s.HideCursorWhileControlling} powerSave={_s.PowerSaveWhenIdle} keepalive={_s.KeepaliveMs} timeout={_s.PeerTimeoutMs} passphrase={(string.IsNullOrEmpty(_s.Passphrase) ? "(empty)" : $"set, {_s.Passphrase.Length} chars")} placementUpdated={_s.PlacementUpdated}");
        sb.AppendLine($"Layout: peerOrigin={layout.PeerOrigin} virtualScreen={Layout.MyVirtualScreen()}");
        foreach (var m in layout.Mine) sb.AppendLine($"  mine #{m.Number}: {m.Bounds}");
        foreach (var m in layout.Peer) sb.AppendLine($"  peer #{m.Number}: {m.Bounds}");
        foreach (var s in layout.CrossingSegments()) sb.AppendLine($"  crossing: {s.Side}@{s.Fixed} {s.From}-{s.To}");
        sb.AppendLine("Log tail:");
        try
        {
            foreach (var line in File.ReadLines(Log.FilePath).TakeLast(60)) sb.AppendLine("  " + line);
        }
        catch (Exception ex) { sb.AppendLine("  (log unreadable: " + ex.Message + ")"); }
        return sb.ToString();
    }

    public void SetLocked(bool locked)
    {
        if (Locked == locked) return;
        Locked = locked;
        if (locked) _capture.Release();
        Log.Info(locked ? "cursor locked to this PC" : "cursor unlocked");
        StateChanged?.Invoke();
    }

    /// <summary>The machine is about to sleep: release the peer and the radio cleanly (see IChannel.Sleep).
    /// Must be quick - Windows gives suspend handlers a couple of seconds.</summary>
    public void Suspend()
    {
        Log.Info("system suspending; releasing the link and the radio");
        SayGoodbye();
        DrainSendQueue(300);
        SetAuthenticated(false);
        RttMs = 0;
        try { _channel.Sleep(); } catch (Exception ex) { Log.Warn("sleep: " + ex.Message); }
        StateChanged?.Invoke();
    }

    /// <summary>The machine woke up: Bluetooth state is suspect, so start the transport over and re-establish.</summary>
    public void Resume()
    {
        Log.Info("system resumed; re-establishing the link");
        SetAuthenticated(false);
        RttMs = 0;
        try { _channel.Wake(); } catch (Exception ex) { Log.Warn("wake: " + ex.Message); }
        StateChanged?.Invoke();
        _ = ResumeRecoveryAsync();
    }

    /// <summary>The Bluetooth radio can take several seconds to be usable after wake, and the peer is waking
    /// too, so a single reconnect races the radio and the two never find each other. Nudge the link every few
    /// seconds for about half a minute, until it is back.</summary>
    private async Task ResumeRecoveryAsync()
    {
        // The transport is starting from scratch after Wake(); give that 8 s before nudging it.
        try { await Task.Delay(8000, _cts.Token); } catch (OperationCanceledException) { return; }
        for (int i = 0; i < 12; i++)
        {
            if (_cts.IsCancellationRequested || (Linked && Authenticated)) return;
            // Only nudge a link that is DOWN. Nudging a link that was up but not yet authenticated restarted the
            // peripheral's advertising every 3 s, which kicked the central's fresh subscription each time and
            // kept the handshake from ever finishing after a wake (2026-09-15). A stuck-but-linked handshake is
            // the timer loop's job (15 s rule).
            if (!Linked) _channel.Reconnect();
            try { await Task.Delay(3000, _cts.Token); } catch (OperationCanceledException) { return; }
        }
    }

    public void Start()
    {
        // Bluetooth switched off: say so (BluetoothProblem); switched on again: start the link over now, not
        // after whatever backoff the failed attempts while it was off had built up.
        Transport.BluetoothRadio.Changed += on =>
        {
            StateChanged?.Invoke();
            if (!on) return;
            Log.Info("Bluetooth radio back on: starting the link over");
            try { _channel.Sleep(); _channel.Wake(); } catch (Exception ex) { Log.Warn("restart after radio on: " + ex.Message); }
        };
        _ = Transport.BluetoothRadio.StartAsync();
        Transport.BleHealth.Changed += () => { if (Authenticated) SendStatus(); StateChanged?.Invoke(); };
        ReconcilePlacement("start");
        _channel.Received += OnReceived;
        _channel.LinkChanged += OnLinkChanged;
        _channel.StatusChanged += st => { TransportStatus = st; StateChanged?.Invoke(); };

        _capture.Output += Send;
        _capture.EnteredRemote += () =>
        {
            if (_s.HideCursorWhileControlling) CursorHider.Hide();
            StateChanged?.Invoke();
            if (_capture.ToPhone) return;   // the phone takes neither the clipboard nor a dragged window
            // Off this thread: reading the clipboard waits for the UI thread, and this may be the input-hook thread.
            if (_s.SyncClipboard) Task.Run(SendClipboard);
            // Crossed while dragging a window by its title bar: the window goes along, as a mirror.
            // Win+drag (PowerToys) moves the window without Windows' move loop: the window under the pointer.
            var dragged = Mirror.WindowCapture.DraggedWindow();
            if (dragged == IntPtr.Zero) dragged = Mirror.WindowCapture.WinDraggedWindow();
            if (dragged != IntPtr.Zero) Task.Run(() => CarryOut(dragged, endsHere: true));
        };
        _capture.HeldButtonReleasedWhileRemote += b =>
        {
            byte id = _carryId;
            if (b != 1 || id == 0) return;
            _carryId = 0;
            Send(Frame.MirrorCarry(id, false));
        };
        _capture.LeftRemote += () =>
        {
            _leftRemoteAt = Environment.TickCount64;
            // The cursor is home: whatever this PC's mouse does now is meant for what it can see here, not for a
            // hidden mirrored window it drove a moment ago through the viewer on the other PC.
            if (Mirroring) Mirror.WindowHider.SetClickThrough(true);
            CursorHider.Restore();
            StateChanged?.Invoke();
            // Came back before letting go: the viewer over there stops following.
            byte id = _carryId;
            if (id != 0) { _carryId = 0; Send(Frame.MirrorCarry(id, false)); }
        };
        _capture.LockToggleRequested += () => SetLocked(!Locked);
        _capture.JumpRequested += Jump;
        // The keys go where the keyboard types: to the other PC while it follows the cursor there or while we
        // control it, so its active window is the one meant.
        _capture.MirrorToggleRequested += () =>
        {
            if (Authenticated && (_capture.ForwardKeys || _capture.RemotePeer))
            {
                Log.Info("mirror hotkey (Win+Alt+M): asking the other PC to mirror its active window");
                Send(new Frame(FrameType.MirrorHotkey, []));
            }
            else MirrorHotkey?.Invoke();
        };

        _injector.StateChanged += () =>
        {
            _capture.BeingControlled = _injector.Active;
            if (_injector.Active) PointerBackHere();
            if (_injector.Active) _capture.SuppressTakeBack(300); // ignore the cursor-placement settle
            // The other PC's mouse has come over: its cursor is the one shown here now, so a mirror's hiding of
            // it must end, or the user drives an invisible pointer (2026-10-05).
            if (_injector.Active) CursorHider.Restore(CursorHider.Mirror);
            if (_injector.Active) Mirror.WindowHider.SetClickThrough(true);   // otherwise RelaxIfIdle sees to it
            if (_injector.Active) Mirror.WindowHider.StepAside();
            StateChanged?.Invoke();
        };
        _capture.LocalInputWhileControlled += () =>
        {
            if (!_injector.Active) return;
            Log.Info($"local input on this PC while controlled by {PeerName}; taking control back");
            // Not here, on the input-hook thread: releasing keys is SendInput, which waits for this very hook.
            Task.Run(_injector.Deactivate); // the peer stops via the ControlAlive -> Detached handshake
        };
        // Someone is at this PC: an invisible window in front of them would swallow their clicks, so show it.
        // The mirror goes on; only the hiding ends, until the next mirror is started.
        _capture.LocalActivity += at =>
        {
            // Show a hidden mirrored window again only when the person at this PC actually runs into it: a click
            // where it invisibly is, or typing while it holds the focus. Any click or key at all was too eager -
            // the user sat at this PC working in another window and the mirror never stayed hidden (2026-09-13).
            // Raised on the input-hook thread for every local key and click: decide and reveal off it, since
            // showing a window again (SetWindowPos, a redraw) waits on that window's program.
            if (!Mirroring) return;
            // Just back from the other PC: the first clicks are part of moving about, not work in a window that
            // cannot be seen (a click 1.2 s after coming home showed Melior again on RS, 2026-12-08).
            if (at != null && Environment.TickCount64 - Interlocked.Read(ref _leftRemoteAt) < 3000) return;
            Task.Run(() => RevealIfHit(at));
        };
        void RevealIfHit(Point? at)
        {
            foreach (var m in Mirrors)
            {
                if (!m.Hidden) continue;
                // A click-through window cannot have caught the click: it went to what lies behind.
                bool hit = at is Point p
                    ? Mirror.WindowCapture.VisibleBounds(m.Hwnd).Contains(p) && !Mirror.WindowHider.IsClickThrough(m.Hwnd)
                    : Mirror.WindowCapture.Foreground() == m.Hwnd;
                if (!hit) continue;
                m.Reveal(at is Point q ? $"a click at ({q.X},{q.Y}) on the hidden window" : "a key typed while the hidden window had the focus");
                StateChanged?.Invoke();
                break;   // a click lands on one window only, the top one
            }
        }
        _injector.InputWhileInactive += () =>
        {
            // Give a late Enter 300 ms to show up before declaring the two sides out of step.
            if (Interlocked.Exchange(ref _detachPending, 1) == 1) return;
            _ = Task.Delay(300).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref _detachPending, 0);
                if (_injector.Active || !Authenticated) return;
                Log.Warn("input keeps arriving while not being controlled; telling the other PC to release");
                Send(new Frame(FrameType.Detached, []));
            });
        };
        // The other PC drives this one and drags one of our windows over the edge back to itself. Its own
        // mouse ends that drag there, so its viewer stops following by itself (see LocalLeftButtonUp).
        _injector.LeavingWithDrag += h => Task.Run(() => CarryOut(h, endsHere: false));
        _capture.PeerPhoneCrossing = (p, dx, dy) => PeerPhoneCrossing(_capture.Layout.Mine, p, dx, dy);
        _injector.PeerPhoneCrossing = (p, dx, dy) => PeerPhoneCrossing(_injector.Layout.Mine, p, dx, dy);
        _injector.PeerPhoneHit += c => Send(Frame.PhoneCross(c));
        _injector.ReturnEdgeHit += back =>
        {
            // The other PC's mouse took the pointer home: there is one pointer, and it is over there. Hide the
            // one left here; this PC's own mouse, moved, drives that one (2026-12-08: RS's mouse went home from
            // LU, a touch of LU's touchpad then moved a second pointer on LU and took the keyboard with it).
            if (_s.OnePointer)
            {
                _capture.PointerAway = true;
                CursorHider.Hide(PointerAwayOwner);
            }
            Send(Frame.ReturnEdge(back));
            if (_s.SyncClipboard) SendClipboard();
        };

        _ = Task.Run(() => _channel.RunAsync(_cts.Token));
        _ = Task.Run(SenderLoop);
        _ = Task.Run(TimerLoop);
        _ = Task.Run(() => _printOut.RunAsync(_cts.Token));
    }

    public void Reconnect() => _channel.Reconnect();

    /// <summary>Settings were edited locally: rebuild the layout and tell the peer.</summary>
    public void ApplySettings()
    {
        RebuildLayout();
        _s.RememberPlacement(_setupKey);
        try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
        if (Linked) SendHello();
        SendPhonePlace();
        StateChanged?.Invoke();
    }

    /// <summary>Monitors were added or removed on this PC.</summary>
    public void ScreenChanged()
    {
        RebuildLayout();
        ReconcilePlacement("displays changed");
        _capture.ScreenChanged();
        _injector.ScreenChanged();
        if (Linked) SendHello();
    }

    private void RebuildLayout()
    {
        var layout = Layout.FromSettings(_s);
        _capture.Layout = layout;
        _injector.Layout = layout;
    }

    // ---- link / handshake ------------------------------------------------------

    private void OnLinkChanged(bool up)
    {
        Log.Info(up ? $"link up ({(_channel.IsCentral ? "central" : "peripheral")})" : "link down");
        RttMs = 0;
        _linkedSince = Stopwatch.GetTimestamp();
        _noAuthExplained = false;
        // A fresh connection restarts the reliable stream on both sides.
        ResetReliable();
        // Without the link no mirror can drive the cursor here, so nothing may keep it hidden.
        if (!up) { CursorHider.Restore(CursorHider.Mirror); PointerBackHere(); }
        if (up)
        {
            var old = _crypto;
            _crypto = new Crypto(_s.Passphrase, _channel.IsCentral);
            old?.Dispose();
            var oldU = _cryptoUdp;
            _cryptoUdp = new Crypto(_s.Passphrase, _channel.IsCentral, channel: 1);
            oldU?.Dispose();
            _lastPeer = Stopwatch.GetTimestamp();
            SendHello();
        }
        else
        {
            SetAuthenticated(false);
        }
        StateChanged?.Invoke();
    }

    private void SendHello()
    {
        RandomNumberGenerator.Fill(_myNonce);
        var layout = _capture.Layout;
        var hello = Frame.Hello(new HelloInfo(_s.CaptureEnabled, layout.PeerOrigin, layout.MyBounds.Size, ClaimedPlacementUpdated, _myNonce, layout.Mine, Environment.MachineName, Program.Version,
            (ushort)(_udp?.LocalPort ?? 0), _udp != null ? UdpPixelLink.LocalAddresses() : null,
            _s.Placements.TryGetValue(_setupKey, out var desk) ? desk.Name : "", _s.Placements.TryGetValue(_setupKey, out var desk2) ? desk2.NameUpdated : 0,
            Layout.ViewHash(_s.OtherMonitorList),
            Layout.FormatShifts(layout.Peer, layout.PeerShift), Layout.FormatShifts(layout.Mine, layout.MineShift),
            Layout.DeskPrint(_setupKey)));
        // The monitor layout travels in Hello. A display or settings change mid-session sends one Hello, and on
        // this lossy link a single packet can be lost, leaving the peer with a stale arrangement -- the two
        // dialogs then disagree and a corner monitor becomes unreachable. Send a few copies so the update
        // survives loss; adopting the same Hello twice is idempotent and the extra HelloAcks are harmless.
        for (int i = 0; i < Redundancy; i++) Enqueue(hello);
        _lastHello = Stopwatch.GetTimestamp();
    }

    private void SetAuthenticated(bool v)
    {
        bool changed = Authenticated != v;
        // Flip the flag first so the mouse hook cannot re-enter remote mode while we are releasing it.
        Authenticated = v;
        if (!v)
        {
            _capture.ReleasePeer();
            _injector.Deactivate();
        }
        if (!changed) return;
        Log.Info(v ? $"peer authenticated: {PeerName}" : "peer lost");
        if (v) { _lastPong = Stopwatch.GetTimestamp(); _pingsSincePong = 0; } // the "does it hear us" clock starts now
        if (v) SendStatus(); // the reliable stream is reset on link change, not on re-auth over the same link
        if (v && _announcedUpdate.Length > 0) Send(new Frame(FrameType.UpdateReady, Encoding.UTF8.GetBytes(_announcedUpdate)));
        if (!v) PeerPendingUpdate = "";
        else { PeerLocked = false; PeerPowerSaving = false; PeerAway = false; }
        // Listing printers can take seconds (network printers); the other PC's list stays known while unlinked.
        if (v) _ = Task.Run(SendPrinters);
        if (v) AuthenticatedNow?.Invoke();
        if (v) SendPhonePlace();
        else _peerPhones = [];
        StateChanged?.Invoke();
    }

    private readonly object _rxGate = new();
    private long _rejected;

    private void OnReceived(byte[] packet)
    {
        _lastRawRx = Stopwatch.GetTimestamp();
        // Apply frames one at a time, in arrival order. BLE may deliver a little out of order: the crypto
        // sliding window accepts that without calling it a replay, a reordered mouse delta is invisible,
        // and the one ordering that matters -- an Enter arriving after the moves it precedes -- is handled
        // by the 300 ms delay before Detached. An earlier reorder buffer here stalled the mouse whenever a
        // packet was actually lost (not just reordered), which BLE does often, and made motion jumpy.
        long t0 = Stopwatch.GetTimestamp();
        lock (_rxGate) Dispatch(packet);
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        lock (_relGate)
        {
            _rxN++; _rxMs += ms;
            if (ms > _rxMaxMs) _rxMaxMs = ms;
            if (ms > 50) _rxSlow++;
        }
    }

    /// <summary>Packets that failed decryption or the replay window (diagnostics).</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    private void Dispatch(byte[] packet)
    {
        var crypto = _crypto;
        if (crypto == null) return;
        if (!crypto.Open(packet, out var plain))
        {
            long n = Interlocked.Increment(ref _rejected);
            if (n <= 5 || n % 100 == 0) Log.Warn($"rejected packet #{n} ({packet.Length} bytes): bad passphrase, replay or corruption");
            return;
        }
        if (!Frame.TryDecode(plain, out var f)) return;
        _lastPeer = Stopwatch.GetTimestamp();
        if (f.Type == FrameType.Batch)
        {
            foreach (var inner in Frame.Unbatch(f))
                if (Frame.TryDecode(inner, out var g) && g.Type != FrameType.Batch && !IsDuplicate(g)) HandleApp(g);
            return;
        }
        if (IsDuplicate(f)) return; // a redundant copy of a key/button/control frame already applied
        HandleApp(f);
    }

    // Frames packed into one packet at most this big (plaintext); the link's packets hold ~500 bytes.
    private const int BatchLimit = 400;

    /// <summary>Whether the other PC unpacks Batch frames: builds from 0.3.108 on. An older one would drop the
    /// whole packet as an unknown frame type, so it gets one frame per packet as before.</summary>
    private bool PeerTakesBatches
    {
        get
        {
            var m = System.Text.RegularExpressions.Regex.Match(PeerVersion ?? "", @"^0\.3\.(\d+)");
            return m.Success && int.Parse(m.Groups[1].Value) >= 108;
        }
    }

    /// <summary>Acts on a received frame.</summary>
    private void HandleApp(Frame f)
    {
        if (f.Type is FrameType.Enter or FrameType.Leave or FrameType.ReturnEdge or FrameType.MouseMove or FrameType.MouseButton or FrameType.MouseWheel or FrameType.OwnMouse)
            _lastPeerMouseTicks = Stopwatch.GetTimestamp();
        switch (f.Type)
        {
            case FrameType.Hello:
                var hello = HelloInfo.Parse(f);
                if (hello == null)
                {
                    Log.Warn("hello with another protocol version; both PCs need the same Glissando version");
                    TransportStatus = "other PC runs another version";
                    _peerTooOld = true;
                    StateChanged?.Invoke();
                    return;
                }
                _peerTooOld = false;
                PeerName = hello.Name;
                PeerVersion = hello.AppVersion;
                // Hello now also comes once a minute as a refresh; log it only when it says something new.
                string summary = $"hello from {hello.Name} [{hello.AppVersion}]: capture={hello.CaptureEnabled} ourOriginThere={hello.PeerOrigin} screen={hello.Screen.Width}x{hello.Screen.Height} monitors={hello.Monitors.Length} updated={hello.PlacementUpdated}";
                if (summary != _lastHelloSummary)
                {
                    _lastHelloSummary = summary;
                    Log.Info(summary);
                    if (hello.AppVersion != Program.Version)
                    {
                        Log.Warn($"build mismatch: this PC {Program.Version}, {hello.Name} {hello.AppVersion}");
                        // Different builds broke dragging windows across several times (2026-12-04): say so, once.
                        if (_mismatchSeen != hello.AppVersion) { _mismatchSeen = hello.AppVersion; VersionMismatch?.Invoke(hello.Name, hello.AppVersion); }
                    }
                }
                AdoptPeerInfo(hello);
                if (_udp != null && hello.UdpPort != 0 && hello.UdpAddresses is { Length: > 0 } ua) _udp.SetCandidates(ua, hello.UdpPort);
                // A Hello with a new nonce is a new SendHello on the peer: a restart, a re-auth, a settings or
                // display change. Start its reliable stream afresh. A restarted peer numbers its frames from the
                // start again, and if this side never saw the link drop (2026-09-23: the peripheral did not) the
                // old window swallowed the new frames as duplicates: keys went missing, a Shift release among
                // them, and Enter and Detached never landed, so control stuck for as long as the numbers overlapped.
                // Resetting on a mere settings change costs at most one late duplicate of a key or click.
                if (_peerNonce != null && !hello.Nonce.AsSpan(0, 16).SequenceEqual(_peerNonce)) ResetReliable();
                _peerNonce = hello.Nonce.AsSpan(0, 16).ToArray();
                Enqueue(Frame.HelloAck(hello.Nonce));
                if (!Authenticated && Stopwatch.GetTimestamp() - _lastHello > Stopwatch.Frequency) SendHello();
                break;

            case FrameType.HelloAck:
                if (f.Payload.Length >= 16 && CryptographicOperations.FixedTimeEquals(f.Payload.AsSpan(0, 16), _myNonce))
                    SetAuthenticated(true);
                break;

            case FrameType.Ping:
                Enqueue(Frame.Pong(f.Payload));
                break;

            case FrameType.Pong:
                _lastPong = Stopwatch.GetTimestamp();
                _pingsSincePong = 0;
                if (f.Payload.Length >= 8)
                {
                    double rtt = (Stopwatch.GetTimestamp() - f.I64(0)) * 1000.0 / Stopwatch.Frequency;
                    if (rtt >= 0 && rtt < 10_000)
                    {
                        // Light smoothing so the tray text does not flicker.
                        RttMs = RttMs == 0 ? rtt : RttMs * 0.7 + rtt * 0.3;
                        StateChanged?.Invoke();
                    }
                }
                break;

            case FrameType.ReturnEdge:
                if (Authenticated && f.ReadCrossing() is Crossing back) _capture.OnReturnEdge(back);
                break;

            case FrameType.PhonePlace:
                if (!Authenticated) break;
                _peerPhones = f.ReadPhonePlace();
                Log.Info(_peerPhones.Length == 0 ? $"{PeerName}'s phones and Pis: none at my screens"
                    : $"{PeerName}'s phones and Pis at my screens: {string.Join(", ", _peerPhones.Select(s => $"{s.Edge} of {s.Monitor}"))}");
                break;

            case FrameType.PhoneCross:
            {
                if (!Authenticated || f.ReadCrossing() is not Crossing toPhone) break;
                if (_capture.RemotePeer)
                {
                    // This PC drove the other PC's cursor over the edge: drive the phone from here.
                    if (PeerPhoneReached?.Invoke(toPhone, true) != true) _capture.ReleasePeer();
                    break;
                }
                // The other PC's own mouse went over to the phone: it now drives this PC, which relays to the phone.
                // Refused, as Enter is, while this PC's own mouse drives the phone.
                if (_capture.RemotePhone && _capture.OwnMouseUsedWithin(2000))
                {
                    Log.Info("the other PC's way to the phone refused: this PC's mouse is driving it");
                    Send(new Frame(FrameType.Detached, []));
                    break;
                }
                if (_capture.Remote) _capture.Release();
                if (PeerPhoneReached?.Invoke(toPhone, false) != true) Send(new Frame(FrameType.Detached, []));
                break;
            }

            case FrameType.Clipboard:
                if (Authenticated) ReceiveClipboard(f);
                break;

            case FrameType.ClipboardImage:
                if (Authenticated) ReceiveClipboardImage(f);
                break;

            case FrameType.Identify:
                if (Authenticated) IdentifyRequested?.Invoke();
                break;

            case FrameType.MirrorDropped:
                if (Authenticated && f.Payload.Length >= 2) OnMirrorDropped(f.Payload[0], f.Payload[1] != 0);
                break;

            case FrameType.MirrorHotkey:
                if (Authenticated) { Log.Info($"mirror hotkey from {PeerName}"); MirrorHotkey?.Invoke(); }
                break;

            case FrameType.PrintBegin:
                if (Authenticated) _printIn.OnBegin(f);
                break;

            case FrameType.PrintChunk:
                if (Authenticated) _printIn.OnChunk(f);
                break;

            case FrameType.PrintCheck:
                if (Authenticated) _printIn.OnCheck(f);
                break;

            case FrameType.FileCutDone:
                if (Authenticated && f.Payload.Length >= 4) { uint b = f.U32(0); Task.Run(() => _files.OnCutPasted(b)); }
                break;

            case FrameType.PrintStatus:
                if (Authenticated) _printOut.OnStatus(f);
                break;

            case FrameType.Printers:
                if (Authenticated) ReceivePrinters(f);
                break;

            case FrameType.Bye:
                // The peer is exiting or suspending. The central must release the LE link at once: a link it
                // keeps holding survives the peer's GATT server by 30 s in Windows, and a new connection to the
                // peer's next process cannot be made until it is gone (37 s restarts, 2026-09-15). The
                // peripheral has nothing to release; the central's Windows drops the link when its process ends.
                Log.Info($"{PeerName} says goodbye (exiting or sleeping)");
                SetAuthenticated(false);
                // What arrived before the goodbye proves nothing about the link from now on: without this the
                // "packets flow both ways" rule kept a link to a process that had just exited (2026-10-06).
                _lastRawRx = 0;
                if (_channel.IsCentral) _channel.Reconnect();
                break;

            case FrameType.Detached:
                if (_capture.RemotePeer)
                {
                    Log.Warn($"{PeerName} says it is not being controlled; releasing");
                    // Its own mouse or keyboard took it back: that PC is the one in use now, so this keyboard
                    // follows it there. Without this the keys stayed here -- this mouse had been used last, to
                    // drive it -- and typing on it was lost until the pointer went round again (2026-12-08 10:45).
                    _lastPeerMouseTicks = Stopwatch.GetTimestamp();
                    _capture.ReleasePeer();
                    UpdateKeyForwarding();
                    // The one pointer stays over there, where its own mouse now drives it: this PC's mouse, picked
                    // up again, goes on from that spot. Without this it came back over the edge and put the
                    // pointer at the edge of that screen (2026-12-08 13:20: LU's touchpad, then reaching for
                    // RS's mouse, made the pointer jump to the left edge of LU's screen).
                    if (_s.OnePointer)
                    {
                        _capture.PointerAway = true;
                        CursorHider.Hide(PointerAwayOwner);
                    }
                }
                break;

            case FrameType.ControlAlive:
                if (!Authenticated) break;
                if (_injector.Active) _injector.KeepAlive();
                // The other PC thinks it is controlling us, but we are not being controlled (its Leave or
                // our ReturnEdge was lost). Tell it to release, so the two sides cannot deadlock with one
                // stuck "controlling" and thereby blocking the other direction.
                else
                {
                    long nowT = Stopwatch.GetTimestamp();
                    if (nowT - _lastDetachLog > Stopwatch.Frequency) { _lastDetachLog = nowT; Log.Info("got ControlAlive but our injector is inactive; sending Detached"); }
                    Send(new Frame(FrameType.Detached, []));
                }
                break;

            case FrameType.UpdateReady:
                if (!Authenticated) break;
                PeerPendingUpdate = Encoding.UTF8.GetString(f.Payload);
                Log.Info(PeerPendingUpdate.Length == 0 ? $"{PeerName} has no update waiting"
                    : $"{PeerName} has {PeerPendingUpdate} ready; both restart into it together");
                if (PeerPendingUpdate.Length > 0) PeerUpdateReady?.Invoke(PeerPendingUpdate);
                break;

            case FrameType.RestartTogether:
                if (Authenticated) RestartRequested?.Invoke();
                break;

            case FrameType.KeyboardLeft:
                // The other PC's keyboard went home: nothing it held here, nor anything a remapper here made of it,
                // stays down.
                if (Authenticated)
                    Task.Delay(300).ContinueWith(_ => _injector.ReleaseModifiersOnSwitch("the other PC's keyboard went home", vk => _capture.PhysicallyHeld(vk)));
                break;

            case FrameType.OwnMouse:
                // Its mouse is in use over there: the keys go there again (see PeerMouseUsedLast).
                if (Authenticated && !_capture.ForwardKeys && _s.KeyboardFollowsCursor)
                {
                    UpdateKeyForwarding();
                    if (_capture.ForwardKeys) StateChanged?.Invoke();
                }
                break;

            case FrameType.Status:
                if (f.Payload.Length >= 1)
                {
                    bool wasLocked = PeerLocked;
                    PeerLocked = (f.Payload[0] & 1) != 0;
                    PeerPowerSaving = (f.Payload[0] & 2) != 0;
                    PeerAway = (f.Payload[0] & 16) != 0;
                    var peerBt = (Transport.BleHealth.Verdict)((f.Payload[0] >> 2) & 3);
                    if (peerBt != PeerBluetooth) Log.Info($"{PeerName} says its Bluetooth: {Transport.BleHealth.Describe(peerBt)}");
                    PeerBluetooth = peerBt;
                    _peerBluetoothAt = Environment.TickCount64;
                    if (PeerLocked && !wasLocked)
                    {
                        Log.Info($"{PeerName} locked its session");
                        _capture.ReleasePeer();
                    }
                    else if (!PeerLocked && wasLocked) Log.Info($"{PeerName} unlocked its session");
                    StateChanged?.Invoke();
                }
                break;

            case FrameType.Enter:
                if (!Authenticated) break;
                // Driving the phone with this PC's own mouse right now: the other PC's cursor bumping its edge (a
                // nudge, a hand resting on its mouse) must not snatch the pointer off the phone. It did, again and
                // again: the phone pointer vanished, this PC's cursor sat where the other PC put it, and the other
                // PC's own was hidden too - "the mouse disappears" (2026-12-06). Refuse: it releases at Detached.
                if (_capture.RemotePhone && _capture.OwnMouseUsedWithin(2000))
                {
                    Log.Info("Enter from the other PC refused: this PC's mouse is driving the phone");
                    Send(new Frame(FrameType.Detached, []));
                    break;
                }
                if (_capture.Remote) _capture.Release(); // cannot control each other at once (nor drive the phone while controlled)
                _injector.Apply(f);
                break;

            case FrameType.TypedKey:
                // The other PC's keyboard follows the cursor, and the cursor is here.
                if (Authenticated) _injector.ApplyTypedKey(f);
                break;

            case FrameType.MirrorStop:
                // The viewer closed the mirror's window: stop sending it, or the next tile opens it again.
                if (Authenticated)
                {
                    Mirror.MirrorSender? closed;
                    lock (_mirrorGate) _mirrors.TryGetValue(Frame.MirrorIdOf(f), out closed);
                    if (closed != null) { Log.Info($"mirror #{closed.Id}: closed on {PeerName}"); StopMirror(closed.Hwnd); }
                }
                break;

            case FrameType.MirrorPointer:
            case FrameType.MirrorMouse:
            case FrameType.MirrorKey:
            case FrameType.MirrorResize:
                // The viewer interacting with the window we mirror: apply it to that window here.
                if (Authenticated)
                {
                    Mirror.MirrorSender? target;
                    lock (_mirrorGate) _mirrors.TryGetValue(Frame.MirrorIdOf(f), out target);
                    target?.Input(f);
                    // Copying in the mirror (Ctrl+C, Ctrl+X, a menu's Copy) changes this PC's clipboard, but no
                    // cursor crosses over to carry it to the viewer's PC, so pasting there gave the old text
                    // (browser LU -> Melior RS, 2026-12-08). After a key or click into the mirror, send the clipboard
                    // once things settle; SendClipboard skips it when nothing changed.
                    if (target != null && f.Type is FrameType.MirrorKey or FrameType.MirrorMouse && _s.SyncClipboard) ClipboardSoon();
                }
                break;

            case FrameType.MirrorBegin:
            case FrameType.MirrorChunk:
            case FrameType.MirrorEnd:
            case FrameType.MirrorCarry:
            case FrameType.MirrorMaximize:
            case FrameType.MirrorIdentity:
                if (Authenticated) MirrorReceived?.Invoke(f);
                break;

            case FrameType.DalSegnoRules:
                if (Authenticated) ReceiveDalSegnoRules(f);
                break;

            default:
                if (Authenticated) _injector.Apply(f);
                break;
        }
    }

    /// <summary>The edit time our placement can claim against the other PC's. At a complete desk with no placement
    /// remembered for it, the one in use was left over from another desk, and its edit time with it: none. LU sent
    /// such a leftover from the clinic's 4K desk with that desk's time, and RS took it at a new desk (2026-10-27).</summary>
    private long ClaimedPlacementUpdated =>
        Layout.IsCompleteSetupKey(_setupKey) && !_s.Placements.ContainsKey(_setupKey) ? 0 : _s.PlacementUpdated;

    /// <summary>Take the peer's monitors, and its placement if it was edited more recently than ours.</summary>
    private void AdoptPeerInfo(HelloInfo hello)
    {
        bool changed = false;
        if (hello.Monitors.Length > 0 && !hello.Monitors.SequenceEqual(_s.OtherMonitorList))
        {
            _s.OtherMonitorList = hello.Monitors;
            changed = true;
        }
        if (!hello.Screen.IsEmpty && hello.Screen != _s.OtherScreen)
        {
            _s.OtherScreen = hello.Screen;
            changed = true;
        }
        // The peer's monitors (or its name) may make this a setup we remember: recall before comparing notes.
        ReconcilePlacement("hello");
        // The peer tells us where OUR origin sits in ITS pixels; ours is the mirror image.
        var theirView = new Point(-hello.PeerOrigin.X, -hello.PeerOrigin.Y);
        var myView = _capture.Layout.PeerOrigin;
        // The peer may still be placed against this PC's previous screens (a dock pulled out, a monitor unplugged:
        // our new monitors have not reached it yet). Its placement and desk name then belong to that other desk;
        // adopting them filed the docked placement under the laptop-alone desk (2026-10-09). Wait for the hello
        // that answers our new monitors.
        uint myViewHash = Layout.ViewHash(Layout.MyMonitors());
        if (hello.ReceiverView != 0 && hello.ReceiverView != myViewHash)
        {
            if (_lastStaleView != hello.ReceiverView)
            {
                _lastStaleView = hello.ReceiverView;
                Log.Info($"{hello.Name} still places this PC by another screen arrangement; not adopting its placement or desk name");
            }
            if (changed) { RebuildLayout(); try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); } SettingsChanged?.Invoke(); }
            return;
        }
        _lastStaleView = 0;
        // The peer's placement is filed under another desk (its screens or ours are not the ones here): however
        // recent its edit, it is not this desk's. See Layout.DeskPrint.
        uint myDesk = Layout.DeskPrint(_setupKey, asPeer: true);
        if (hello.PlacementDesk != 0 && myDesk != 0 && hello.PlacementDesk != myDesk)
        {
            if (_lastOtherDesk != hello.PlacementDesk)
            {
                _lastOtherDesk = hello.PlacementDesk;
                Log.Info($"{hello.Name} sends a placement that belongs to another desk; not adopting its placement or desk name");
            }
            if (changed) { RebuildLayout(); try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); } SettingsChanged?.Invoke(); }
            return;
        }
        _lastOtherDesk = 0;
        long ours = ClaimedPlacementUpdated;
        bool newer = hello.PlacementUpdated > ours, claim = false;
        // Nobody has saved a placement yet and the two defaults disagree (both say "the other PC is to my
        // right"): let the PC with the greater name adopt the other's view, so the pair is at least consistent
        // and the cursor can come back. Saving in the settings dialog on either PC replaces this.
        bool tieBreak = !newer && hello.PlacementUpdated == ours && (theirView != myView || hello.PeerShifts != _s.MyShifts || hello.MyShifts != _s.PeerShifts)
            && string.CompareOrdinal(Environment.MachineName, hello.Name) > 0;
        // A placement that puts the other PC's screens on top of ours (or beside none of them) is not this desk's,
        // however new: it was carried from a desk with other screens. Keep ours - made usable - and claim it as the
        // newer edit, so the other PC takes it instead (see Layout.IsUsable).
        var mineNow = Layout.MyMonitors();
        if ((newer || tieBreak) && !Layout.IsUsable(mineNow, _s.OtherMonitorList, theirView,
                Layout.ParseShifts(mineNow, hello.PeerShifts), Layout.ParseShifts(_s.OtherMonitorList, hello.MyShifts)))
        {
            var keep = Layout.MakeUsable(mineNow, _s.OtherMonitorList, new Point(_s.PeerX ?? myView.X, _s.PeerY ?? myView.Y),
                Layout.ParseShifts(mineNow, _s.MyShifts), Layout.ParseShifts(_s.OtherMonitorList, _s.PeerShifts));
            Log.Info($"{hello.Name} sends a placement that puts its screens on top of this PC's (or beside none): not adopting it; keeping ours, other PC at {keep}");
            newer = tieBreak = false;
            if (_refusedPlacement != hello.PlacementUpdated && Layout.IsCompleteSetupKey(_setupKey))
            {
                _refusedPlacement = hello.PlacementUpdated;
                _s.PeerX = keep.X;
                _s.PeerY = keep.Y;
                _s.PlacementUpdated = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), hello.PlacementUpdated + 1);
                _s.RememberPlacement(_setupKey);
                changed = true;
                claim = true;
            }
        }
        if (newer || tieBreak)
        {
            Log.Info($"adopting placement from {hello.Name}{(tieBreak ? " (tie-break)" : "")}: peer origin at {theirView}");
            _s.PeerX = theirView.X;
            _s.PeerY = theirView.Y;
            // Its screens moved on their own are ours to draw as moved, and the ones of ours it moved, ours.
            _s.PeerShifts = hello.MyShifts;
            _s.MyShifts = hello.PeerShifts;
            _s.PlacementUpdated = hello.PlacementUpdated;
            _s.RememberPlacement(_setupKey);
            changed = true;
        }
        // The desk's name travels too: whoever named (or renamed) it last wins, so both PCs call it the same.
        if (hello.DeskName != "" && Layout.IsCompleteSetupKey(_setupKey))
        {
            if (!_s.Placements.ContainsKey(_setupKey)) _s.RememberPlacement(_setupKey);
            if (_s.Placements.TryGetValue(_setupKey, out var mine) && hello.DeskNameUpdated > mine.NameUpdated && hello.DeskName != mine.Name)
            {
                Log.Info($"desk name from {hello.Name}: \"{hello.DeskName}\"" + (mine.Name != "" ? $" (was \"{mine.Name}\")" : ""));
                mine.Name = hello.DeskName;
                mine.NameUpdated = hello.DeskNameUpdated;
                changed = true;
            }
        }
        if (!changed) return;
        RebuildLayout();
        try { _s.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
        SettingsChanged?.Invoke();
        if (claim && Linked) SendHello();
    }

    // ---- sending -----------------------------------------------------------------

    // --- lightweight redundancy for the frames that must not be lost -----------------
    // Keys, buttons and the control frames must survive a dropped packet, but a strict ordered/acked stream
    // head-of-line-blocks and storms retransmits on this lossy link. Instead, send each such frame a few times
    // with a small sequence id and drop duplicates on the far side. No ordering guarantee, no retransmit
    // buildup. Mouse moves and clipboard stay best-effort (a lost move is invisible, a lost clipboard just
    // means that one sync did not take).
    private const int Redundancy = 3;
    private readonly object _relGate = new();
    // Starts somewhere random: a restart that numbered from 0 again ran straight into the window of numbers the
    // peer had already seen from the previous run, whenever the peer had not noticed the link drop.
    private ushort _relSeq = (ushort)Random.Shared.Next(65536);
    private readonly Queue<ushort> _dedupOrder = new();
    private readonly HashSet<ushort> _dedupSeen = [];

    private static bool IsReliableType(FrameType t) => t is FrameType.Key or FrameType.TypedKey or FrameType.MouseButton
        or FrameType.Enter or FrameType.Leave or FrameType.ReturnEdge or FrameType.Detached or FrameType.Status
        or FrameType.MirrorMouse or FrameType.MirrorKey    // a click or key into a mirror must land; pointer moves may not
        or FrameType.MirrorStop or FrameType.MirrorResize or FrameType.MirrorHotkey or FrameType.MirrorCarry or FrameType.MirrorMaximize or FrameType.KeyboardLeft or FrameType.UpdateReady or FrameType.RestartTogether or FrameType.MirrorDropped or FrameType.FileCutDone
        or FrameType.PhonePlace or FrameType.PhoneCross;

    /// <summary>Send a frame; the ones that must not be lost go several times with a dedup id appended.</summary>
    private void Send(Frame f)
    {
        if (!IsReliableType(f.Type)) { Enqueue(f); return; }
        ushort seq;
        lock (_relGate) seq = ++_relSeq;
        var p = new byte[f.Payload.Length + 2];
        f.Payload.CopyTo(p, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(f.Payload.Length), seq);
        var rel = new Frame(f.Type, p);
        // The copies guard against a packet lost on a quiet link. Behind a backlog nothing is lost, only late,
        // and three copies of every key made a busy link three times busier (2026-10-06): one copy then. A
        // backlog shows in our own queue, or -- when the stack takes writes faster than the radio sends them,
        // as a BLE central's WriteWithoutResponse does -- only in the round trip (RS -> LU, 2026-10-07: 8.7 s).
        bool backlog = Volatile.Read(ref _queued) > 8 || RttMs > 150;
        int copies = backlog ? 1 : Redundancy;
        for (int i = 0; i < copies; i++) Enqueue(rel);
    }

    /// <summary>Reliable frames carry a trailing 2-byte id; a copy we have already applied is dropped.
    /// The app reads only fixed low offsets of the payload, so the trailing id is ignored there.</summary>
    private bool IsDuplicate(Frame f)
    {
        if (!IsReliableType(f.Type) || f.Payload.Length < 2) return false;
        ushort seq = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(f.Payload.AsSpan(f.Payload.Length - 2));
        lock (_relGate)
        {
            if (!_dedupSeen.Add(seq)) return true;
            _dedupOrder.Enqueue(seq);
            if (_dedupOrder.Count > 1024) _dedupSeen.Remove(_dedupOrder.Dequeue());
        }
        return false;
    }

    private void ResetReliable()
    {
        lock (_relGate) { _dedupSeen.Clear(); _dedupOrder.Clear(); }
    }

    /// <summary>The control plane stays on Bluetooth even when a cable is there: the handshake, the pings that
    /// measure and watch the Bluetooth link, and its own framing. A cable can be pulled at any moment; Bluetooth is
    /// the link that is always there.</summary>
    private static bool StaysOnBluetooth(FrameType t) => t is FrameType.Hello or FrameType.HelloAck or FrameType.Ping
        or FrameType.Pong or FrameType.Bye or FrameType.Reliable or FrameType.Ack or FrameType.UdpProbe or FrameType.Batch;

    /// <summary>Over the cable, when one runs straight to the other PC; false when there is none (or this frame
    /// stays on Bluetooth), and the caller queues it on Bluetooth as before.</summary>
    private bool TrySendCable(Frame f)
    {
        if (StaysOnBluetooth(f.Type)) return false;
        var c = _cryptoUdp;
        var u = _udp;
        if (c == null || u is not { Up: true, Direct: true } || !Authenticated) return false;
        return u.Send(c.Seal(f.Encode()));
    }

    private void Enqueue(Frame f)
    {
        // A cable straight to the other PC comes first: no queue, no pacing, well under a millisecond. Keys,
        // buttons and the control frames still go over Bluetooth as well (the copies Send makes): if the cable is
        // pulled mid-keystroke the key-up must still arrive, and the far side drops whichever copy comes second.
        if (TrySendCable(f) && !IsReliableType(f.Type)) return;
        // Drop mouse moves rather than let a stalled link build a long queue.
        if (f.Type == FrameType.MouseMove && Volatile.Read(ref _queued) > 64) return;
        if (f.Type == FrameType.MirrorPointer && Volatile.Read(ref _queued) > 64) return;
        // Mirror chunks are bulky and best-effort: drop them under a backlog so keyboard and mouse, which the
        // link must deliver promptly, never queue behind a window frame. The next keyframe repaints the gap.
        if (f.Type == FrameType.MirrorChunk && Volatile.Read(ref _queued) > 200) return;
        Interlocked.Increment(ref _queued);
        _queue.Writer.TryWrite(f);
    }

    private async Task SenderLoop()
    {
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_cts.Token))
            {
                while (reader.TryRead(out var f))
                {
                    Interlocked.Decrement(ref _queued);
                    if (f.Type == FrameType.MouseMove)
                    {
                        // Hold the move until the pacing gap has passed; moves that arrive meanwhile join it below.
                        double sinceMove = (Stopwatch.GetTimestamp() - _lastMoveSend) * 1000.0 / Stopwatch.Frequency;
                        int wait = MovePacing.GapMs(RttMs) - (int)sinceMove;
                        if (wait > 0) await Task.Delay(wait, _cts.Token);
                        int dx = f.I16(0), dy = f.I16(2);
                        while (reader.TryPeek(out var next) && next.Type == FrameType.MouseMove && reader.TryRead(out next))
                        {
                            Interlocked.Decrement(ref _queued);
                            dx += next.I16(0);
                            dy += next.I16(2);
                        }
                        f = Frame.MouseMove(dx, dy);
                        _lastMoveSend = Stopwatch.GetTimestamp();
                    }
                    var crypto = _crypto;
                    if (crypto == null || !_channel.IsLinked) continue;
                    // A floor under the time between ANY two packets, from the round trip: the move gap alone
                    // left keys, their copies and the control frames free, and RS still sent 100 packets/s into
                    // a link that carried about 50, the round trip climbing to 8.7 s (2026-10-07).
                    int floorMs = SendPacing.GapMs(RttMs);
                    if (floorMs > 0)
                    {
                        double since = (Stopwatch.GetTimestamp() - _lastSend) * 1000.0 / Stopwatch.Frequency;
                        if (since < floorMs) await Task.Delay(floorMs - (int)since, _cts.Token);
                    }
                    // Pack whatever else is waiting into the same packet, in order (consecutive moves merged), up
                    // to BatchLimit: keys, their copies and the control frames ride along instead of each
                    // taking a packet of their own on a link that carries only so many per second.
                    byte[] plain = f.Encode();
                    int batched = 0;
                    if (PeerTakesBatches && plain.Length + 2 < BatchLimit)
                    {
                        var parts = new List<byte[]> { plain };
                        int size = 2 + plain.Length;
                        bool lastIsMove = f.Type == FrameType.MouseMove;
                        int mdx = lastIsMove ? f.I16(0) : 0, mdy = lastIsMove ? f.I16(2) : 0;
                        while (reader.TryPeek(out var next))
                        {
                            if (next.Type == FrameType.MouseMove && lastIsMove)
                            {
                                if (!reader.TryRead(out next)) break;
                                Interlocked.Decrement(ref _queued);
                                mdx += next.I16(0); mdy += next.I16(2);
                                parts[^1] = Frame.MouseMove(mdx, mdy).Encode();
                                continue;
                            }
                            var enc = next.Encode();
                            if (size + 2 + enc.Length > BatchLimit) break;
                            if (!reader.TryRead(out next)) break;
                            Interlocked.Decrement(ref _queued);
                            parts.Add(enc);
                            size += 2 + enc.Length;
                            lastIsMove = next.Type == FrameType.MouseMove;
                            if (lastIsMove) { mdx = next.I16(0); mdy = next.I16(2); _lastMoveSend = Stopwatch.GetTimestamp(); }
                            CountSent(next.Type);
                            batched++;
                        }
                        if (parts.Count > 1) plain = Frame.Batch(parts).Encode();
                    }
                    var packet = crypto.Seal(plain);
                    _lastSend = Stopwatch.GetTimestamp();
                    int q = Volatile.Read(ref _queued);
                    bool ok = await _channel.SendAsync(packet);
                    long done = Stopwatch.GetTimestamp();
                    if (ok) _lastSendOk = done;
                    double ms = (done - _lastSend) * 1000.0 / Stopwatch.Frequency;
                    lock (_relGate)
                    {
                        CountSentLocked(f.Type);
                        _stPackets++;
                        _stBatched += batched;
                        if (!ok) _stFailed++;
                        _stBytes += packet.Length;
                        _stSendMs += ms;
                        if (ms > _stMaxSendMs) _stMaxSendMs = ms;
                        if (q > _stMaxQueued) _stMaxQueued = q;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("sender loop: " + ex); }
    }

    private async Task TimerLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(250, _cts.Token);
                // A mirror hides this PC's cursor while it drives it over the hidden window (MirrorTarget.Place);
                // the moment this PC's own mouse moves, someone is here and needs to see where it is. So must the
                // other PC's mouse driving this one (see the injector's StateChanged). Before the link check: with
                // the link down the cursor stayed blank for minutes under a moving mouse (2026-10-05).
                long now = Stopwatch.GetTimestamp();
                if (_injector.Active || (!_capture.Remote && now - _capture.LastLocalMouseTicks < Stopwatch.Frequency / 2)) CursorHider.Restore(CursorHider.Mirror);
                // Screens turned off or on with their button bring no display change unless DalSegno moves the
                // primary screen: watch its list of screens that are off instead, every 2 s.
                if (now - _lastOffCheck > Stopwatch.Frequency * 2)
                {
                    _lastOffCheck = now;
                    uint off = Layout.OffScreens();
                    if (off != _lastOff)
                    {
                        Log.Info($"screens turned off (DalSegno): 0x{_lastOff:X} -> 0x{off:X}; rebuilding the layout");
                        _lastOff = off;
                        ScreenChanged();
                    }
                }
                if (!_channel.IsLinked) continue;
                if (now - _stSince > Stopwatch.Frequency * 2)
                {
                    lock (_relGate)
                    {
                        int n = _stMoves + _stKeys + _stOther;
                        double secs = (now - _stSince) / (double)Stopwatch.Frequency;
                        var (calls, sendAvg, sendMax) = Native.TakeSendStats();
                        if (_injector.Active && _rxN > 0)
                            Log.Info($"rx while controlled: {_rxN / secs:F0} frames/s; applying {_rxMs / _rxN:F1} ms avg, {_rxMaxMs:F0} ms max, {_rxSlow} over 50 ms; SendInput {calls}x {sendAvg:F1} ms avg {sendMax:F0} ms max; moves every {_injector.MoveIntervalMs:F0} ms, smoothed; UI thread lag max {Volatile.Read(ref UiLagMaxMs)} ms; rtt {RttMs:F0}");
                        Interlocked.Exchange(ref UiLagMaxMs, 0);
                        _rxN = _rxSlow = 0; _rxMs = _rxMaxMs = 0;
                        if (_capture.RemotePeer && n > 0)
                            Log.Info($"tx while controlling: {_stPackets / secs:F0} packets/s carrying {n / secs:F0} frames/s ({_stMoves} moves, {_stKeys} keys/buttons, {_stOther} other; {_stBatched} rode along in batches; {_stFailed} failed), {_stBytes / secs / 1024:F1} kB/s; send {_stSendMs / n:F1} ms avg, {_stMaxSendMs:F0} ms max; queue max {_stMaxQueued}; move gap {MovePacing.GapMs(RttMs)} ms at rtt {RttMs:F0}");
                        _stMoves = _stKeys = _stOther = _stFailed = _stMaxQueued = _stBytes = _stPackets = _stBatched = 0;
                        _stSendMs = _stMaxSendMs = 0;
                        _stSince = now;
                    }
                }

                // Three minutes of an authenticated link: the stack is fine, whatever was reported before.
                if (Authenticated && now - _linkedSince > Stopwatch.Frequency * 180) Transport.BleHealth.LinkHeld();
                double sinceSend = (now - _lastSend) * 1000.0 / Stopwatch.Frequency;
                double sincePeer = (now - _lastPeer) * 1000.0 / Stopwatch.Frequency;
                double sinceHello = (now - _lastHello) * 1000.0 / Stopwatch.Frequency;

                // Power saving: after a long idle stretch, ping rarely so the BLE link can lengthen its
                // connection interval. Tell the peer, so it tolerates the longer silence.
                bool saving = _s.PowerSaveWhenIdle && !Controlling && !Controlled && Native.IdleMs() > (uint)_s.PowerSaveAfterMs;
                if (saving != _powerSaving)
                {
                    _powerSaving = saving;
                    Log.Info(saving ? "idle: slowing keepalive" : "active again: normal keepalive");
                    if (Authenticated) SendStatus();
                }
                if (Authenticated && LocalAway != _awaySent) SendStatus();
                int keepalive = saving ? _s.IdleKeepaliveMs : _s.KeepaliveMs;
                int timeout = PeerPowerSaving ? Math.Max(_s.PeerTimeoutMs, _s.IdleKeepaliveMs * 2 + 2000) : _s.PeerTimeoutMs;

                if (Authenticated && sincePeer > timeout)
                {
                    Log.Warn($"no frames from peer for {sincePeer:F0} ms");
                    SetAuthenticated(false);
                }

                // Linked but the handshake never completes: one side is talking to a stale connection (the
                // other PC's process restarted, or it slept and came back with a new GATT server - the peer
                // kept "linked" for minutes after a wake, 2026-09-15). Reconnect, at most every 15 s.
                // But only when the link is actually broken. If packets go out AND come in, the link works and a
                // new connection (for the peripheral: a new GATT server) cannot help -- the handshake fails on
                // something else, a different passphrase, say -- and every fresh server wears this stack down
                // (2026-10-06). Then say what is likely wrong, once, and leave the link alone.
                if (Linked && !Authenticated && now - _linkedSince > Stopwatch.Frequency * 15)
                {
                    bool bothWays = now - _lastSendOk < Stopwatch.Frequency * 5 && now - _lastRawRx < Stopwatch.Frequency * 5;
                    if (bothWays)
                    {
                        if (!_noAuthExplained)
                        {
                            _noAuthExplained = true;
                            Log.Warn("linked for 15 s and packets flow both ways, yet no authentication: the passphrases (or versions) differ? Keeping the link rather than reconnecting");
                        }
                    }
                    else
                    {
                        Log.Warn("linked for 15 s without authenticating, and the link does not carry packets both ways; reconnecting");
                        _linkedSince = now;
                        _channel.Reconnect();
                    }
                }

                // The mirror of the controlled side's rule further down: while we control the other PC it
                // answers our 2 Hz pings, so 1.5 s without a frame means it is gone - exited without a word,
                // crashed, radio lost. Let go of the pointer now, not after the general peer timeout above:
                // stuck on a dead remote screen is the one wait the user cannot do anything about.
                if (_capture.RemotePeer && sincePeer > 1500)
                {
                    Log.Warn($"controlling, but no frames from {PeerName} for {sincePeer:F0} ms; releasing");
                    _capture.ReleasePeer();
                }

                // A liveness ping every 2 s, whatever else is being sent: its Pong is the only proof that the peer
                // HEARS this PC. Frames arriving from it prove nothing about that. On 2026-10-02 one direction of
                // the link died while the other lived: the peer kept sending (it believed it was controlling this
                // PC and never heard our Detached), this PC's cursor crossed over, was hidden here and moved
                // nothing there, and nothing brought it back, because the peer's frames kept every "peer is
                // gone" check quiet. So: several pings unanswered -> let go of the pointer, and reconnect.
                if (Authenticated && now - _lastLivePing > Stopwatch.Frequency * 2)
                {
                    _lastLivePing = now;
                    _pingsSincePong++;
                    Enqueue(Frame.Ping(now));
                }
                double sincePong = (now - _lastPong) * 1000.0 / Stopwatch.Frequency;
                if (Authenticated && _pingsSincePong >= 2 && sincePong > (_capture.RemotePeer ? 4000 : 8000))
                {
                    if (_capture.RemotePeer)
                    {
                        Log.Warn($"controlling, but {PeerName} has not answered a ping for {sincePong:F0} ms (it does not hear this PC); releasing");
                        _capture.ReleasePeer();
                    }
                    if (now - _lastOneWayReconnect > Stopwatch.Frequency * 20)
                    {
                        _lastOneWayReconnect = now;
                        Log.Warn($"{PeerName} sends but has not answered a ping for {sincePong:F0} ms: the link carries one direction only; reconnecting");
                        _channel.Reconnect();
                    }
                }

                // While controlling, tell the other PC so it stays active even when the mouse is still.
                if (_capture.RemotePeer) Enqueue(new Frame(FrameType.ControlAlive, []));

                // The UDP pixel path: once a second, knock on the peer's candidates until one answers, then keep
                // the hole open; and let the path lapse after a few seconds of silence. Sealed like any frame,
                // so a stray datagram from elsewhere can never bring it up.
                // A cable plugged in or pulled changes this PC's addresses: tell the other PC once the change has
                // settled, so it knocks on the new ones at once instead of at the next minute's Hello.
                long changedAt = Interlocked.Read(ref _addressesChangedAt);
                if (changedAt != 0 && Authenticated && now - changedAt > Stopwatch.Frequency * 2
                    && Interlocked.CompareExchange(ref _addressesChangedAt, 0, changedAt) == changedAt)
                {
                    Log.Info("udp: this PC's network addresses changed; telling the other PC");
                    SendHello();
                }
                if (_udp != null && Authenticated && _cryptoUdp is { } cu && now - _lastUdpTick > Stopwatch.Frequency)
                {
                    _lastUdpTick = now;
                    _udp.Tick(cu.Seal(new Frame(FrameType.UdpProbe, []).Encode()));
                }

                // Keep the round trip fresh while control is active, so the diagnostic below samples the live
                // latency rather than the last idle ping (mouse moves keep _lastSend fresh, so the normal
                // keepalive ping rarely fires while controlling). A ping is a few bytes at 2 Hz.
                if ((_capture.RemotePeer || _injector.Active) && now - _lastActivePing > Stopwatch.Frequency / 2)
                {
                    _lastActivePing = now;
                    Enqueue(Frame.Ping(now));
                }

                // Log the round trip, so an intermittent lag on a healthy link is captured with a timestamp:
                // a heartbeat every few seconds, plus an immediate line whenever it jumps, since the spikes
                // are the interesting moments. This is what tells interval drift (RTT climbs and stays) from
                // radio congestion (RTT spikes erratically) without another two-PC session.
                if (Authenticated && RttMs > 0)
                {
                    bool spike = RttMs > 45 && RttMs > _lastRttLogged * 1.6 && now - _lastRttLog > Stopwatch.Frequency / 2;
                    if (spike || now - _lastRttLog > Stopwatch.Frequency * 15)
                    {
                        _lastRttLog = now;
                        _lastRttLogged = RttMs;
                        Log.Info($"rtt {RttMs:F0} ms controlling={_capture.Remote} controlled={_injector.Active}");
                    }
                }

                // If we are being controlled but the controller has gone silent (a lost Leave, or it
                // crashed), release: no input or heartbeat for 1.2 s. The heartbeat above is 4x/s, so a
                // real pause with the controller present does not trip this.
                if (_injector.Active && now - _injector.LastInputTicks > Stopwatch.Frequency * 1200 / 1000)
                {
                    Log.Warn("controller went silent; releasing control locally");
                    _injector.Deactivate();
                }

                // Once a minute, make sure both sides still agree on the screens. A display change can be missed
                // here (Windows' notice arriving while the link was down, or not at all), and the Hello that
                // carries one can be lost; the peer then keeps a stale monitor list, and a crossing works in one
                // direction only (2026-09-24: the peer showed one of this PC's four monitors for hours).
                // Re-enumerate: if it differs, treat it as a display change; else just re-send Hello.
                if (Authenticated && now - _lastPeriodicHello > Stopwatch.Frequency * 60)
                {
                    _lastPeriodicHello = now;
                    var live = Layout.MyMonitors();
                    if (!live.SequenceEqual(_capture.Layout.Mine))
                    {
                        Log.Info($"display change missed: {_capture.Layout.Mine.Length} -> {live.Length} monitors; rebuilding the layout and telling {PeerName}");
                        ScreenChanged();
                    }
                    else SendHello();
                }

                if (!Authenticated && sinceHello > 2000) SendHello();
                else if (sinceSend > keepalive) Enqueue(Frame.Ping(now));
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---- clipboard -------------------------------------------------------------

    private System.Threading.Timer? _clipSoon;
    /// <summary>SendClipboard 400 ms after the last call (a copy takes the program a moment).</summary>
    private void ClipboardSoon()
    {
        var t = _clipSoon ??= new System.Threading.Timer(_ => SendClipboard());
        t.Change(400, Timeout.Infinite);
    }

    private void SendClipboard()
    {
        try
        {
            // Files copied or cut in Explorer travel as files (see FileTransfer), so Ctrl+V pastes them there.
            if (_clipboard.GetFiles(out bool cut) is { Length: > 0 } items)
            {
                foreach (var job in _files.ClipboardJobs(items, cut)) _printOut.Add(job);
                return;
            }
            var text = _clipboard.GetText();
            if (!string.IsNullOrEmpty(text))
            {
                if (text.Length > 60_000) text = text[..60_000];
                // Don't resend an unchanged clipboard on every crossing; a big one clogs the slow link.
                if (text == _lastClipboardSent) return;
                _lastClipboardSent = text;
                byte id = ++_clipId;
                foreach (var chunk in Frame.ClipboardText(id, text)) Enqueue(chunk); // best-effort, not multiplied
                Log.Info($"clipboard sent ({text.Length} chars)");
                return;
            }
            // No text: a picture, then? Win+Shift+S puts only a bitmap on the clipboard (2026-09-24). Over the
            // UDP path any screenshot goes in a moment; over Bluetooth it has to stay small enough to arrive
            // within seconds, so a big one is sent as JPEG and a huge one not at all.
            bool udp = _udp is { Up: true };
            var picture = _clipboard.GetImage(udp ? 8_000_000 : BleImageLimit);
            if (picture == null) return;
            var hash = Convert.ToHexString(SHA256.HashData(picture));
            if (hash == _lastClipboardImage) return;
            _lastClipboardImage = hash;
            byte pid = ++_clipId;
            int chunks = 0;
            foreach (var chunk in Frame.ClipboardImage(pid, picture, udp ? 1200 : 400)) { if (udp) SendUdp(chunk); else Enqueue(chunk); chunks++; }
            Log.Info($"clipboard picture sent ({picture.Length / 1024} kB in {chunks} chunks over {(udp ? "the network" : "Bluetooth")})");
        }
        catch (Exception ex) { Log.Warn("clipboard read: " + ex.Message); }
    }

    private const int BleImageLimit = 300_000;
    private string? _lastClipboardImage;
    private (byte id, byte[]?[] chunks)? _imageIn;

    private void ReceiveClipboardImage(Frame f)
    {
        if (f.Payload.Length < 5) return;
        byte id = f.Payload[0];
        int index = f.U16(1), total = f.U16(3);
        if (total == 0 || index >= total || total > 8000) return;
        lock (_clipIn)
        {
            if (_imageIn is not { } cur || cur.id != id || cur.chunks.Length != total)
                _imageIn = cur = (id, new byte[]?[total]);
            cur.chunks[index] = f.Payload[5..];
            if (cur.chunks.Any(c => c == null)) return;
            _imageIn = null;
            var bytes = cur.chunks.SelectMany(c => c!).ToArray();
            try
            {
                _clipboard.SetImage(bytes);
                _lastClipboardImage = Convert.ToHexString(SHA256.HashData(bytes)); // don't bounce it straight back
                Log.Info($"clipboard picture received ({bytes.Length / 1024} kB)");
            }
            catch (Exception ex) { Log.Warn("clipboard picture write: " + ex.Message); }
        }
    }

    private void ReceiveClipboard(Frame f)
    {
        if (f.Payload.Length < 3) return;
        byte id = f.Payload[0], index = f.Payload[1], total = f.Payload[2];
        if (total == 0 || index >= total) return;
        lock (_clipIn)
        {
            if (!_clipIn.TryGetValue(id, out var entry) || entry.total != total)
            {
                entry = (total, new byte[]?[total]);
                _clipIn[id] = entry;
            }
            entry.chunks[index] = f.Payload[3..];
            if (entry.chunks.Any(c => c == null)) return;
            _clipIn.Remove(id);
            var text = Encoding.UTF8.GetString(entry.chunks.SelectMany(c => c!).ToArray());
            try
            {
                _clipboard.SetText(text);
                _lastClipboardSent = text; // don't bounce it straight back on the return crossing
                Log.Info($"clipboard received ({text.Length} chars)");
            }
            catch (Exception ex) { Log.Warn("clipboard write: " + ex.Message); }
        }
    }

    /// <summary>A Bluetooth problem in words, for the tray: this PC's, or the other PC's as it last told us
    /// (for half an hour). Empty when there is none.</summary>
    public string BluetoothProblem
    {
        get
        {
            if (Transport.BluetoothRadio.IsOn == false) return "Bluetooth is switched off on this PC: switch it on";
            var mine = Transport.BleHealth.Current;
            if (mine == Transport.BleHealth.Verdict.RestartWindows) return "Bluetooth on this PC is stuck: restart Windows on this PC";
            if (mine == Transport.BleHealth.Verdict.ToggleBluetooth) return "Bluetooth on this PC is not responding: turn Bluetooth off and on";
            string peer = PeerName != "" ? PeerName : "the other PC";
            if (PeerBluetooth != Transport.BleHealth.Verdict.Fine && Environment.TickCount64 - _peerBluetoothAt < 30 * 60_000)
                return PeerBluetooth == Transport.BleHealth.Verdict.RestartWindows
                    ? $"Bluetooth on {peer} is stuck: restart Windows on {peer}"
                    : $"Bluetooth on {peer} is not responding: turn Bluetooth off and on there";
            return "";
        }
    }

    public string StatusText
    {
        get
        {
            if (!Linked) return $"Looking for the other PC ({TransportStatus})";
            if (!Authenticated) return TransportStatus.StartsWith("other PC runs") ? TransportStatus : "Linked, authenticating (do both passphrases match?)";
            string rtt = RttMs > 0 ? $", {RttMs:F0} ms" : "";
            if (CableUp) rtt += ", over cable";
            // Show the peer's build next to its name; flag it when it differs from ours.
            string peer = string.IsNullOrEmpty(PeerVersion) ? PeerName
                : PeerVersion == Program.Version ? $"{PeerName} [{PeerVersion}]"
                : $"{PeerName} [{PeerVersion}, this PC {Program.Version}]";
            if (Controlling) return $"Controlling {peer}{rtt}";
            if (Controlled) return $"{peer} is controlling this PC{rtt}";
            if (LocalLocked) return $"This session is locked{rtt}";
            if (PeerLocked) return $"{peer} is locked; unlock it with its own keyboard{rtt}";
            if (Locked) return $"Cursor locked to this PC (Win+Alt+K unlocks){rtt}";
            if (_capture.ForwardKeys) return $"Linked to {peer}{rtt}; this keyboard types on {PeerName}";
            return _s.CaptureEnabled
                ? $"Ready, linked to {peer}{rtt}"
                : $"Ready, linked to {peer}{rtt} (this PC does not take control)";
        }
    }

    public void Dispose()
    {
        StopAllMirrors();
        // Tell the other PC before the link goes. Being controlled, send Detached so the controller lets go of
        // the pointer at once (its own fallbacks - link down, peer timeout - take seconds, spent staring at a
        // dead remote screen). Controlling, Release() below sends Leave, which frees the controlled PC without
        // its 1.2 s silence rule. Both go through the sender queue, and cancelling that queue is what Dispose
        // did next - so the frames never left. Drain it first, bounded: exiting must never hang on a dead link.
        if (Authenticated && _injector.Active) Send(new Frame(FrameType.Detached, []));
        _capture.Release();
        CursorHider.RestoreAll();
        _injector.Deactivate();
        SayGoodbye();
        DrainSendQueue(400);
        _cts.Cancel();
        _queue.Writer.TryComplete();
        _channel.Dispose();
        _udp?.Dispose();
        _crypto?.Dispose();
        _cryptoUdp?.Dispose();
    }

    /// <summary>Tell an authenticated peer we are going, twice (Bye is not a reliable frame), so it drops the
    /// link now instead of finding out from silence.</summary>
    private void SayGoodbye()
    {
        if (!Authenticated || !Linked) return;
        Send(Frame.Bye());
        Send(Frame.Bye());
    }

    /// <summary>Wait, at most maxMs, for the sender loop to hand every queued frame to the channel. _queued
    /// drops when a frame is taken off the queue, before its SendAsync completes, so a short grace period
    /// follows for the last write in flight.</summary>
    private void DrainSendQueue(int maxMs)
    {
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref _queued) > 0 && _channel.IsLinked && sw.ElapsedMilliseconds < maxMs) Thread.Sleep(10);
        if (_channel.IsLinked) Thread.Sleep(80);
    }
}
