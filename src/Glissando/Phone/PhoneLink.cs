using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Glissando.Host;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Glissando.Phone;

/// <summary>
/// The phone (Glissando's Android app) as one more screen at an edge of this PC. The phone advertises its own GATT
/// service, not the PCs' one, and this PC connects to it as central, alongside its link to the other PC. Frames
/// are the usual ones, sealed with the same passphrase on channel 2 (see Crypto). Only moves, buttons, wheel, keys
/// and the handshake travel; a key goes as the character this PC's keyboard layout makes of it, so å, ä, ö and
/// AltGr's @ arrive as typed. The phone draws its own pointer and turns clicks into taps (android/ in the repo).
/// </summary>
public sealed class PhoneLink : IDisposable
{
    public static readonly Guid Service = new("6c1d0a20-9a3e-4b8f-8d2e-7f5c1e2a3b40");
    public static readonly Guid Rx = new("6c1d0a21-9a3e-4b8f-8d2e-7f5c1e2a3b40");   // this PC writes
    public static readonly Guid Tx = new("6c1d0a22-9a3e-4b8f-8d2e-7f5c1e2a3b40");   // the phone notifies

    private readonly Settings _s;
    private readonly InputCapture _capture;
    private readonly Client.InputInjector _injector;
    private readonly CancellationTokenSource _cts = new();
    private Crypto? _crypto;
    private byte[] _nonce = new byte[16];
    private volatile bool _linked;
    private long _lastRx;
    private Rectangle _enteredFrom;
    private bool _viaPeer;   // entered from the other PC's screen (FromPeer): _enteredFrom is in its pixels
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _rx, _tx;
    private TaskCompletionSource? _dropped;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>The running link, for the settings dialog to draw (null when no phone is in use).</summary>
    public static PhoneLink? Current { get; private set; }

    public event Action? StateChanged;
    public bool Authenticated { get; private set; }
    public string PhoneName { get; private set; } = "";
    public Size PhoneScreen { get; private set; }
    public string Status { get; private set; } = "off";

    public PhoneLink(Settings s, InputCapture capture, Client.InputInjector injector)
    {
        _s = s;
        _capture = capture;
        _injector = injector;
        Crossing? Cross(Point p, int dx, int dy)
        {
            if (_s.PhoneOnPeer) return null;   // it lies at the other PC's screen: that PC says when (FromPeer)
            var c = FindCrossing(_capture.Layout.Mine, _s.PhoneMonitor, _s.PhoneEdge, p, dx, dy, out var from);
            if (c != null) { _enteredFrom = from; _viaPeer = false; }
            return c;
        }
        _capture.PhoneCrossing = Cross;
        _capture.PhoneOutput += OnOutput;
        // The chain: the other PC drives this one, and this PC's cursor goes on over to the phone.
        _injector.PhoneCrossing = Cross;
        _injector.PhoneOutput += OnOutput;
        Current = this;
    }

    /// <summary>The phone lies at the other PC's screen and that PC's cursor went over to it at <paramref name="c"/>:
    /// drive it from here (<paramref name="driving"/>: this PC was driving the other one), or relay the other PC's
    /// own mouse to it. False if the phone cannot be driven now or does not lie there.</summary>
    public bool FromPeer(Crossing c, bool driving)
    {
        if (!Authenticated || !_s.PhoneOnPeer) return false;
        var peer = _capture.Layout.Peer;
        int i = Array.FindIndex(peer, m => m.Number == _s.PhoneMonitor);
        if (i < 0) return false;
        _enteredFrom = peer[i].Bounds;   // the other PC's pixels: the way back lands there
        _viaPeer = true;
        return driving ? _capture.SwitchToPhone(c) : _injector.StartPeerRelay(c);
    }

    /// <summary>What the other PC needs to know: the phone lies at its screen, and can be driven now.</summary>
    public (bool On, Dir Edge, int Monitor) PeerPlacement() => (_s.PhoneEnabled && _s.PhoneOnPeer && Authenticated, _s.PhoneEdge, _s.PhoneMonitor);

    public void Start()
    {
        if (!_s.PhoneEnabled) { SetStatus("off"); return; }
        if (string.IsNullOrEmpty(_s.Passphrase)) { SetStatus("no passphrase"); return; }
        _ = Task.Run(async () =>
        {
            _crypto = new Crypto(_s.Passphrase, isCentral: true, channel: 2);
            await RunAsync(_cts.Token);
        });
        _ = Task.Run(() => KeepAliveAsync(_cts.Token));
    }

    // ---- where the phone sits ----

    /// <summary>The cursor at <paramref name="p"/> (my coordinates) moving by (dx, dy) leaves monitor number
    /// <paramref name="monitor"/> (0 = any) through its <paramref name="edge"/> side where none of my own screens
    /// continues: a crossing to the phone, Target.X = the position along that edge in 0..65535.</summary>
    public static Crossing? FindCrossing(MonitorRect[] mine, int monitor, Dir edge, Point p, int dx, int dy, out Rectangle from)
    {
        from = default;
        bool toward = edge switch { Dir.Left => dx < 0, Dir.Right => dx > 0, Dir.Up => dy < 0, _ => dy > 0 };
        if (!toward) return null;
        foreach (var m in mine)
        {
            if (monitor != 0 && m.Number != monitor) continue;
            var r = m.Bounds;
            if (p.X < r.Left || p.X >= r.Right || p.Y < r.Top || p.Y >= r.Bottom) continue;
            bool onEdge = edge switch { Dir.Left => p.X == r.Left, Dir.Right => p.X == r.Right - 1, Dir.Up => p.Y == r.Top, _ => p.Y == r.Bottom - 1 };
            if (!onEdge) return null;
            var beyond = Layout.Add(p, Layout.Unit(edge));
            if (mine.Any(o => o.Bounds.Contains(beyond))) return null;
            int along = edge is Dir.Left or Dir.Right
                ? (int)((long)(p.Y - r.Top) * 65535 / Math.Max(1, r.Height - 1))
                : (int)((long)(p.X - r.Left) * 65535 / Math.Max(1, r.Width - 1));
            from = r;
            return new Crossing(edge, new Point(along, 0));
        }
        return null;
    }

    /// <summary>Where the pointer coming back from the phone lands: on <paramref name="from"/>'s edge facing the
    /// phone, at <paramref name="along"/> (0..65535), travelling away from the phone.</summary>
    public static Crossing ReturnCrossing(Rectangle from, Dir edge, int along)
    {
        int y = from.Top + (int)((long)along * Math.Max(0, from.Height - 1) / 65535);
        int x = from.Left + (int)((long)along * Math.Max(0, from.Width - 1) / 65535);
        return edge switch
        {
            Dir.Left => new Crossing(Dir.Right, new Point(from.Left, y)),
            Dir.Right => new Crossing(Dir.Left, new Point(from.Right - 1, y)),
            Dir.Up => new Crossing(Dir.Down, new Point(x, from.Top)),
            _ => new Crossing(Dir.Up, new Point(x, from.Bottom - 1)),
        };
    }

    // ---- frames out ----

    // Modifier keys as the phone-bound key stream holds them (the hook swallows them, so Windows does not know).
    private readonly HashSet<ushort> _held = [];
    private bool _capsLock = (Control.IsKeyLocked(Keys.CapsLock));

    private void OnOutput(Frame f)
    {
        switch (f.Type)
        {
            case FrameType.Enter:
                if (f.ReadCrossing() is Crossing c)
                {
                    var p = new byte[3];
                    BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)Math.Clamp(c.Target.X, 0, 65535));
                    p[2] = (byte)c.Dir;
                    lock (_held) _held.Clear();
                    Send(new Frame(FrameType.PhoneEnter, p));
                }
                break;
            case FrameType.Key:
                Send(TranslateKey(f.U16(0), f.U16(2), (f.Payload[4] & 1) != 0, (f.Payload[4] & 2) != 0));
                break;
            case FrameType.MouseMove:
            case FrameType.MouseButton:
            case FrameType.MouseWheel:
            case FrameType.Leave:
                Send(f);
                break;
        }
    }

    private Frame TranslateKey(ushort vk, ushort scan, bool up, bool extended)
    {
        bool shift, ctrl, alt, altGr, win;
        lock (_held)
        {
            if (up) _held.Remove(vk); else _held.Add(vk);
            if (!up && vk == 0x14) _capsLock = !_capsLock;
            shift = _held.Contains(0xA0) || _held.Contains(0xA1) || _held.Contains(0x10);
            altGr = _held.Contains(0xA5);
            alt = _held.Contains(0xA4) || _held.Contains(0x12);
            ctrl = !altGr && (_held.Contains(0xA2) || _held.Contains(0xA3) || _held.Contains(0x11));
            win = _held.Contains(0x5B) || _held.Contains(0x5C);
        }
        string text = "";
        if (!up && !ctrl && !alt && !win) text = CharsOf(vk, scan, shift, altGr);
        var t = Encoding.UTF8.GetBytes(text);
        var p = new byte[3 + t.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(p, vk);
        p[2] = (byte)((up ? 1 : 0) | (ctrl ? 2 : 0) | (alt ? 4 : 0) | (shift ? 8 : 0) | (win ? 16 : 0));
        t.CopyTo(p, 3);
        return new Frame(FrameType.PhoneKey, p);
    }

    /// <summary>What the foreground window's keyboard layout types for this key. Runs on the input-hook thread, whose
    /// own dead-key state ToUnicodeEx keeps, so ´ then e makes é as it would in a window here.</summary>
    private string CharsOf(ushort vk, ushort scan, bool shift, bool altGr)
    {
        var state = new byte[256];
        if (shift) state[0x10] = state[0xA0] = 0x80;
        if (altGr) state[0x11] = state[0xA2] = state[0x12] = state[0xA5] = 0x80;
        if (_capsLock) state[0x14] = 0x01;
        var hkl = GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero));
        var buf = new StringBuilder(8);
        int n = ToUnicodeEx(vk, scan, state, buf, buf.Capacity, 0, hkl);
        if (n <= 0) return "";   // -1: a dead key, held back until the next key
        var s = buf.ToString(0, Math.Min(n, buf.Length));
        return new string(s.Where(ch => ch >= ' ' && ch != '\x7f').ToArray());
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint threadId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder buf, int size, uint flags, IntPtr hkl);

    // ---- frames in ----

    private void OnPacket(byte[] packet)
    {
        var c = _crypto;
        if (c == null || !c.Open(packet, out var plain) || !Frame.TryDecode(plain, out var f)) return;
        Interlocked.Exchange(ref _lastRx, Environment.TickCount64);
        switch (f.Type)
        {
            case FrameType.PhoneHello:
                if (f.Payload.Length < 21 || f.Payload[0] != 1) return;
                PhoneScreen = new Size(f.U16(17), f.U16(19));
                PhoneName = Encoding.UTF8.GetString(f.Payload, 21, f.Payload.Length - 21);
                Send(Frame.HelloAck(f.Payload.AsSpan(1, 16)));
                break;
            case FrameType.HelloAck:
                if (!Authenticated && f.Payload.AsSpan().SequenceEqual(_nonce))
                {
                    Authenticated = true;
                    Log.Info($"phone: linked to {PhoneName} ({PhoneScreen.Width}x{PhoneScreen.Height})");
                    SetStatus("linked");
                }
                break;
            case FrameType.PhoneReturn:
                if (f.Payload.Length >= 3 && _capture.RemotePhone)
                {
                    Log.Info("phone: pointer came back");
                    var back = ReturnCrossing(_enteredFrom, _s.PhoneEdge, f.U16(0));
                    if (_viaPeer) _capture.SwitchToPeer(back); else _capture.OnPhoneReturn(back);
                }
                else if (f.Payload.Length >= 3 && _injector.Relaying)
                    _injector.EndRelay(ReturnCrossing(_enteredFrom, _s.PhoneEdge, f.U16(0)));
                break;
            case FrameType.Ping:
                Send(Frame.Pong(f.Payload));
                break;
        }
    }

    private async Task KeepAliveAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
            if (!_linked) continue;
            // The phone lets go after 2.5 s without a word from us; tell it twice a second while it is driven.
            if (_capture.RemotePhone || _injector.Relaying) Send(new Frame(FrameType.ControlAlive, []));
            // The phone answers only pings, so ask while driving it too, or the silence check below drops the link.
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRx) > 2000) Send(Frame.Ping(Environment.TickCount64));
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRx) > 8000)
            {
                Log.Warn("phone: silent for 8 s; reconnecting");
                _dropped?.TrySetResult();
            }
        }
    }

    private void Send(Frame f)
    {
        var c = _crypto;
        if (c == null || !_linked) return;
        if (f.Type != FrameType.HelloAck && f.Type != FrameType.PhoneHello && f.Type != FrameType.Pong && !Authenticated) return;
        _ = SendAsync(c.Seal(f.Encode()));
    }

    private async Task SendAsync(byte[] packet)
    {
        var rx = _rx;
        if (rx == null) return;
        await _sendLock.WaitAsync();
        try
        {
            var w = new DataWriter();
            w.WriteBytes(packet);
            var st = await rx.WriteValueAsync(w.DetachBuffer(), GattWriteOption.WriteWithoutResponse);
            if (st != GattCommunicationStatus.Success) Log.Warn("phone: write " + st);
        }
        catch (Exception ex) { Log.Warn("phone: write failed: " + ex.Message); _dropped?.TrySetResult(); }
        finally { _sendLock.Release(); }
    }

    private void SendHello()
    {
        _nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var name = Encoding.UTF8.GetBytes(Environment.MachineName);
        if (name.Length > 40) name = name[..40];
        var p = new byte[17 + name.Length];
        p[0] = 1;
        _nonce.CopyTo(p, 1);
        name.CopyTo(p, 17);
        Send(new Frame(FrameType.PhoneHello, p));
    }

    // ---- Bluetooth: this PC is the central ----

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SetStatus("looking for the phone");
                ulong address = await ScanAsync(ct);
                if (address != 0) await ConnectAsync(address, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log.Warn("phone: " + ex.Message); }
            finally { TearDown(); }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private static async Task<ulong> ScanAsync(CancellationToken ct)
    {
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(Service);
        var found = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Received += (s, e) => found.TrySetResult(e.BluetoothAddress);
        watcher.Stopped += (s, e) => found.TrySetResult(0);
        watcher.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using (linked.Token.Register(() => found.TrySetResult(0)))
                return await found.Task;
        }
        finally { try { watcher.Stop(); } catch { } }
    }

    private async Task ConnectAsync(ulong address, CancellationToken ct)
    {
        SetStatus("connecting");
        _dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct);
        if (_device == null) return;
        _device.ConnectionStatusChanged += (s, e) => { if (s.ConnectionStatus == BluetoothConnectionStatus.Disconnected) _dropped?.TrySetResult(); };
        _session = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId).AsTask(ct);
        var services = await _device.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached).AsTask(ct);
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) { Log.Warn($"phone: service lookup {services.Status}"); return; }
        _service = services.Services[0];
        var chars = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
        foreach (var ch in chars.Characteristics)
        {
            if (ch.Uuid == Rx) _rx = ch;
            else if (ch.Uuid == Tx) _tx = ch;
        }
        if (_rx == null || _tx == null) { Log.Warn("phone: rx/tx missing"); return; }
        _tx.ValueChanged += OnValueChanged;
        // Linked before subscribing: the phone sends its PhoneHello the moment the subscription lands, and the
        // HelloAck for it must not be dropped as "not linked yet" - the phone then never logs in and ignores
        // everything (2026-12-05: the cursor left the PC and nothing showed on the phone).
        Interlocked.Exchange(ref _lastRx, Environment.TickCount64);
        _linked = true;
        var sub = await _tx.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);
        if (sub != GattCommunicationStatus.Success) { Log.Warn($"phone: subscribe {sub}"); return; }
        _session.MaintainConnection = true;
        Log.Info($"phone: BLE linked ({address:X12}), maxPdu {_session.MaxPduSize}");
        SetStatus("logging in");
        SendHello();
        using (ct.Register(() => _dropped?.TrySetResult()))
            await _dropped.Task;
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var data = new byte[args.CharacteristicValue.Length];
        DataReader.FromBuffer(args.CharacteristicValue).ReadBytes(data);
        OnPacket(data);
    }

    private void TearDown()
    {
        bool was = _linked || Authenticated;
        _linked = false;
        Authenticated = false;
        _capture.ReleasePhone();
        _injector.EndRelay(null);
        if (_tx != null) _tx.ValueChanged -= OnValueChanged;
        _rx = null; _tx = null;
        try { _service?.Dispose(); } catch { }
        try { _session?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
        _service = null; _session = null; _device = null;
        if (was) { Log.Info("phone: link down"); SetStatus("link lost"); }
    }

    private void SetStatus(string s)
    {
        Status = s;
        StateChanged?.Invoke();
    }

    /// <summary>One line for the tray menu.</summary>
    public string Describe() => !_s.PhoneEnabled ? "Phone: off" : Authenticated
        ? $"Phone: {(_capture.RemotePhone || _injector.Relaying ? "driving" : "linked to")} {(PhoneName == "" ? "the phone" : PhoneName)}"
        : $"Phone: {Status}";

    public void Dispose()
    {
        _cts.Cancel();
        TearDown();
        _capture.PhoneOutput -= OnOutput;
        _injector.PhoneOutput -= OnOutput;
        _injector.PhoneCrossing = null;
        if (Current == this) Current = null;
    }
}
