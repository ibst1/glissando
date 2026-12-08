using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Glissando.Phone;

/// <summary>
/// The phone's screen (or one app on it) in a window on this PC, driven from here.
///
/// Asking: PhoneMirror over Bluetooth makes the phone put up Android's own "share your screen?" dialog (with the
/// choice of one app on Android 14+); the user taps Start there. The phone then listens on TCP and says where, with
/// a one-time token (PhoneMirrorState). This PC connects: never the other way, since a PC's firewall wants an
/// administrator before a program may listen. Only addresses this PC may use are tried (UdpPixelLink.Reach): the
/// Wi-Fi Direct group this PC starts for the phone (WiFiDirectGroup; the phone joins it by itself), a home network,
/// or a cable; never a work or public network. Every frame on the connection is sealed with the passphrase's key on
/// channel 3: length(u32) + packet.
///
/// The picture is H.264 at the window's own size (MirrorSize tells the phone when it changes), decoded by Windows
/// (H264Decoder). Clicks, the wheel and keys in the window go back as MirrorTouch/MirrorScroll/PhoneKey.
/// </summary>
internal sealed class PhoneScreen : IDisposable
{
    public static PhoneScreen? Current { get; private set; }

    private readonly Settings _s;
    private readonly SatelliteHub _hub;
    private readonly SatelliteScreen _entry;
    private readonly PhoneScreenForm _form;
    private readonly CancellationTokenSource _cts = new();
    private WiFiDirectGroup? _group;
    private TcpClient? _tcp;
    private Stream? _stream;
    private Crypto? _crypto;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _connecting;
    private bool _closed;
    private byte[] _token = [];
    private long _lastKeyRequest;
    private volatile bool _answered;

    private PhoneScreen(Settings s, SatelliteHub hub, PhoneLink link)
    {
        _s = s;
        _hub = hub;
        _entry = link.Entry!;
        _form = new PhoneScreenForm(this, link.Label, link.Screen);
        _form.FormClosed += (_, _) => Dispose();
    }

    /// <summary>The phone's link now (a new one after Bluetooth dropped and came back), if it is linked.</summary>
    private PhoneLink? Link => _hub.LinkOf(_entry);

    /// <summary>Which entry's screen is shown (null: none).</summary>
    public string? EntryKey => _closed ? null : _entry.Key;

    /// <summary>Open the window and ask the phone for its screen (or bring the window forward if open).</summary>
    public static void Open(Settings s, SatelliteHub hub, PhoneLink link)
    {
        if (Current is { } cur) { cur._form.Activate(); return; }
        if (!link.Authenticated || link.Entry == null) return;
        var p = Current = new PhoneScreen(s, hub, link);
        hub.MirrorStateReceived += p.OnHubState;
        p._form.Show();
        p.Ask();
    }

    /// <summary>The phone started sharing by itself (its own button): open the window and connect.</summary>
    public static void OnUnaskedReady(Settings s, SatelliteHub hub, PhoneLink link, byte[] state)
    {
        if (Current != null) return;   // the open window handles it
        Open(s, hub, link);
        Current?.OnState(state);
    }

    private void OnHubState(PhoneLink link, byte[] state)
    {
        if (link.Entry?.Key == _entry.Key) OnState(state);
    }

    private void Ask()
    {
        if (_s.PhoneWiFiDirect)
        {
            _group ??= new WiFiDirectGroup(_s.Passphrase);
            _group.StateChanged += () => _form.SetWiFiDirect(_group.State);
            _group.Start();
        }
        var box = _form.PictureBox();
        var ssid = _s.PhoneWiFiDirect && _group != null ? Encoding.UTF8.GetBytes(_group.Ssid) : [];
        var pass = _s.PhoneWiFiDirect && _group != null ? Encoding.UTF8.GetBytes(_group.Password) : [];
        var p = new byte[5 + 1 + ssid.Length + 1 + pass.Length];
        p[0] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), (ushort)box.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), (ushort)box.Height);
        p[5] = (byte)ssid.Length;
        ssid.CopyTo(p, 6);
        p[6 + ssid.Length] = (byte)pass.Length;
        pass.CopyTo(p, 7 + ssid.Length);
        Link?.SendMirror(new Frame(FrameType.PhoneMirror, p));
        _form.SetStatus("Tap Start on the phone to share its screen (or pick one app).");
        // A Raspberry Pi, or a phone app from before this, never answers.
        _ = Task.Delay(30_000, _cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled && !_answered && !_closed)
                _form.SetStatus("No answer from the phone. Is the Glissando app on it up to date (0.1.20 or later), and is it a phone?");
        }, TaskScheduler.Default);
        Log.Info($"phone screen: asked, window {box.Width}x{box.Height}{(_group != null ? ", Wi-Fi Direct " + _group.Ssid : "")}");
    }

    // ---- the phone's answer (Bluetooth thread) ----

    private void OnState(byte[] p)
    {
        if (_closed || p.Length < 1) return;
        _answered = true;
        switch (p[0])
        {
            case 0:
                Log.Info("phone screen: the phone stopped sharing");
                _form.SetStatus("The phone stopped sharing its screen.");
                Disconnect();
                break;
            case 2:
                _form.SetStatus("The phone did not allow sharing its screen.");
                break;
            case 3:
                _form.SetStatus("The phone could not share its screen.");
                break;
            case 1 when p.Length >= 20:
                int port = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(1));
                _token = p.AsSpan(3, 16).ToArray();
                int n = p[19];
                var addrs = new List<IPAddress>();
                for (int i = 0; i < n && 20 + i * 4 + 4 <= p.Length; i++) addrs.Add(new IPAddress(p.AsSpan(20 + i * 4, 4)));
                Log.Info($"phone screen: phone listens on {string.Join(", ", addrs)} port {port}");
                if (_stream == null) _ = ConnectAsync(addrs, port);
                break;
        }
    }

    private async Task ConnectAsync(List<IPAddress> addrs, int port)
    {
        if (Interlocked.Exchange(ref _connecting, 1) == 1) return;
        try
        {
            var usable = addrs.Select(a => (a, how: Transport.UdpPixelLink.Reach(a))).Where(x => x.how != null).ToList();
            if (usable.Count == 0)
            {
                _form.SetStatus(_group?.State == "on"
                    ? "Waiting for the phone to join this PC's Wi-Fi Direct network..."
                    : "The phone is not on a network this PC may use (Wi-Fi Direct, a home network or a cable).");
                Log.Info("phone screen: no usable address yet: " + string.Join(", ", addrs));
                return;
            }
            _form.SetStatus("Connecting...");
            foreach (var (a, how) in usable.OrderBy(x => x.how == "Wi-Fi Direct" ? 0 : x.how == "cable" ? 1 : 2))
            {
                var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, ReceiveBufferSize = 1 << 20 };
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeout.CancelAfter(3000);
                    await tcp.ConnectAsync(a, port, timeout.Token);
                }
                catch (Exception ex)
                {
                    Log.Info($"phone screen: {a}:{port} ({how}): {ex.Message}");
                    tcp.Dispose();
                    continue;
                }
                if (await HandshakeAsync(tcp))
                {
                    Log.Info($"phone screen: connected to {a}:{port} over {how}");
                    _form.SetStatus(null);
                    _form.SetPath(how!);
                    _ = Task.Run(ReadLoop);
                    return;
                }
                tcp.Dispose();
            }
            _form.SetStatus("Could not connect to the phone.");
        }
        finally { Interlocked.Exchange(ref _connecting, 0); }
    }

    private async Task<bool> HandshakeAsync(TcpClient tcp)
    {
        try
        {
            var crypto = Link?.MirrorCrypto() ?? throw new IOException("the phone's Bluetooth link is down");
            var stream = tcp.GetStream();
            var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            var box = _form.PictureBox();
            var hello = new byte[36];
            _token.CopyTo(hello, 0);
            nonce.CopyTo(hello, 16);
            BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(32), (ushort)box.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(34), (ushort)box.Height);
            await WriteFrameAsync(stream, crypto, new Frame(FrameType.MirrorHello, hello));
            using var timeout = new CancellationTokenSource(5000);
            var ack = await ReadFrameAsync(stream, crypto, timeout.Token);
            if (ack is not { Type: FrameType.MirrorHelloAck } f || !f.Payload.AsSpan().SequenceEqual(nonce))
            {
                Log.Warn("phone screen: no proper answer to hello");
                return false;
            }
            _tcp = tcp;
            _crypto = crypto;
            _stream = stream;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("phone screen: hello: " + ex.Message);
            return false;
        }
    }

    // ---- the picture ----

    private async Task ReadLoop()
    {
        var stream = _stream;
        var crypto = _crypto;
        if (stream == null || crypto == null) return;
        H264Decoder? decoder = null;
        long frames = 0, bytes = 0, since = Environment.TickCount64;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var f = await ReadFrameAsync(stream, crypto, _cts.Token);
                if (f is not { } frame) break;
                if (frame.Type != FrameType.MirrorVideo || frame.Payload.Length < 5) continue;
                bool key = (frame.Payload[0] & 1) != 0;
                int w = frame.U16(1), h = frame.U16(3);
                if (decoder == null || decoder.Width != w || decoder.Height != h)
                {
                    if (!key) { RequestKeyFrame(); continue; }
                    decoder?.Dispose();
                    decoder = new H264Decoder(w, h);
                    Log.Info($"phone screen: picture {w}x{h}");
                }
                try { decoder.Decode(frame.Payload.AsSpan(5), _form.ShowPicture); }
                catch (Exception ex)
                {
                    Log.Warn("phone screen: decode: " + ex.Message);
                    decoder.Dispose();
                    decoder = null;
                    RequestKeyFrame();
                }
                frames++;
                bytes += frame.Payload.Length;
                if (Environment.TickCount64 - since >= 10_000)
                {
                    Log.Info($"phone screen: {frames / 10.0:0.#} frames/s, {bytes * 8 / 10_000_000.0:0.##} Mbit/s");
                    frames = 0; bytes = 0; since = Environment.TickCount64;
                }
            }
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested) { Log.Info("phone screen: connection: " + ex.Message); }
        catch { }
        finally
        {
            decoder?.Dispose();
            if (!_closed)
            {
                Disconnect();
                _form.SetStatus("The connection to the phone was lost. Close the window and open it again from the tray.");
            }
        }
    }

    private void RequestKeyFrame()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastKeyRequest) < 300) return;
        Interlocked.Exchange(ref _lastKeyRequest, now);
        Send(new Frame(FrameType.MirrorKeyframe, []));
    }

    // ---- input from the window (UI thread) ----

    public void Touch(int action, double x, double y)
    {
        var p = new byte[5];
        p[0] = (byte)action;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), ToU16(x));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), ToU16(y));
        Send(new Frame(FrameType.MirrorTouch, p));
    }

    public void Scroll(double x, double y, int vertical, int horizontal)
    {
        var p = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0), ToU16(x));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), ToU16(y));
        BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(4), (short)Math.Clamp(vertical, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(6), (short)Math.Clamp(horizontal, short.MinValue, short.MaxValue));
        Send(new Frame(FrameType.MirrorScroll, p));
    }

    /// <summary>1 back, 2 home, 3 recent apps.</summary>
    public void Button(int b) => Send(new Frame(FrameType.MirrorButton, [(byte)b]));

    /// <summary>A key as the phone's own pointer gets it: vk, flags (bit1 ctrl, bit3 shift), and the text it types.</summary>
    public void Key(ushort vk, bool ctrl, bool shift, string text)
    {
        var t = Encoding.UTF8.GetBytes(text);
        var p = new byte[3 + t.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(p, vk);
        p[2] = (byte)((ctrl ? 2 : 0) | (shift ? 8 : 0));
        t.CopyTo(p, 3);
        Send(new Frame(FrameType.PhoneKey, p));
    }

    /// <summary>The window's picture area changed size: the phone re-encodes to fit it.</summary>
    public void Resized(Size box)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0), (ushort)Math.Clamp(box.Width, 64, 4096));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), (ushort)Math.Clamp(box.Height, 64, 4096));
        Send(new Frame(FrameType.MirrorSize, p));
    }

    private static ushort ToU16(double v) => (ushort)Math.Clamp((int)Math.Round(v * 65535), 0, 65535);

    private void Send(Frame f)
    {
        var stream = _stream;
        var crypto = _crypto;
        if (stream == null || crypto == null) return;
        _ = Task.Run(async () =>
        {
            try { await WriteFrameAsync(stream, crypto, f); }
            catch (Exception ex) { Log.Info("phone screen: send: " + ex.Message); }
        });
    }

    // ---- framing ----

    private async Task WriteFrameAsync(Stream s, Crypto c, Frame f)
    {
        var packet = c.Seal(f.Encode());
        var buf = new byte[4 + packet.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf, packet.Length);
        packet.CopyTo(buf, 4);
        await _writeLock.WaitAsync();
        try { await s.WriteAsync(buf); await s.FlushAsync(); }
        finally { _writeLock.Release(); }
    }

    private static async Task<Frame?> ReadFrameAsync(Stream s, Crypto c, CancellationToken ct)
    {
        var head = new byte[4];
        await s.ReadExactlyAsync(head, ct);
        int len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len < Crypto.Overhead || len > 8 * 1024 * 1024) throw new IOException($"bad frame length {len}");
        var packet = new byte[len];
        await s.ReadExactlyAsync(packet, ct);
        if (!c.Open(packet, out var plain)) throw new IOException("a frame that does not open (wrong passphrase?)");
        return Frame.TryDecode(plain, out var f) ? f : null;
    }

    private void Disconnect()
    {
        var tcp = _tcp;
        _tcp = null;
        _stream = null;
        _crypto?.Dispose();
        _crypto = null;
        try { tcp?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _hub.MirrorStateReceived -= OnHubState;
        Link?.SendMirror(new Frame(FrameType.PhoneMirror, [0]));
        _cts.Cancel();
        Disconnect();
        _group?.Dispose();
        _group = null;
        if (Current == this) Current = null;
        Log.Info("phone screen: closed");
        if (!_form.IsDisposed) _form.BeginInvoke(() => { if (!_form.IsDisposed) _form.Close(); });
    }
}
