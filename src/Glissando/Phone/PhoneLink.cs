using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Glissando.Phone;

/// <summary>
/// The link to one screen satellite: a phone running Glissando's Android app, or a Linux machine running
/// glissando-pi (pi/ in the repo). The satellite advertises its own GATT service, not the PCs' one, and this PC
/// connects to it as central, alongside its link to the other PC and to any other satellites (SatelliteHub finds
/// them and decides which screen each one is). Frames are the usual ones on channel 2; a version 2 satellite
/// moves to a key of its own for the link (LinkCrypto). Only moves, buttons, wheel, keys and the handshake
/// travel; a key goes with the character this PC's keyboard layout makes of it, so å, ä, ö and AltGr's @
/// arrive as typed on a phone, and with its virtual key, which a Linux machine types on its own layout.
/// </summary>
public sealed class PhoneLink : IDisposable
{
    public static readonly Guid Service = new("6c1d0a20-9a3e-4b8f-8d2e-7f5c1e2a3b40");
    public static readonly Guid Rx = new("6c1d0a21-9a3e-4b8f-8d2e-7f5c1e2a3b40");   // this PC writes
    public static readonly Guid Tx = new("6c1d0a22-9a3e-4b8f-8d2e-7f5c1e2a3b40");   // the satellite notifies

    private const byte MyVersion = 2;

    private readonly SatelliteHub _hub;
    private readonly LinkCrypto _crypto;
    private byte[] _nonce = [];
    private bool _acked, _heard;
    private volatile bool _linked;
    private long _lastRx;
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattDeviceService? _service;
    private GattCharacteristic? _rx, _tx;
    private readonly TaskCompletionSource _dropped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public ulong Address { get; }
    public bool Authenticated { get; private set; }
    /// <summary>The satellite's id (hex) from its hello: its own random id from version 2, "v1:" and its name before.</summary>
    public string Id { get; private set; } = "";
    public string Name { get; private set; } = "";
    public Size Screen { get; private set; }
    public int Version { get; private set; }
    /// <summary>The settings entry this link drives, once the hub has matched it (null until then).</summary>
    public SatelliteScreen? Entry { get; set; }

    /// <summary>What a Linux satellite last said about the computer beyond it (PhoneLayoutState).</summary>
    public bool BeyondConnected { get; private set; }
    public bool BeyondPairing { get; private set; }
    public bool BeyondPaired { get; private set; }
    public bool SpeaksLayout { get; private set; }

    public PhoneLink(SatelliteHub hub, ulong address, byte[] key, Crypto baseSealer)
    {
        _hub = hub;
        Address = address;
        _crypto = new LinkCrypto(key, isCentral: true, channel: 2, baseSealer);
    }

    public string Label => Name != "" ? Name : $"{Address:X12}";

    // ---- where a satellite sits ----

    /// <summary>The cursor at <paramref name="p"/> (my coordinates) moving by (dx, dy) leaves monitor number
    /// <paramref name="monitor"/> (0 = any) through its <paramref name="edge"/> side where none of my own screens
    /// continues: a crossing to the satellite, Target.X = the position along that edge in 0..65535. Several
    /// satellites at the same edge share it: <paramref name="segment"/> of <paramref name="segments"/> equal
    /// parts, top to bottom or left to right, and Target.X is the position along that part.</summary>
    public static Crossing? FindCrossing(MonitorRect[] mine, int monitor, Dir edge, Point p, int dx, int dy, out Rectangle from,
        int segment = 0, int segments = 1)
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
            long along = edge is Dir.Left or Dir.Right
                ? (long)(p.Y - r.Top) * 65535 / Math.Max(1, r.Height - 1)
                : (long)(p.X - r.Left) * 65535 / Math.Max(1, r.Width - 1);
            segments = Math.Max(1, segments);
            int part = (int)Math.Min(segments - 1, along * segments / 65536);
            if (part != segment) return null;
            long start = 65535L * part / segments, end = 65535L * (part + 1) / segments;
            int local = (int)Math.Clamp((along - start) * 65535 / Math.Max(1, end - start), 0, 65535);
            from = r;
            return new Crossing(edge, new Point(local, 0));
        }
        return null;
    }

    /// <summary>Where the pointer coming back from a satellite lands: on <paramref name="from"/>'s edge facing it, at
    /// <paramref name="along"/> (0..65535) along its part of that edge, travelling away from it.</summary>
    public static Crossing ReturnCrossing(Rectangle from, Dir edge, int along, int segment = 0, int segments = 1)
    {
        segments = Math.Max(1, segments);
        long start = 65535L * segment / segments, end = 65535L * (segment + 1) / segments;
        long whole = start + (long)along * (end - start) / 65535;
        int y = from.Top + (int)(whole * Math.Max(0, from.Height - 1) / 65535);
        int x = from.Left + (int)(whole * Math.Max(0, from.Width - 1) / 65535);
        return edge switch
        {
            Dir.Left => new Crossing(Dir.Right, new Point(from.Left, y)),
            Dir.Right => new Crossing(Dir.Left, new Point(from.Right - 1, y)),
            Dir.Up => new Crossing(Dir.Down, new Point(x, from.Top)),
            _ => new Crossing(Dir.Up, new Point(x, from.Bottom - 1)),
        };
    }

    // ---- frames out ----

    // Modifier keys as the satellite-bound key stream holds them (the hook swallows them, so Windows does not know).
    private readonly HashSet<ushort> _held = [];
    private bool _capsLock = Control.IsKeyLocked(Keys.CapsLock);

    /// <summary>A frame from this PC's input (or the other PC's, relayed) while this satellite is driven.</summary>
    public void Output(Frame f)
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
                Send(TranslateKey(f.U16(0), f.U16(2), (f.Payload[4] & 1) != 0));
                break;
            case FrameType.MouseMove:
            case FrameType.MouseButton:
            case FrameType.MouseWheel:
            case FrameType.Leave:
            case FrameType.ControlAlive:
                Send(f);
                break;
        }
    }

    private Frame TranslateKey(ushort vk, ushort scan, bool up)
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
        if (!_crypto.Open(packet, out var f)) return;
        Interlocked.Exchange(ref _lastRx, Environment.TickCount64);
        switch (f.Type)
        {
            case FrameType.PhoneHello:
                OnHello(f);
                break;
            case FrameType.HelloAck:
                if (!_acked && _nonce.Length == 16 && f.Payload.AsSpan().SequenceEqual(_nonce))
                {
                    _acked = true;
                    CheckLoggedIn();
                }
                break;
            case FrameType.PhoneReturn:
                if (Authenticated && f.Payload.Length >= 3) _hub.OnReturn(this, f.U16(0));
                break;
            case FrameType.Ping:
                Send(Frame.Pong(f.Payload));
                break;
            case FrameType.Bye:
                _dropped.TrySetResult();
                break;
            case FrameType.PhoneMirrorState:
                if (Authenticated) _hub.OnMirrorState(this, f.Payload);
                break;
            case FrameType.PhoneLayoutState:
                if (Authenticated && f.Payload.Length >= 1)
                {
                    SpeaksLayout = true;
                    BeyondConnected = (f.Payload[0] & 1) != 0;
                    BeyondPairing = (f.Payload[0] & 2) != 0;
                    BeyondPaired = (f.Payload[0] & 4) != 0;
                    _hub.OnLayoutState(this);
                }
                break;
        }
    }

    private void OnHello(Frame f)
    {
        var pl = f.Payload;
        if (pl.Length < 21 || pl[0] < 1) return;
        int version = Math.Min(pl[0], MyVersion);
        int nameAt = version >= 2 ? 29 : 21;
        if (pl.Length < nameAt) return;
        Screen = new Size(f.U16(17), f.U16(19));
        Name = Encoding.UTF8.GetString(pl, nameAt, pl.Length - nameAt);
        Id = version >= 2 ? Convert.ToHexString(pl, 21, 8) : "v1:" + Name;
        Version = version;
        Send(Frame.HelloAck(pl.AsSpan(1, 16)));
        // This PC's hello goes once the satellite has spoken, in the version it speaks (a version 1 app ignores any
        // other), and again whenever it says hello while ours is unanswered, in case ours was lost.
        if (_nonce.Length == 0) _nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        if (!_acked) SendHello(version);
        if (version >= 2 && !_crypto.HasSession) _crypto.StartSession(_nonce, pl.AsSpan(1, 16));
        _heard = true;
        CheckLoggedIn();
    }

    private void CheckLoggedIn()
    {
        if (Authenticated || !_acked || !_heard) return;
        Authenticated = true;
        Log.Info($"satellite: linked to {Label} ({Screen.Width}x{Screen.Height}, v{Version}{(_crypto.HasSession ? ", link key" : "")})");
        _hub.OnLoggedIn(this);
    }

    private void SendHello(int version)
    {
        var name = Encoding.UTF8.GetBytes(Environment.MachineName);
        if (name.Length > 40) name = name[..40];
        var p = new byte[17 + name.Length];
        p[0] = (byte)version;
        _nonce.CopyTo(p, 1);
        name.CopyTo(p, 17);
        Send(new Frame(FrameType.PhoneHello, p));
    }

    /// <summary>Tells a Linux satellite where things stand around it (PhoneLayout): the side it has toward this PC
    /// and where the computer beyond it is, if any. A phone ignores it.</summary>
    public void SendLayout(bool pairNow = false)
    {
        if (Entry is not { } e) return;
        byte pcSide = e.OnPeer ? (byte)255 : (byte)(e.Edge switch { Dir.Left => Dir.Right, Dir.Right => Dir.Left, Dir.Up => Dir.Down, _ => Dir.Up });
        byte beyond = e.Beyond is { } b ? (byte)b : (byte)255;
        byte flags = (byte)((e.BeyondPlainPointer ? 1 : 0) | (pairNow ? 2 : 0));
        Send(new Frame(FrameType.PhoneLayout, [pcSide, beyond, flags]));
    }

    /// <summary>A frame about the phone's screen (PhoneMirror), over Bluetooth.</summary>
    public void SendMirror(Frame f) => Send(f);

    /// <summary>This link's key on channel 3, for the phone's screen over TCP.</summary>
    public Crypto MirrorCrypto() => _crypto.Channel(3);

    /// <summary>Twice a second, from the hub.</summary>
    public void Tick(bool driven)
    {
        if (!_linked) return;
        // A satellite lets go after 2.5 s without a word from us; tell it twice a second while it is driven.
        if (driven) Send(new Frame(FrameType.ControlAlive, []));
        // A satellite answers only pings, so ask while driving it too, or the silence check below drops the link.
        long quiet = Environment.TickCount64 - Interlocked.Read(ref _lastRx);
        if (quiet > 2000) Send(Frame.Ping(Environment.TickCount64));
        if (quiet > 8000)
        {
            Log.Warn($"satellite {Label}: silent for 8 s; reconnecting");
            _dropped.TrySetResult();
        }
    }

    private void Send(Frame f)
    {
        if (!_linked) return;
        if (!LinkCrypto.IsHandshake(f.Type) && !Authenticated) return;
        _ = SendAsync(_crypto.Seal(f));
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
            if (st != GattCommunicationStatus.Success) Log.Warn($"satellite {Label}: write {st}");
        }
        catch (Exception ex) { Log.Warn($"satellite {Label}: write failed: {ex.Message}"); _dropped.TrySetResult(); }
        finally { _sendLock.Release(); }
    }

    // ---- Bluetooth: this PC is the central ----

    /// <summary>Connects, and returns when the link is gone (or <paramref name="ct"/> ends it).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(Address).AsTask(ct);
            if (_device == null) return;
            _device.ConnectionStatusChanged += (s, e) => { if (s.ConnectionStatus == BluetoothConnectionStatus.Disconnected) _dropped.TrySetResult(); };
            _session = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId).AsTask(ct);
            var services = await _device.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached).AsTask(ct);
            if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) { Log.Warn($"satellite {Address:X12}: service lookup {services.Status}"); return; }
            _service = services.Services[0];
            var chars = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
            foreach (var ch in chars.Characteristics)
            {
                if (ch.Uuid == Rx) _rx = ch;
                else if (ch.Uuid == Tx) _tx = ch;
            }
            if (_rx == null || _tx == null) { Log.Warn($"satellite {Address:X12}: rx/tx missing"); return; }
            _tx.ValueChanged += OnValueChanged;
            // Linked before subscribing: the satellite sends its hello the moment the subscription lands, and the
            // HelloAck for it must not be dropped as "not linked yet" - the phone then never logs in and ignores
            // everything (2026-12-05: the cursor left the PC and nothing showed on the phone).
            Interlocked.Exchange(ref _lastRx, Environment.TickCount64);
            _linked = true;
            var sub = await _tx.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);
            if (sub != GattCommunicationStatus.Success) { Log.Warn($"satellite {Address:X12}: subscribe {sub}"); return; }
            _session.MaintainConnection = true;
            Log.Info($"satellite: BLE linked ({Address:X12}), maxPdu {_session.MaxPduSize}");
            using (ct.Register(() => _dropped.TrySetResult()))
                await _dropped.Task;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn($"satellite {Address:X12}: {ex.Message}"); }
    }

    /// <summary>Drops the link; RunAsync returns.</summary>
    public void Drop() => _dropped.TrySetResult();

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var data = new byte[args.CharacteristicValue.Length];
        DataReader.FromBuffer(args.CharacteristicValue).ReadBytes(data);
        OnPacket(data);
    }

    public void Dispose()
    {
        _linked = false;
        Authenticated = false;
        _dropped.TrySetResult();
        if (_tx != null) _tx.ValueChanged -= OnValueChanged;
        _rx = null; _tx = null;
        try { _service?.Dispose(); } catch { }
        try { _session?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
        _service = null; _session = null; _device = null;
    }
}
