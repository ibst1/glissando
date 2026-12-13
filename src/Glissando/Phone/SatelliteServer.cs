using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Glissando.Phone;

/// <summary>
/// This PC as a screen satellite of other PCs: it offers the same Bluetooth service as a phone or a Raspberry Pi
/// (PhoneLink.Service), so any number of other Glissando PCs can add it on their Screens tab and drive its mouse
/// and keyboard when their cursor crosses over, as they drive a Pi. That is how three and more PCs work together:
/// the two PCs of a pair keep everything between them (clipboard, mirroring, printing), and every other PC is
/// reached as a satellite, mouse and keyboard only.
/// One PC drives it at a time: the first to write after the link comes up, until its link goes. Others that
/// connect meanwhile are ignored, never log in, and let go by themselves.
/// </summary>
public sealed class SatelliteServer : IDisposable
{
    private const byte MyVersion = SatelliteClipboard.Version;   // 3: takes clipboard text and typed text; 2: link keys
    private const double ControlTimeoutMs = 2500;

    private readonly Settings _s;
    private readonly Func<bool> _mayBeDriven;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private LinkCrypto? _crypto;
    private GattServiceProvider? _provider;
    private GattLocalCharacteristic? _rx, _tx;
    private GattSubscribedClient? _owner;
    private string _ownerId = "";
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private byte[] _nonce = [];
    private bool _acked, _heard;
    private string _pcName = "";
    private long _lastFromPc;

    // Driving
    private bool _active;
    private Dir _home;
    private readonly HashSet<ushort> _keysDown = [];
    private readonly HashSet<byte> _buttonsDown = [];
    // Keys that typed their text as characters (from a Mac): their release types nothing either.
    private readonly HashSet<ushort> _textKeys = [];
    private int _peerVersion;
    private SatelliteClipboard _clip = new();

    public bool Authenticated { get; private set; }
    public bool Driven => _active;
    public string DrivenBy => _pcName;
    public event Action? StateChanged;

    /// <param name="mayBeDriven">False while this PC may not be driven now (locked, or driving another machine).</param>
    public SatelliteServer(Settings s, Func<bool> mayBeDriven)
    {
        _s = s;
        _mayBeDriven = mayBeDriven;
    }

    public void Start()
    {
        if (string.IsNullOrEmpty(_s.Passphrase)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                _crypto = new LinkCrypto(Crypto.DeriveKey(_s.Passphrase), isCentral: false, channel: 2);
                await RunAsync(_cts.Token);
            }
            catch (Exception ex) { Log.Warn("satellite server: " + ex.Message); }
        });
        _ = Task.Run(() => TickAsync(_cts.Token));
    }

    // ---- Bluetooth: this PC is the peripheral ----

    private async Task RunAsync(CancellationToken ct)
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        if (adapter == null || !adapter.IsPeripheralRoleSupported) { Log.Info("satellite server: this adapter cannot advertise; other PCs cannot add this one as a screen"); return; }
        var created = await GattServiceProvider.CreateAsync(PhoneLink.Service);
        if (created.Error != BluetoothError.Success) { Log.Warn($"satellite server: {created.Error}"); return; }
        _provider = created.ServiceProvider;
        var rx = await _provider.Service.CreateCharacteristicAsync(PhoneLink.Rx, new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.WriteWithoutResponse | GattCharacteristicProperties.Write,
            WriteProtectionLevel = GattProtectionLevel.Plain,
        });
        var tx = await _provider.Service.CreateCharacteristicAsync(PhoneLink.Tx, new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Notify,
            ReadProtectionLevel = GattProtectionLevel.Plain,
        });
        if (rx.Error != BluetoothError.Success || tx.Error != BluetoothError.Success) { Log.Warn("satellite server: characteristics refused"); return; }
        _rx = rx.Characteristic;
        _tx = tx.Characteristic;
        _rx.WriteRequested += OnWriteRequested;
        _tx.SubscribedClientsChanged += OnSubscribedClientsChanged;
        var adv = new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true };
        _provider.StartAdvertising(adv);
        Log.Info("satellite server: offering this PC as a screen to other PCs");
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            if (_provider.AdvertisementStatus is GattServiceProviderAdvertisementStatus.Aborted or GattServiceProviderAdvertisementStatus.Stopped)
                try { _provider.StartAdvertising(adv); } catch { }
        }
        try { _provider.StopAdvertising(); } catch { }
    }

    private void OnSubscribedClientsChanged(GattLocalCharacteristic sender, object args)
    {
        lock (_gate)
        {
            if (_owner != null && !sender.SubscribedClients.Any(c => c.Session.DeviceId.Id == _ownerId))
            {
                Log.Info($"satellite server: {(_pcName == "" ? "the PC" : _pcName)} let go");
                Reset();
            }
            // The first PC to subscribe is the one this PC talks to; it says hello at once, as a phone does.
            if (_owner == null && sender.SubscribedClients.FirstOrDefault() is { } first)
            {
                _owner = first;
                _ownerId = first.Session.DeviceId.Id;
                _nonce = RandomNumberGenerator.GetBytes(16);
                _lastFromPc = Environment.TickCount64;
                SendHello();
            }
        }
    }

    private async void OnWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            if (req == null) return;
            if (req.Option == GattWriteOption.WriteWithResponse) req.Respond();
            var data = new byte[req.Value.Length];
            DataReader.FromBuffer(req.Value).ReadBytes(data);
            string device = args.Session.DeviceId.Id;
            lock (_gate)
            {
                if (_owner == null || device != _ownerId) return;
                OnPacket(data);
            }
        }
        catch (Exception ex) { Log.Warn("satellite server: write: " + ex.Message); }
        finally { deferral.Complete(); }
    }

    // ---- the protocol, as glissando-pi speaks it ----

    private void Reset()
    {
        Leave();
        _owner = null;
        _ownerId = "";
        _acked = _heard = false;
        _peerVersion = 0;
        _clip = new();
        Authenticated = false;
        _crypto?.EndSession();
        StateChanged?.Invoke();
    }

    private static byte[] DeviceId()
    {
        string seed = Environment.MachineName;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (k?.GetValue("MachineGuid") is string g) seed = g;
        }
        catch { }
        return SHA256.HashData(Encoding.UTF8.GetBytes("glissando-pc " + seed))[..8];
    }

    private void SendHello()
    {
        var v = Native.VirtualScreen();
        var name = Encoding.UTF8.GetBytes(Environment.MachineName);
        if (name.Length > 40) name = name[..40];
        var p = new byte[29 + name.Length];
        p[0] = MyVersion;
        _nonce.CopyTo(p, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(17), (ushort)Math.Clamp(v.Width, 1, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(19), (ushort)Math.Clamp(v.Height, 1, 65535));
        DeviceId().CopyTo(p, 21);
        name.CopyTo(p, 29);
        Send(new Frame(FrameType.PhoneHello, p));
    }

    private void OnPacket(byte[] packet)
    {
        if (_crypto == null || !_crypto.Open(packet, out var f)) return;
        _lastFromPc = Environment.TickCount64;
        switch (f.Type)
        {
            case FrameType.PhoneHello:
                if (f.Payload.Length < 17 || f.Payload[0] < 1) return;
                _pcName = Encoding.UTF8.GetString(f.Payload, 17, f.Payload.Length - 17);
                _peerVersion = f.Payload[0];
                Send(Frame.HelloAck(f.Payload.AsSpan(1, 16)));
                if (f.Payload[0] >= 2 && !_crypto.HasSession) _crypto.StartSession(f.Payload.AsSpan(1, 16), _nonce);
                _heard = true;
                CheckLoggedIn();
                break;
            case FrameType.HelloAck:
                if (f.Payload.AsSpan().SequenceEqual(_nonce)) { _acked = true; CheckLoggedIn(); }
                break;
            case FrameType.Ping:
                Send(Frame.Pong(f.Payload));
                break;
            case FrameType.Bye:
                Leave();
                break;
            default:
                if (Authenticated) Control(f);
                break;
        }
    }

    private void CheckLoggedIn()
    {
        if (Authenticated || !_acked || !_heard) return;
        Authenticated = true;
        Log.Info($"satellite server: {_pcName} may drive this PC");
        StateChanged?.Invoke();
    }

    private async Task TickAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
            lock (_gate)
            {
                if (_active && (Environment.TickCount64 - _lastFromPc > ControlTimeoutMs || !_mayBeDriven()))
                {
                    Log.Info("satellite server: let go (the PC went quiet, or this PC is busy)");
                    Leave();
                }
                if (_owner != null && !Authenticated)
                {
                    if (Environment.TickCount64 - _lastFromPc > 15_000) { Log.Info("satellite server: the PC that connected never logged in; free again"); Reset(); }
                    else SendHello();
                }
            }
        }
    }

    // ---- driving this PC ----

    private void Control(Frame f)
    {
        switch (f.Type)
        {
            case FrameType.PhoneEnter when f.Payload.Length >= 3:
                if (_mayBeDriven()) Enter(f.U16(0), (Dir)f.Payload[2]);
                break;
            case FrameType.Leave:
                Leave();
                break;
            case FrameType.MouseMove when _active && f.Payload.Length >= 4:
                Move(f.I16(0), f.I16(2));
                break;
            case FrameType.MouseButton when _active && f.Payload.Length >= 2:
                Button(f.Payload[0], f.Payload[1] != 0);
                break;
            case FrameType.MouseWheel when _active && f.Payload.Length >= 3:
                Wheel(f.I16(0), f.Payload[2] != 0);
                break;
            case FrameType.PhoneKey when _active && f.Payload.Length >= 3:
                Key(f.U16(0), f.Payload[2], Encoding.UTF8.GetString(f.Payload, 3, f.Payload.Length - 3));
                break;
            case FrameType.Clipboard when _peerVersion >= SatelliteClipboard.Version:
                _clip.Incoming(f, _pcName);
                break;
        }
    }

    private static Dir Opposite(Dir d) => d switch { Dir.Left => Dir.Right, Dir.Right => Dir.Left, Dir.Up => Dir.Down, _ => Dir.Up };

    private void Enter(ushort along, Dir travel)
    {
        var v = Native.VirtualScreen();
        double a = along / 65535.0;
        var p = travel switch
        {
            Dir.Right => new Point(v.Left, v.Top + (int)(a * (v.Height - 1))),
            Dir.Left => new Point(v.Right - 1, v.Top + (int)(a * (v.Height - 1))),
            Dir.Down => new Point(v.Left + (int)(a * (v.Width - 1)), v.Top),
            _ => new Point(v.Left + (int)(a * (v.Width - 1)), v.Bottom - 1),
        };
        _home = Opposite(travel);
        _active = true;
        Native.MoveCursorAbsolute(p.X, p.Y);
        Log.Info($"satellite server: driven by {_pcName}");
        StateChanged?.Invoke();
    }

    private void Leave()
    {
        foreach (var vk in _keysDown.ToArray()) Client.InputInjector.SendKey(vk, 0, up: true, IsExtended(vk));
        _keysDown.Clear();
        _textKeys.Clear();
        foreach (var b in _buttonsDown.ToArray()) SendButton(b, false);
        _buttonsDown.Clear();
        if (!_active) return;
        _active = false;
        StateChanged?.Invoke();
    }

    private void Move(int dx, int dy)
    {
        if (!Native.GetCursorPos(out var before)) return;
        var v = Native.VirtualScreen();
        bool atHome = _home switch
        {
            Dir.Left => before.X <= v.Left && dx < 0,
            Dir.Right => before.X >= v.Right - 1 && dx > 0,
            Dir.Up => before.Y <= v.Top && dy < 0,
            _ => before.Y >= v.Bottom - 1 && dy > 0,
        };
        if (atHome && _buttonsDown.Count == 0)
        {
            double along = _home is Dir.Left or Dir.Right
                ? (before.Y - v.Top) / (double)Math.Max(1, v.Height - 1)
                : (before.X - v.Left) / (double)Math.Max(1, v.Width - 1);
            var p = new byte[3];
            BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)Math.Clamp(along * 65535, 0, 65535));
            p[2] = (byte)_home;
            Send(new Frame(FrameType.PhoneReturn, p));
            Leave();
            // This PC's clipboard goes back with the pointer (read off this thread: it waits for the UI thread).
            if (_peerVersion >= SatelliteClipboard.Version)
                _ = Task.Run(() => { var c = _clip.Outgoing(); lock (_gate) foreach (var x in c) Send(x); });
            return;
        }
        Native.Send(Native.Mouse(Native.MOUSEEVENTF_MOVE, dx, dy));
    }

    private void Button(byte b, bool down)
    {
        if (b is < 1 or > 5) return;
        if (down) _buttonsDown.Add(b); else if (!_buttonsDown.Remove(b)) return;
        SendButton(b, down);
    }

    private static void SendButton(byte b, bool down)
    {
        uint flag = b switch
        {
            1 => down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP,
            2 => down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP,
            3 => down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP,
            _ => down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP,
        };
        uint data = b == 4 ? 1u : b == 5 ? 2u : 0u;
        Native.Send(Native.Mouse(flag, data: data));
    }

    private void Wheel(int delta, bool horizontal)
    {
        // Passed on as it comes: Windows takes partial notches (a smooth wheel sends them).
        Native.Send(Native.Mouse(horizontal ? Native.MOUSEEVENTF_HWHEEL : Native.MOUSEEVENTF_WHEEL, data: unchecked((uint)delta)));
    }

    /// <summary>Keys that Windows sends with the extended bit; the satellite frames carry the virtual key only.</summary>
    internal static bool IsExtended(ushort vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
        or 0x2D or 0x2E or 0x2C or 0x6F or 0x90 or 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D;

    private void Key(ushort vk, byte flags, string text)
    {
        bool up = (flags & 1) != 0;
        if (up && _textKeys.Remove(vk)) return;
        // A character typed on a Mac, with no shortcut held: typed here as that character, so what the Mac's
        // layout puts on a key (and its Option characters, @ { [ ...) comes out whatever this PC's layout is.
        if (!up && _peerVersion >= SatelliteClipboard.Version && (flags & (2 | 16)) == 0 && IsPrintable(text))
        {
            _textKeys.Add(vk);
            foreach (char ch in text)
            {
                Client.InputInjector.SendKey(Client.InputInjector.VK_PACKET, ch, up: false, ext: false);
                Client.InputInjector.SendKey(Client.InputInjector.VK_PACKET, ch, up: true, ext: false);
            }
            return;
        }
        if (up) { if (!_keysDown.Remove(vk)) return; }
        else _keysDown.Add(vk);
        Client.InputInjector.SendKey(vk, 0, up, IsExtended(vk));
    }

    private static bool IsPrintable(string s) => s.Length > 0 && s.All(c => c >= 0x20 && c != 0x7F);

    private void Send(Frame f)
    {
        var c = _crypto;
        var owner = _owner;
        var tx = _tx;
        if (c == null || owner == null || tx == null) return;
        if (!LinkCrypto.IsHandshake(f.Type) && !Authenticated) return;
        var packet = c.Seal(f);
        _ = Task.Run(async () =>
        {
            await _sendLock.WaitAsync();
            try
            {
                var w = new DataWriter();
                w.WriteBytes(packet);
                await tx.NotifyValueAsync(w.DetachBuffer(), owner);
            }
            catch (Exception ex) { Log.Warn("satellite server: notify: " + ex.Message); }
            finally { _sendLock.Release(); }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_gate) Reset();
        try { _provider?.StopAdvertising(); } catch { }
        if (_rx != null) _rx.WriteRequested -= OnWriteRequested;
        if (_tx != null) _tx.SubscribedClientsChanged -= OnSubscribedClientsChanged;
    }
}
