using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Glissando;

public enum FrameType : byte
{
    Hello = 1,       // see HelloInfo
    HelloAck = 2,    // peer nonce(16)
    Ping = 3,
    MouseMove = 4,   // dx(i16) dy(i16), relative device counts
    MouseButton = 5, // button(1: 1=left 2=right 3=middle 4=x1 5=x2) down(1)
    MouseWheel = 6,  // delta(i16) horizontal(1)
    Key = 7,         // vk(u16) scan(u16) flags(1: bit0=up bit1=extended)
    Enter = 8,       // x(i32) y(i32) dir(1): first pixel inside the receiver's monitor, in its pixels, and the travel direction
    Leave = 9,       // controller released control; the controlled PC releases all keys and buttons
    ReturnEdge = 10, // x(i32) y(i32) dir(1): the controlled PC's cursor left toward the controller; target in the controller's pixels
    Clipboard = 11,  // id(1) index(1) total(1) utf8 chunk
    Pong = 12,       // echo of a Ping's payload (sender's timestamp), for round-trip measurement
    Status = 13,     // flags(1): bit0 = this PC's session is locked, bit1 = power saving
    Detached = 14,   // controlled PC got input while not active: the controller should release
    ControlAlive = 15, // sent periodically by the controller while remote; its absence releases the controlled PC
    Reliable = 16,   // seq(u32) + an inner encoded frame; delivered in order, retransmitted until acked
    Ack = 17,        // seq(u32): every reliable frame up to and including this has been delivered
    // Every mirror frame starts with the mirror's id(1), so several windows can be mirrored at once.
    MirrorBegin = 18, // id(1) srcW(u16) srcH(u16) title(UTF-8): window mirroring starts/resizes
    MirrorChunk = 19, // id(1) frameId(u16) index(u16) count(u16) x(u16) y(u16) w(u16) h(u16) keyframe(1) + JPEG chunk
    MirrorEnd = 20,   // id(1): mirroring stopped; the receiver closes that mirror's window
    MirrorPointer = 21, // id(1) x(u16) y(u16): the viewer's pointer over the mirror, in source-window pixels (best effort)
    MirrorMouse = 22,   // id(1) kind(1: 1=down 2=up 3=wheel 4=hwheel) x(u16) y(u16) button(1) delta(i16): a click or wheel on the mirror
    MirrorKey = 23,     // id(1) vk(u16) scan(u16) flags(1: bit0=up bit1=extended): a key typed into the mirror
    UdpProbe = 24,      // empty; sent over the UDP pixel path to punch it through the firewalls and keep it up
    Bye = 25,           // empty; the sender is exiting or going to sleep: drop the link now, do not wait for timeouts
    TypedKey = 26,      // vk(u16) scan(u16) flags(1: bit0=up bit1=extended): a key from the other PC's keyboard that follows the cursor; applied without a control session
    ClipboardImage = 27, // id(1) index(u16) total(u16) + a chunk of a PNG or JPEG: the clipboard's picture (a screenshot), best effort
    MirrorStop = 28,     // id(1): the viewer closed the mirror's window; the source stops that mirror
    MirrorResize = 29,   // id(1) w(u16) h(u16): the viewer resized the mirror's window; the source resizes its window to match
    Batch = 30,          // { len(u16) + an encoded frame }...: several frames in one packet, applied in order
    Identify = 31,       // empty: show this PC's screen numbers on its screens for a few seconds (Settings, Screens tab)
    // Printing on the other PC's printers; see Printing.PrintFrames for the payloads.
    PrintBegin = 32,     // a print job: its size, checksum, file name and printer
    PrintChunk = 33,     // a piece of the job's file
    PrintCheck = 34,     // the sender asks what is still missing
    PrintStatus = 35,    // the printer answers: missing ranges, printing, printed or failed
    Printers = 36,       // this PC's printers, in chunks, sent when the link is authenticated
    MirrorCarry = 38,    // id(1) on(1): a window dragged over the edge: the viewer's window follows the pointer until on=0
    MirrorDropped = 39,  // id(1) home(1): viewer -> source: the carried viewer was dropped (0), or dragged back over the edge to the source PC (1)
    FileCutDone = 40,    // batch(u32): files cut on the receiver of this frame were pasted on the sender's PC: recycle the originals
    OwnMouse = 41,       // empty: this PC's own mouse is in use here (at most once a second): the other PC's keyboard, following the cursor, types here again
    UpdateReady = 47,
    RestartTogether = 48, // empty: the user restarts every linked PC from the sender's tray (into the newest build each has ready)    // UTF-8 version: this PC has that newer build downloaded and restarts into it together with the receiver (empty: none)
    KeyboardLeft = 46,   // empty: this PC's keyboard no longer types on the receiver; it lets go of every modifier its own keyboard does not hold (remappers' too)
    MirrorMaximize = 45, // id(1): source -> viewer: the mirrored window was maximized (its own button): maximize the viewer instead, on the viewer's screen
    MirrorIdentity = 43, // id(1) + UTF-8: the mirrored window's DalSegno identity ("rule:<alias>" or "<exe>|<class>"), for the viewer PC's DalSegno
    DalSegnoRules = 44,  // id(1) index(1) total(1) + a chunk of UTF-8: this PC's DalSegno rules, as DalSegno handed them over (opaque to Glissando)
    MirrorHotkey = 37,   // empty: Win+Alt+M was pressed with the keyboard on this PC; mirror (or stop mirroring) its active window
    // A phone linked to one PC but lying at an edge of the other PC's screens (placed on the Screens tab).
    PhonePlace = 50,     // n(1) + n x { tag(1) edge(1) monitor(i32) segment(1) segments(1) }: satellite PC -> other PC: the linked satellites lying at the receiver's screens (its display numbers); n=0: none now
    PhoneCross = 51,     // along(i32, 0..65535) tag(i32) dir(1), as Enter: other PC -> satellite PC: its cursor went over that edge to that satellite (driven by the satellite PC, or by its own mouse: then this starts the satellite PC relaying it)
    // The phone link (Phone/PhoneLink.cs, android/): its own BLE service and channel, never sent to the other PC.
    // From 60 on, clear of the PC-to-PC frames still being added (FileCutDone = 40 on feat/send-files).
    PhoneHello = 60,     // version(1) nonce(16) [from the satellite: width(u16) height(u16) (v2: id(8))] name(UTF-8); answered with HelloAck. v2 = link keys (LinkCrypto)
    PhoneEnter = 61,     // along(u16, 0..65535 along the phone's edge) dir(1): this PC's cursor went over to the phone
    PhoneReturn = 62,    // along(u16) dir(1): the phone's pointer went back over its edge toward this PC
    PhoneKey = 63,        // vk(u16) flags(1: bit0 up, bit1 ctrl, bit2 alt, bit3 shift, bit4 win) + the typed text (UTF-8)
    // The phone's screen in a window here (Phone/PhoneScreen.cs). Asked for and found over Bluetooth; the picture and
    // the window's input go over TCP (Wi-Fi Direct or a home network), sealed with the link's key on channel 3.
    PhoneMirror = 64,      // PC->phone (BLE): op(1: 1 start, 0 stop) [start: maxW(u16) maxH(u16) n(1) Wi-Fi Direct name, n(1) its password]
    PhoneMirrorState = 65, // phone->PC (BLE): state(1: 0 off, 1 ready, 2 declined, 3 failed) [ready: port(u16) token(16) n(1) ipv4(4)*n]
    MirrorHello = 66,      // PC->phone (TCP): token(16) nonce(16) maxW(u16) maxH(u16)
    MirrorHelloAck = 67,   // phone->PC (TCP): nonce(16)
    MirrorVideo = 68,      // phone->PC (TCP): flags(1: bit0 key frame) w(u16) h(u16) + H.264 Annex B
    MirrorTouch = 69,      // PC->phone (TCP): action(1: 0 down, 1 move, 2 up) x(u16) y(u16), 0..65535 over the picture
    MirrorScroll = 70,     // PC->phone (TCP): x(u16) y(u16) vertical(i16) horizontal(i16), 120 per wheel notch
    MirrorButton = 71,     // PC->phone (TCP): 1 back, 2 home, 3 recent apps
    MirrorSize = 72,       // PC->phone (TCP): maxW(u16) maxH(u16): this window's size; the phone re-encodes to fit
    MirrorKeyframe = 73,   // PC->phone (TCP): empty: send a key frame now
    // A computer beyond a Linux satellite, which glissando-hid reaches as a Bluetooth keyboard and mouse (pi/README.md).
    PhoneLayout = 74,      // PC->satellite (BLE): pcSide(1: Dir, the satellite's side toward this PC; 255 unknown) beyond(1: Dir, 255 none) flags(1: bit0 plain (relative) pointer, bit1 open pairing now)
    PhoneLayoutState = 75, // satellite->PC (BLE): flags(1: bit0 the computer beyond is connected, bit1 pairing is open, bit2 one is paired)
}

public readonly record struct Frame(FrameType Type, byte[] Payload)
{
    public byte[] Encode()
    {
        var b = new byte[1 + Payload.Length];
        b[0] = (byte)Type;
        Payload.CopyTo(b, 1);
        return b;
    }

    public static bool TryDecode(byte[] plain, out Frame frame)
    {
        frame = default;
        if (plain.Length < 1 || !Enum.IsDefined(typeof(FrameType), plain[0])) return false;
        frame = new Frame((FrameType)plain[0], plain.AsSpan(1).ToArray());
        return true;
    }

    public short I16(int offset) => BinaryPrimitives.ReadInt16LittleEndian(Payload.AsSpan(offset));
    public ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(Payload.AsSpan(offset));
    public int I32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(Payload.AsSpan(offset));
    public uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Payload.AsSpan(offset));

    /// <summary>Several encoded frames in one: each goes as its length (u16) and its bytes. A Bluetooth packet
    /// holds up to ~500 bytes and a frame is 25-45, so packing what is waiting into one packet carries several
    /// times as much over a link limited in packets per second (RS -> LU, 2026-10-07: about 25).</summary>
    public static Frame Batch(IReadOnlyList<byte[]> encoded)
    {
        var p = new byte[encoded.Sum(e => 2 + e.Length)];
        int o = 0;
        foreach (var e in encoded)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(o), (ushort)e.Length);
            e.CopyTo(p, o + 2);
            o += 2 + e.Length;
        }
        return new(FrameType.Batch, p);
    }

    /// <summary>The encoded frames inside a Batch, in order; stops at the first malformed length.</summary>
    public static IEnumerable<byte[]> Unbatch(Frame batch)
    {
        int o = 0;
        while (o + 2 <= batch.Payload.Length)
        {
            int len = BinaryPrimitives.ReadUInt16LittleEndian(batch.Payload.AsSpan(o));
            if (len == 0 || o + 2 + len > batch.Payload.Length) yield break;
            yield return batch.Payload.AsSpan(o + 2, len).ToArray();
            o += 2 + len;
        }
    }

    public static Frame Ack(uint seq)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(p, seq);
        return new(FrameType.Ack, p);
    }

    /// <summary>Wrap an inner frame for reliable delivery: seq(u32) followed by the inner frame's bytes.</summary>
    public static Frame Reliable(uint seq, byte[] innerEncoded)
    {
        var p = new byte[4 + innerEncoded.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(p, seq);
        innerEncoded.CopyTo(p, 4);
        return new(FrameType.Reliable, p);
    }

    /// <summary>Ping carries the sender's Stopwatch timestamp; the peer echoes it in a Pong.</summary>
    public static Frame Ping(long timestamp)
    {
        var p = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(p, timestamp);
        return new(FrameType.Ping, p);
    }

    public static Frame Pong(byte[] pingPayload) => new(FrameType.Pong, pingPayload);
    public long I64(int offset) => BinaryPrimitives.ReadInt64LittleEndian(Payload.AsSpan(offset));

    public static Frame Leave() => new(FrameType.Leave, []);
    public static Frame Bye() => new(FrameType.Bye, []);
    public static Frame Identify() => new(FrameType.Identify, []);
    public static Frame Status(bool locked) => new(FrameType.Status, [locked ? (byte)1 : (byte)0]);

    public static Frame MouseMove(int dx, int dy)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(p, (short)Math.Clamp(dx, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(2), (short)Math.Clamp(dy, short.MinValue, short.MaxValue));
        return new(FrameType.MouseMove, p);
    }

    public static Frame MouseButton(byte button, bool down) => new(FrameType.MouseButton, [button, down ? (byte)1 : (byte)0]);

    public static Frame MouseWheel(int delta, bool horizontal)
    {
        var p = new byte[3];
        BinaryPrimitives.WriteInt16LittleEndian(p, (short)Math.Clamp(delta, short.MinValue, short.MaxValue));
        p[2] = horizontal ? (byte)1 : (byte)0;
        return new(FrameType.MouseWheel, p);
    }

    public static Frame Key(ushort vk, ushort scan, bool up, bool extended)
    {
        var p = new byte[5];
        BinaryPrimitives.WriteUInt16LittleEndian(p, vk);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), scan);
        p[4] = (byte)((up ? 1 : 0) | (extended ? 2 : 0));
        return new(FrameType.Key, p);
    }

    /// <summary>Same layout as Key, but applied by the receiver whether or not it is being controlled.</summary>
    public static Frame OwnMouse() => new(FrameType.OwnMouse, []);
    public static Frame TypedKey(ushort vk, ushort scan, bool up, bool extended) => new(FrameType.TypedKey, Key(vk, scan, up, extended).Payload);

    public static Frame Enter(Crossing c) => CrossingFrame(FrameType.Enter, c);

    /// <summary>Enter, but the receiver's cursor stays where it is: this PC's mouse takes over the one pointer,
    /// which the other PC's own mouse left over there (a 10th byte = 1; older versions read a plain Enter).</summary>
    public static Frame EnterWhereCursorIs(Crossing c)
    {
        var f = CrossingFrame(FrameType.Enter, c);
        return new(FrameType.Enter, [.. f.Payload, 1]);
    }

    public bool EnterKeepsCursor => Type == FrameType.Enter && Payload.Length >= 10 && Payload[9] == 1;
    public static Frame ReturnEdge(Crossing c) => CrossingFrame(FrameType.ReturnEdge, c);
    public static Frame PhoneCross(Crossing c) => CrossingFrame(FrameType.PhoneCross, c);

    public static Frame PhonePlace(IReadOnlyList<PeerSatellite> places)
    {
        int n = Math.Min(places.Count, 255);
        var p = new byte[1 + n * 8];
        p[0] = (byte)n;
        for (int i = 0; i < n; i++)
        {
            var (tag, edge, monitor, seg, segs) = places[i];
            int o = 1 + i * 8;
            p[o] = tag;
            p[o + 1] = (byte)edge;
            BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(o + 2), monitor);
            p[o + 6] = (byte)seg;
            p[o + 7] = (byte)segs;
        }
        return new(FrameType.PhonePlace, p);
    }

    public PeerSatellite[] ReadPhonePlace()
    {
        if (Payload.Length < 1) return [];
        int n = Math.Min(Payload[0], (Payload.Length - 1) / 8);
        var list = new List<PeerSatellite>();
        for (int i = 0; i < n; i++)
        {
            int o = 1 + i * 8;
            if (Payload[o + 1] > 3) continue;
            list.Add(new(Payload[o], (Dir)Payload[o + 1], I32(o + 2), Payload[o + 6], Math.Max((byte)1, Payload[o + 7])));
        }
        return list.ToArray();
    }

    private static Frame CrossingFrame(FrameType t, Crossing c)
    {
        var p = new byte[9];
        BinaryPrimitives.WriteInt32LittleEndian(p, c.Target.X);
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(4), c.Target.Y);
        p[8] = (byte)c.Dir;
        return new(t, p);
    }

    public Crossing? ReadCrossing()
    {
        if (Payload.Length < 9 || Payload[8] > 3) return null;
        return new Crossing((Dir)Payload[8], new Point(I32(0), I32(4)));
    }

    public static Frame Hello(HelloInfo h)
    {
        var nameBytes = Encoding.UTF8.GetBytes(h.Name);
        if (nameBytes.Length > 64) nameBytes = nameBytes[..64];
        var versionBytes = Encoding.UTF8.GetBytes(h.AppVersion ?? "");
        if (versionBytes.Length > 40) versionBytes = versionBytes[..40];
        var monitors = h.Monitors.Take(HelloInfo.MaxMonitors).ToArray();
        var ids = monitors.Select(m => { var b = Encoding.UTF8.GetBytes(m.Id ?? ""); return b.Length > 40 ? b[..40] : b; }).ToArray();
        int udpCount = Math.Min(8, h.UdpAddresses?.Length ?? 0);
        var deskBytes = Encoding.UTF8.GetBytes(h.DeskName ?? "");
        if (deskBytes.Length > 40) deskBytes = deskBytes[..40];
        var peerShiftBytes = Encoding.UTF8.GetBytes(h.PeerShifts ?? "");
        var myShiftBytes = Encoding.UTF8.GetBytes(h.MyShifts ?? "");
        // Each fits easily (a few screens of "id=dx,dy"); a Hello must stay inside one BLE packet (~520 bytes).
        if (peerShiftBytes.Length > 200) peerShiftBytes = [];
        if (myShiftBytes.Length > 200) myShiftBytes = [];
        var p = new byte[HelloInfo.FixedSize + monitors.Length * HelloInfo.MonitorSize + ids.Sum(b => 1 + b.Length) + 1 + versionBytes.Length + 3 + udpCount * 4 + 9 + deskBytes.Length + 4
            + 2 + peerShiftBytes.Length + 2 + myShiftBytes.Length + 4 + 1 + monitors.Length + nameBytes.Length];
        p[0] = HelloInfo.Version;
        p[1] = (byte)(h.CaptureEnabled ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(2), h.PeerOrigin.X);
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(6), h.PeerOrigin.Y);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(10), (ushort)Math.Clamp(h.Screen.Width, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(12), (ushort)Math.Clamp(h.Screen.Height, 0, 65535));
        BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(14), h.PlacementUpdated);
        h.Nonce.AsSpan(0, 16).CopyTo(p.AsSpan(22));
        p[38] = (byte)monitors.Length;
        int o = HelloInfo.FixedSize;
        for (int i = 0; i < monitors.Length; i++)
        {
            var m = monitors[i];
            BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(o), m.Bounds.X);
            BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(o + 4), m.Bounds.Y);
            BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(o + 8), m.Bounds.Width);
            BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(o + 12), m.Bounds.Height);
            p[o + 16] = (byte)Math.Clamp(m.Number, 0, 255);
            o += HelloInfo.MonitorSize;
            p[o++] = (byte)ids[i].Length;          // v6: the panel's identity follows each monitor
            ids[i].CopyTo(p, o);
            o += ids[i].Length;
        }
        p[o++] = (byte)versionBytes.Length;
        versionBytes.CopyTo(p, o);
        o += versionBytes.Length;
        // Where this PC listens for the UDP pixel path (port 0 = not offered), then the name to the end.
        var addrs = (h.UdpAddresses ?? []).Take(8).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(o), h.UdpPort);
        p[o + 2] = (byte)addrs.Length;
        o += 3;
        foreach (var a in addrs) { a.GetAddressBytes().AsSpan(0, 4).CopyTo(p.AsSpan(o)); o += 4; }
        // v7: the name of the desk this PC believes it is at, and when that name was set.
        BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(o), h.DeskNameUpdated);
        p[o + 8] = (byte)deskBytes.Length;
        o += 9;
        deskBytes.CopyTo(p, o);
        o += deskBytes.Length;
        // v8: which of the receiver's screen arrangements PeerOrigin was placed against.
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(o), h.ReceiverView);
        o += 4;
        // v9: screens moved on their own - the receiver's (PeerShifts) and the sender's (MyShifts), as Layout.FormatShifts.
        foreach (var b in new[] { peerShiftBytes, myShiftBytes })
        {
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(o), (ushort)b.Length);
            o += 2;
            b.CopyTo(p, o);
            o += b.Length;
        }
        // v10: which desk the placement belongs to (Layout.DeskPrint; 0 = none).
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(o), h.PlacementDesk);
        o += 4;
        // v11: the number Display settings shows for each monitor (0 = not known), in the same order.
        p[o++] = (byte)monitors.Length;
        foreach (var m in monitors) p[o++] = (byte)Math.Clamp(m.Shown, 0, 255);
        nameBytes.CopyTo(p, o);
        return new(FrameType.Hello, p);
    }

    public static Frame HelloAck(ReadOnlySpan<byte> peerNonce) => new(FrameType.HelloAck, peerNonce[..16].ToArray());

    // ---- window mirroring ----
    public const int MirrorChunkHeader = 16;

    /// <summary>Which mirror a mirror frame belongs to (its first byte).</summary>
    public static byte MirrorIdOf(Frame f) => f.Payload.Length > 0 ? f.Payload[0] : (byte)0;

    public static Frame MirrorBegin(byte id, int w, int h, string title = "")
    {
        var t = Encoding.UTF8.GetBytes(title.Length > 120 ? title[..120] : title);
        var p = new byte[5 + t.Length];
        p[0] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), (ushort)Math.Clamp(w, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), (ushort)Math.Clamp(h, 0, 65535));
        t.CopyTo(p, 5);
        return new(FrameType.MirrorBegin, p);
    }

    /// <summary>The source window's title carried in a MirrorBegin.</summary>
    public static string MirrorTitleOf(Frame begin) =>
        begin.Payload.Length > 5 ? Encoding.UTF8.GetString(begin.Payload, 5, begin.Payload.Length - 5) : "";

    /// <summary>One chunk of a captured region's JPEG. The region and keyframe flag ride in every chunk so a
    /// frame reassembles whatever order chunks arrive, and a keyframe alone (region = the whole window) tells
    /// the receiver the source size even if MirrorBegin was lost.</summary>
    public static Frame MirrorChunk(byte id, ushort frameId, ushort index, ushort count, int x, int y, int w, int h, bool keyframe, ReadOnlySpan<byte> data)
    {
        var p = new byte[MirrorChunkHeader + data.Length];
        p[0] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), frameId);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), index);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(5), count);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(7), (ushort)Math.Clamp(x, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(9), (ushort)Math.Clamp(y, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(11), (ushort)Math.Clamp(w, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(13), (ushort)Math.Clamp(h, 0, 65535));
        p[15] = keyframe ? (byte)1 : (byte)0;
        data.CopyTo(p.AsSpan(MirrorChunkHeader));
        return new(FrameType.MirrorChunk, p);
    }

    /// <summary>The mirrored window's DalSegno identity (see <see cref="DalSegnoLink"/>); at most 250 characters.</summary>
    public static Frame MirrorIdentity(byte id, string identity)
    {
        var t = Encoding.UTF8.GetBytes(identity.Length > 250 ? identity[..250] : identity);
        var p = new byte[1 + t.Length];
        p[0] = id;
        t.CopyTo(p, 1);
        return new(FrameType.MirrorIdentity, p);
    }

    public static string MirrorIdentityOf(Frame f) =>
        f.Payload.Length > 1 ? Encoding.UTF8.GetString(f.Payload, 1, f.Payload.Length - 1) : "";

    /// <summary>DalSegno's rules in chunks: id(1) index(1) total(1) + UTF-8. Up to 255 chunks of 380 bytes.</summary>
    public static IEnumerable<Frame> DalSegnoRules(byte id, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        const int chunk = 380;
        int total = Math.Max(1, (bytes.Length + chunk - 1) / chunk);
        if (total > 255) throw new ArgumentException($"DalSegno's rules are too long to send ({bytes.Length} bytes)");
        for (int i = 0; i < total; i++)
        {
            int start = i * chunk, len = Math.Max(0, Math.Min(chunk, bytes.Length - start));
            var p = new byte[3 + len];
            p[0] = id; p[1] = (byte)i; p[2] = (byte)total;
            if (len > 0) bytes.AsSpan(start, len).CopyTo(p.AsSpan(3));
            yield return new(FrameType.DalSegnoRules, p);
        }
    }

    public static Frame MirrorEnd(byte id) => new(FrameType.MirrorEnd, [id]);

    public static Frame MirrorStop(byte id) => new(FrameType.MirrorStop, [id]);
    public static Frame MirrorDropped(byte id, bool home) => new(FrameType.MirrorDropped, [id, (byte)(home ? 1 : 0)]);
    public static Frame MirrorMaximize(byte id) => new(FrameType.MirrorMaximize, [id]);
    public static Frame MirrorCarry(byte id, bool on) => new(FrameType.MirrorCarry, [id, (byte)(on ? 1 : 0)]);

    public static Frame MirrorResize(byte id, int w, int h)
    {
        var p = new byte[5];
        p[0] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), (ushort)Math.Clamp(w, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), (ushort)Math.Clamp(h, 0, 65535));
        return new(FrameType.MirrorResize, p);
    }

    // ---- interacting with a mirror (viewer -> source) ----
    public static Frame MirrorPointer(byte id, int x, int y)
    {
        var p = new byte[5];
        p[0] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), (ushort)Math.Clamp(x, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), (ushort)Math.Clamp(y, 0, 65535));
        return new(FrameType.MirrorPointer, p);
    }

    public static Frame MirrorMouse(byte id, byte kind, int x, int y, byte button, int delta)
    {
        var p = new byte[9];
        p[0] = id;
        p[1] = kind;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), (ushort)Math.Clamp(x, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), (ushort)Math.Clamp(y, 0, 65535));
        p[6] = button;
        BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(7), (short)Math.Clamp(delta, short.MinValue, short.MaxValue));
        return new(FrameType.MirrorMouse, p);
    }

    public static Frame MirrorKey(byte id, ushort vk, ushort scan, bool up, bool extended)
    {
        var p = new byte[6];
        p[0] = id;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), vk);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), scan);
        p[5] = (byte)((up ? 1 : 0) | (extended ? 2 : 0));
        return new(FrameType.MirrorKey, p);
    }

    public static IEnumerable<Frame> ClipboardText(byte id, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        const int chunk = 400;
        int total = Math.Max(1, (bytes.Length + chunk - 1) / chunk);
        if (total > 255) { total = 255; bytes = bytes[..(255 * chunk)]; }
        for (int i = 0; i < total; i++)
        {
            int len = Math.Min(chunk, bytes.Length - i * chunk);
            var p = new byte[3 + len];
            p[0] = id; p[1] = (byte)i; p[2] = (byte)total;
            bytes.AsSpan(i * chunk, len).CopyTo(p.AsSpan(3));
            yield return new Frame(FrameType.Clipboard, p);
        }
    }

    /// <summary>An encoded picture in chunks of <paramref name="chunk"/> bytes (400 fits a BLE write, 1200 a datagram).</summary>
    public static IEnumerable<Frame> ClipboardImage(byte id, byte[] data, int chunk)
    {
        int total = Math.Max(1, (data.Length + chunk - 1) / chunk);
        for (int i = 0; i < total; i++)
        {
            int len = Math.Min(chunk, data.Length - i * chunk);
            var p = new byte[5 + len];
            p[0] = id;
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(1), (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), (ushort)total);
            data.AsSpan(i * chunk, len).CopyTo(p.AsSpan(5));
            yield return new Frame(FrameType.ClipboardImage, p);
        }
    }
}

/// <summary>
/// Handshake payload. Both sides send one when the link comes up and answer with HelloAck carrying the
/// peer's nonce; input is only accepted once our own nonce has been acknowledged. <see cref="PeerOrigin"/>
/// is where the sender believes the receiver's origin sits, in the sender's pixels; placements are
/// compared by timestamp so that whichever PC was configured last wins. Monitors are the sender's own.
/// <see cref="ReceiverView"/> is Layout.ViewHash of the receiver's monitors as the sender knows them (0 = none):
/// a placement made against another arrangement of the receiver's screens belongs to another desk.
/// <see cref="PlacementDesk"/> is Layout.DeskPrint of the desk the sender files its placement under (0 = none):
/// with one screen the receiver's arrangement is the same at every desk, but the sender's screens are not.
/// </summary>
public sealed record HelloInfo(bool CaptureEnabled, Point PeerOrigin, Size Screen, long PlacementUpdated, byte[] Nonce, MonitorRect[] Monitors, string Name, string AppVersion = "",
    ushort UdpPort = 0, IPAddress[]? UdpAddresses = null, string DeskName = "", long DeskNameUpdated = 0, uint ReceiverView = 0,
    string PeerShifts = "", string MyShifts = "", uint PlacementDesk = 0)
{
    public const byte Version = 11;   // 5: UDP port+addresses; 6: a monitor id per monitor; 7: the current desk's name and when it was set; 8: ReceiverView; 9: screens moved on their own; 10: PlacementDesk; 11: Display settings' number per monitor
    public const int FixedSize = 1 + 1 + 4 + 4 + 2 + 2 + 8 + 16 + 1;
    public const int MonitorSize = 17;
    public const int MaxMonitors = 16;

    public static HelloInfo? Parse(Frame f)
    {
        var p = f.Payload;
        if (f.Type != FrameType.Hello || p.Length < FixedSize || p[0] != Version) return null;
        int count = p[38];
        int o = FixedSize;
        var monitors = new MonitorRect[count];
        for (int i = 0; i < count; i++)
        {
            if (p.Length < o + MonitorSize + 1) return null;
            var bounds = new Rectangle(
                BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(o)),
                BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(o + 4)),
                BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(o + 8)),
                BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(o + 12)));
            int number = p[o + 16];
            o += MonitorSize;
            int idLen = p[o++];
            if (p.Length < o + idLen) return null;
            monitors[i] = new MonitorRect(bounds, number, Encoding.UTF8.GetString(p, o, idLen));
            o += idLen;
        }
        if (p.Length < o + 1) return null;
        int versionLen = p[o++];
        if (p.Length < o + versionLen) return null;
        string appVersion = Encoding.UTF8.GetString(p, o, versionLen);
        o += versionLen;
        if (p.Length < o + 3) return null;
        ushort udpPort = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o));
        int udpCount = p[o + 2];
        o += 3;
        if (p.Length < o + udpCount * 4) return null;
        var udpAddrs = new IPAddress[udpCount];
        for (int i = 0; i < udpCount; i++, o += 4) udpAddrs[i] = new IPAddress(p.AsSpan(o, 4));
        if (p.Length < o + 9) return null;
        long deskUpdated = BinaryPrimitives.ReadInt64LittleEndian(p.AsSpan(o));
        int deskLen = p[o + 8];
        o += 9;
        if (p.Length < o + deskLen) return null;
        string deskName = Encoding.UTF8.GetString(p, o, deskLen);
        o += deskLen;
        if (p.Length < o + 4) return null;
        uint receiverView = BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(o));
        o += 4;
        var shifts = new string[2];
        for (int i = 0; i < 2; i++)
        {
            if (p.Length < o + 2) return null;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o));
            o += 2;
            if (p.Length < o + len) return null;
            shifts[i] = Encoding.UTF8.GetString(p, o, len);
            o += len;
        }
        if (p.Length < o + 4) return null;
        uint placementDesk = BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(o));
        o += 4;
        if (p.Length < o + 1 || p[o] != count || p.Length < o + 1 + count) return null;
        o++;
        for (int i = 0; i < count; i++) monitors[i] = monitors[i] with { Shown = p[o++] };
        return new HelloInfo(
            p[1] != 0,
            new Point(BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(2)), BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(6))),
            new Size(BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(10)), BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(12))),
            BinaryPrimitives.ReadInt64LittleEndian(p.AsSpan(14)),
            p.AsSpan(22, 16).ToArray(),
            monitors,
            Encoding.UTF8.GetString(p, o, p.Length - o),
            appVersion,
            udpPort,
            udpAddrs,
            deskName,
            deskUpdated,
            receiverView,
            shifts[0],
            shifts[1],
            placementDesk);
    }
}

/// <summary>
/// AES-GCM framing. Packet = counter(8, big-endian) || ciphertext || tag(16).
/// Nonce = direction(1) || channel(1) || 0(2) || counter(8). Counters start from the wall clock so they
/// stay unique across restarts. The receiver keeps a sliding window of the last 64 counters:
/// packets may arrive slightly out of order (BLE callbacks run concurrently) but never twice,
/// and anything older than the window is dropped.
/// The direction byte is 1 for frames sent by the BLE central and 2 for the peripheral. The channel byte is 0
/// for BLE and 1 for the UDP pixel path: same key, but two independent counter streams must never share a
/// nonce space under GCM, and each path keeps its own replay window since they reorder against each other.
/// </summary>
public sealed class Crypto : IDisposable
{
    private static readonly byte[] Salt = Encoding.ASCII.GetBytes("Glissando-v1");
    private readonly AesGcm _aes;
    private readonly byte _dirSend, _dirRecv, _channel;
    private long _sendCounter;
    private long _highest = -1;   // highest counter accepted so far
    private ulong _window;        // bit i set = counter (_highest - i) has been accepted
    private const int WindowSize = 64;
    private readonly object _gate = new();

    public const int Overhead = 8 + 16;

    public Crypto(string passphrase, bool isCentral, byte channel = 0) : this(DeriveKey(passphrase), isCentral, channel) { }

    /// <summary>The passphrase's key: 200 000 rounds of PBKDF2, a noticeable fraction of a second.</summary>
    public static byte[] DeriveKey(string passphrase) => Rfc2898DeriveBytes.Pbkdf2(passphrase, Salt, 200_000, HashAlgorithmName.SHA256, 32);

    public Crypto(byte[] key, bool isCentral, byte channel = 0)
    {
        _channel = channel;
        _aes = new AesGcm(key, 16);
        _dirSend = isCentral ? (byte)1 : (byte)2;
        _dirRecv = isCentral ? (byte)2 : (byte)1;
        _sendCounter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() << 12;
    }

    public byte[] Seal(ReadOnlySpan<byte> plain)
    {
        long counter = Interlocked.Increment(ref _sendCounter);
        var packet = new byte[8 + plain.Length + 16];
        BinaryPrimitives.WriteInt64BigEndian(packet, counter);
        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = _dirSend;
        nonce[1] = _channel;
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], counter);
        lock (_gate)
            _aes.Encrypt(nonce, plain, packet.AsSpan(8, plain.Length), packet.AsSpan(8 + plain.Length, 16));
        return packet;
    }

    public bool Open(ReadOnlySpan<byte> packet, out byte[] plain)
    {
        plain = [];
        if (packet.Length < Overhead) return false;
        long counter = BinaryPrimitives.ReadInt64BigEndian(packet);
        Span<byte> nonce = stackalloc byte[12];
        nonce[0] = _dirRecv;
        nonce[1] = _channel;
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], counter);
        var body = new byte[packet.Length - Overhead];
        lock (_gate)
        {
            long behind = _highest - counter; // negative = newer than anything seen
            if (_highest >= 0 && behind >= WindowSize) return false;                       // too old
            if (_highest >= 0 && behind >= 0 && ((_window >> (int)behind) & 1) != 0) return false; // replay
            try
            {
                _aes.Decrypt(nonce, packet.Slice(8, body.Length), packet[^16..], body);
            }
            catch (CryptographicException) { return false; }

            if (_highest < 0 || behind < 0)
            {
                long shift = _highest < 0 ? WindowSize : -behind;
                _window = shift >= WindowSize ? 0 : _window << (int)shift;
                _window |= 1;
                _highest = counter;
            }
            else
            {
                _window |= 1UL << (int)behind;
            }
        }
        plain = body;
        return true;
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>
/// The crypto of one screen-satellite link (a phone, a Raspberry Pi), where one PC talks to several satellites and
/// several satellites to one PC under the same passphrase. Each side's counters start from its own clock, so two
/// links sealing under the passphrase's key could reuse a nonce: GCM's one fatal mistake. Satellites that say
/// version 2 in their hello therefore move to a key of their own for the link, HMAC-SHA256(passphrase key,
/// "Glissando-link-v2" || central's nonce || peripheral's nonce), as soon as each side holds both nonces. The
/// handshake (hellos, acks, pings) stays under the passphrase's key, a handful of frames; once the link key is in
/// use nothing else is accepted under the passphrase's. Version 1 apps keep the passphrase's key throughout.
/// </summary>
public sealed class LinkCrypto
{
    private readonly byte[] _key;
    private readonly bool _central;
    private readonly byte _channel;
    private readonly Crypto _base;
    private readonly Crypto _baseSealer;
    private volatile Crypto? _session;

    /// <param name="baseSealer">One sealer shared by every link of this PC under the passphrase's key, so its
    /// counter, and so its nonces, never repeat across them.</param>
    public LinkCrypto(byte[] key, bool isCentral, byte channel, Crypto? baseSealer = null)
    {
        _key = key;
        _central = isCentral;
        _channel = channel;
        _base = new Crypto(key, isCentral, channel);
        _baseSealer = baseSealer ?? _base;
    }

    public bool HasSession => _session != null;

    public static byte[] SessionKey(byte[] key, ReadOnlySpan<byte> centralNonce, ReadOnlySpan<byte> peripheralNonce)
    {
        var label = Encoding.ASCII.GetBytes("Glissando-link-v2");
        var data = new byte[label.Length + centralNonce.Length + peripheralNonce.Length];
        label.CopyTo(data, 0);
        centralNonce.CopyTo(data.AsSpan(label.Length));
        peripheralNonce.CopyTo(data.AsSpan(label.Length + centralNonce.Length));
        return HMACSHA256.HashData(key, data);
    }

    public void StartSession(ReadOnlySpan<byte> centralNonce, ReadOnlySpan<byte> peripheralNonce)
    {
        var k = SessionKey(_key, centralNonce, peripheralNonce);
        _sessionKey = k;
        _session = new Crypto(k, _central, _channel);
    }

    public void EndSession() { _session = null; _sessionKey = null; }

    private volatile byte[]? _sessionKey;

    /// <summary>The link's key (the session's once there is one) on another channel, with counters of its own: the
    /// phone's screen over TCP (Phone/PhoneScreen.cs) uses channel 3.</summary>
    public Crypto Channel(byte channel) => new(_sessionKey ?? _key, _central, channel);

    public static bool IsHandshake(FrameType t) => t is FrameType.PhoneHello or FrameType.HelloAck or FrameType.Ping or FrameType.Pong;

    public byte[] Seal(Frame f)
        => (_session is { } s && !IsHandshake(f.Type) ? s : _baseSealer).Seal(f.Encode());

    /// <summary>Opens a packet under the link's key or the passphrase's; under the latter only handshake frames
    /// pass once the link's key is in use.</summary>
    public bool Open(ReadOnlySpan<byte> packet, out Frame frame)
    {
        frame = default!;
        var s = _session;
        if (s != null && s.Open(packet, out var plain)) return Frame.TryDecode(plain, out frame);
        if (!_base.Open(packet, out plain) || !Frame.TryDecode(plain, out frame)) return false;
        return s == null || IsHandshake(frame.Type);
    }
}

/// <summary>
/// The passphrase is the only thing between a stranger with a BLE sniffer and every key typed across the link:
/// the GATT link itself is unpaired and unencrypted, so anyone in radio range can record the packets and try
/// passphrases offline against a recorded Hello. A generated one is 24 random Crockford base32 characters
/// (120 bits), out of reach of any such search. The old generator's four words from sixteen plus a number gave
/// about 26 bits, which a GPU gets through in minutes; those still work but count as weak.
/// </summary>
public static class Passphrases
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // Crockford: no I, L, O, U
    private const int Chars = 24, Group = 4;

    /// <summary>A passphrase made up by hand must be at least this long.</summary>
    public const int MinCustomLength = 20;

    public static string Generate()
    {
        Span<char> c = stackalloc char[Chars];
        for (int i = 0; i < Chars; i++) c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Format(c);
    }

    /// <summary>A generated code typed by hand comes back in its canonical form whatever the case, spacing or
    /// dashes, and with the letters Crockford reads as digits (O as 0, I and L as 1). Anything else is returned
    /// trimmed but otherwise as typed, so an existing passphrase keeps deriving the same key.</summary>
    public static string Normalize(string typed)
    {
        typed = typed.Trim();
        var c = new List<char>(Chars);
        foreach (var ch in typed.ToUpperInvariant())
        {
            if (ch is '-' or ' ' or '\t') continue;
            char d = ch switch { 'O' => '0', 'I' or 'L' => '1', _ => ch };
            if (Alphabet.IndexOf(d) < 0) return typed;
            c.Add(d);
        }
        return c.Count == Chars ? Format(c.ToArray()) : typed;
    }

    public static bool IsGenerated(string p) => p.Length == Chars + Chars / Group - 1 && Normalize(p) == p;

    /// <summary>Generated, or long enough that guessing it offline is not practical. One from the old generator
    /// is long enough yet holds only ~26 bits, so it is recognised by its shape.</summary>
    public static bool IsStrong(string p) => IsGenerated(p) || (p.Length >= MinCustomLength && !OldGenerated.IsMatch(p));

    private static readonly System.Text.RegularExpressions.Regex OldGenerated =
        new(@"^((cello|viola|oboe|harp|flute|tuba|lute|horn|drum|fife|bell|reed|organ|gong|lyre|pipe)-){4}\d{3}$");

    private static string Format(ReadOnlySpan<char> c)
    {
        var sb = new StringBuilder(Chars + Chars / Group);
        for (int i = 0; i < c.Length; i++)
        {
            if (i > 0 && i % Group == 0) sb.Append('-');
            sb.Append(c[i]);
        }
        return sb.ToString();
    }
}

/// <summary>
/// How often mouse moves may go out. A BLE central's WriteWithoutResponse completes as soon as Windows has
/// buffered the packet, not when the radio has sent it, so the send queue never looks backed up: a wired mouse
/// reporting at 500-1000 Hz filled the stack's own buffer on 2026-10-05 and the round trip climbed to seconds,
/// with the peer dropping moves that arrived too late for its replay window. Spacing moves out lets the ones
/// that arrive in between coalesce into one; the gap widens when the measured round trip shows a backlog anyway.
/// </summary>
/// <summary>
/// The least time between any two packets, from the round trip: none on a healthy link, then rising to 40 ms
/// (25 packets/s) as the round trip shows a backlog. Moves still coalesce behind it, keys and control frames
/// just wait their turn; together this keeps the stack's hidden buffer from filling (see MovePacing).
/// </summary>
public static class SendPacing
{
    public static int GapMs(double rttMs) => rttMs switch
    {
        < 150 => 0,
        < 400 => 15,
        < 1000 => 25,
        _ => 40,
    };
}

public static class MovePacing
{
    public const int BaseGapMs = 8;
    public const int MaxGapMs = 60;

    // Backs off from 40 ms on, to up to 60 ms between moves: with the roles turned round on 2026-10-06 (the
    // peer as BLE peripheral, its moves going out as notifications) the gentler 60 ms / 40 ms curve still let
    // the round trip climb to 800 ms whenever that PC drove this one.
    public static int GapMs(double rttMs)
    {
        if (rttMs < 40) return BaseGapMs;
        return (int)Math.Clamp(rttMs / 3, 15, MaxGapMs);
    }
}

/// <summary>A phone or Pi linked to the other PC but lying at an edge of this PC's screens (Frame.PhonePlace):
/// its tag (sent back in PhoneCross), the edge, this PC's display number, and its part of a shared edge.</summary>
public readonly record struct PeerSatellite(byte Tag, Dir Edge, int Monitor, int Segment, int Segments);
