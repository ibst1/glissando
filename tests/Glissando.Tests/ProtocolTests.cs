using System.Drawing;
using Xunit;

namespace Glissando.Tests;

public class ProtocolTests
{
    [Fact]
    public void Hello_RoundTrips()
    {
        var nonce = Enumerable.Range(0, 16).Select(i => (byte)(i * 7)).ToArray();
        MonitorRect[] monitors =
        [
            new(new Rectangle(0, 1200, 2560, 1440), 1),
            new(new Rectangle(2560, 0, 1920, 1200), 4, Shown: 1),
        ];
        var info = new HelloInfo(true, new Point(-640, 0), new Size(7680, 2640), 1234567890123, nonce, monitors, "Lärkan", "0.3.9+abc1234.dirty",
            DeskName: "Hemma", DeskNameUpdated: 42, ReceiverView: 0xDEADBEEF, PeerShifts: "DEL%2F1=10,-20", MyShifts: "#2=0,1080", PlacementDesk: 0xCAFEF00D);

        var frame = Frame.Hello(info);
        Assert.True(Frame.TryDecode(frame.Encode(), out var decoded));
        var parsed = HelloInfo.Parse(decoded);

        Assert.NotNull(parsed);
        Assert.Equal(info.CaptureEnabled, parsed!.CaptureEnabled);
        Assert.Equal(info.PeerOrigin, parsed.PeerOrigin);
        Assert.Equal(info.Screen, parsed.Screen);
        Assert.Equal(info.PlacementUpdated, parsed.PlacementUpdated);
        Assert.Equal(info.Nonce, parsed.Nonce);
        Assert.Equal(monitors, parsed.Monitors);
        Assert.Equal("Lärkan", parsed.Name);
        Assert.Equal("0.3.9+abc1234.dirty", parsed.AppVersion);
        Assert.Equal("Hemma", parsed.DeskName);
        Assert.Equal(42, parsed.DeskNameUpdated);
        Assert.Equal(0xDEADBEEFu, parsed.ReceiverView);
        Assert.Equal("DEL%2F1=10,-20", parsed.PeerShifts);
        Assert.Equal("#2=0,1080", parsed.MyShifts);
        Assert.Equal(0xCAFEF00Du, parsed.PlacementDesk);
    }

    [Fact]
    public void Identify_IsAnEmptyFrame()
    {
        Assert.True(Frame.TryDecode(Frame.Identify().Encode(), out var f));
        Assert.Equal(FrameType.Identify, f.Type);
        Assert.Empty(f.Payload);
    }

    [Fact]
    public void Hello_WithoutMonitorsOrVersion_StillParses()
    {
        var frame = Frame.Hello(new HelloInfo(false, Point.Empty, new Size(1, 1), 0, new byte[16], [], "x"));
        var parsed = HelloInfo.Parse(frame);
        Assert.NotNull(parsed);
        Assert.Equal("x", parsed!.Name);
        Assert.Equal("", parsed.AppVersion);
    }

    [Fact]
    public void Hello_WithAnotherVersion_IsRejected()
    {
        var frame = Frame.Hello(new HelloInfo(true, Point.Empty, new Size(1, 1), 0, new byte[16], [], "x"));
        frame.Payload[0] = 2;
        Assert.Null(HelloInfo.Parse(frame));
    }

    [Fact]
    public void EnterAndReturnEdge_RoundTrip()
    {
        var c = new Crossing(Dir.Up, new Point(-5, 123456));
        Assert.Equal(c, Frame.Enter(c).ReadCrossing());
        Assert.Equal(c, Frame.ReturnEdge(c).ReadCrossing());
    }

    [Fact]
    public void Reliable_WrapsAndUnwrapsAnInnerFrame()
    {
        var inner = Frame.Key(0x43, 0x2E, up: false, extended: false);
        var wrapped = Frame.Reliable(4242, inner.Encode());
        Assert.True(Frame.TryDecode(wrapped.Encode(), out var w));
        Assert.Equal(FrameType.Reliable, w.Type);
        Assert.Equal(4242u, w.U32(0));
        Assert.True(Frame.TryDecode(w.Payload[4..], out var back));
        Assert.Equal(FrameType.Key, back.Type);
        Assert.Equal(0x43, back.U16(0));
        Assert.False((back.Payload[4] & 1) != 0); // down
    }

    [Fact]
    public void Ack_RoundTrips()
    {
        Assert.Equal(123456u, Frame.Ack(123456).U32(0));
    }

    [Fact]
    public void Ping_CarriesTheTimestampAndPongEchoesIt()
    {
        var ping = Frame.Ping(987654321);
        Assert.Equal(987654321, ping.I64(0));
        Assert.Equal(987654321, Frame.Pong(ping.Payload).I64(0));
    }

    [Fact]
    public void Clipboard_SplitsIntoChunksThatReassemble()
    {
        var text = string.Concat(Enumerable.Repeat("åäö0123456789", 200));
        var chunks = Frame.ClipboardText(7, text).ToArray();
        Assert.True(chunks.Length > 1);
        Assert.All(chunks, c => Assert.Equal(7, c.Payload[0]));
        Assert.All(chunks, c => Assert.Equal(chunks.Length, c.Payload[2]));
        var bytes = chunks.OrderBy(c => c.Payload[1]).SelectMany(c => c.Payload[3..]).ToArray();
        Assert.Equal(text, System.Text.Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Crypto_SealsAndOpens_AndRejectsReplaysAndWrongKeys()
    {
        using var central = new Crypto("correct horse", isCentral: true);
        using var peripheral = new Crypto("correct horse", isCentral: false);
        using var stranger = new Crypto("wrong key", isCentral: false);

        var packet = central.Seal([1, 2, 3, 4]);
        Assert.True(peripheral.Open(packet, out var plain));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, plain);

        Assert.False(peripheral.Open(packet, out _));   // replay
        Assert.False(stranger.Open(central.Seal([9]), out _)); // wrong passphrase
        Assert.False(central.Open(central.Seal([9]), out _));  // reflected back to the sender: wrong direction
    }

    [Fact]
    public void Crypto_AcceptsSlightReorderingButNeverDuplicates()
    {
        using var a = new Crypto("k", true);
        using var b = new Crypto("k", false);
        var p1 = a.Seal([1]); var p2 = a.Seal([2]); var p3 = a.Seal([3]);
        Assert.True(b.Open(p3, out _));   // newest first
        Assert.True(b.Open(p1, out _));   // older ones still accepted
        Assert.True(b.Open(p2, out _));
        Assert.False(b.Open(p2, out _));  // but only once each
        Assert.False(b.Open(p1, out _));
        Assert.False(b.Open(p3, out _));

        // Anything more than 64 behind the newest is dropped.
        var old = a.Seal([4]);
        for (int i = 0; i < 70; i++) Assert.True(b.Open(a.Seal([9]), out _));
        Assert.False(b.Open(old, out _));
    }

    [Fact]
    public void Crypto_CountersAreIncreasingAcrossPackets()
    {
        using var a = new Crypto("k", true);
        using var b = new Crypto("k", false);
        for (int i = 0; i < 50; i++) Assert.True(b.Open(a.Seal([(byte)i]), out _));
    }

    [Fact]
    public void Settings_OtherMonitorList_RoundTrips()
    {
        var s = new Settings();
        MonitorRect[] monitors = [new(new Rectangle(0, 0, 1920, 1200), 1), new(new Rectangle(1920, -300, 2560, 1440), 3)];
        s.OtherMonitorList = monitors;
        Assert.Equal("0,0,1920,1200,1;1920,-300,2560,1440,3", s.OtherMonitors);
        Assert.Equal(monitors, s.OtherMonitorList);
        s.OtherMonitors = "garbage";
        Assert.Empty(s.OtherMonitorList);
        // A monitor identity (EDID model + serial) rides as a sixth field; absent when unknown, as above.
        MonitorRect[] withIds = [new(new Rectangle(0, 0, 1920, 1200), 1, "DEL4362-H986684"), new(new Rectangle(1920, 0, 1920, 1200), 2)];
        s.OtherMonitorList = withIds;
        Assert.Equal("0,0,1920,1200,1,DEL4362-H986684;1920,0,1920,1200,2", s.OtherMonitors);
        Assert.Equal(withIds, s.OtherMonitorList);
    }
}

public class MovePacingTests
{
    [Theory]
    [InlineData(0, MovePacing.BaseGapMs)]     // no round trip measured yet
    [InlineData(35, MovePacing.BaseGapMs)]    // a healthy link
    [InlineData(120, 40)]                     // a backlog: back off
    [InlineData(3000, MovePacing.MaxGapMs)]   // never slower than about 16 moves a second
    public void GapFollowsRoundTrip(double rtt, int expected) => Assert.Equal(expected, MovePacing.GapMs(rtt));
}

public class MirrorFrameTests
{
    private static Frame RoundTrip(Frame f)
    {
        Assert.True(Frame.TryDecode(f.Encode(), out var back));
        return back;
    }

    [Fact]
    public void EveryMirrorFrame_CarriesItsId()
    {
        byte[] data = [1, 2, 3];
        Assert.Equal(7, Frame.MirrorIdOf(RoundTrip(Frame.MirrorBegin(7, 800, 600, "Doc"))));
        Assert.Equal(8, Frame.MirrorIdOf(RoundTrip(Frame.MirrorChunk(8, 1, 0, 1, 0, 0, 128, 128, true, data))));
        Assert.Equal(9, Frame.MirrorIdOf(RoundTrip(Frame.MirrorEnd(9))));
        Assert.Equal(10, Frame.MirrorIdOf(RoundTrip(Frame.MirrorPointer(10, 5, 6))));
        Assert.Equal(11, Frame.MirrorIdOf(RoundTrip(Frame.MirrorMouse(11, 1, 5, 6, 1, 0))));
        Assert.Equal(12, Frame.MirrorIdOf(RoundTrip(Frame.MirrorKey(12, 0x41, 0x1E, false, false))));
        Assert.Equal(13, Frame.MirrorIdOf(RoundTrip(Frame.MirrorStop(13))));
        var resize = RoundTrip(Frame.MirrorResize(14, 1280, 720));
        Assert.Equal(14, Frame.MirrorIdOf(resize));
        Assert.Equal(1280, resize.U16(1));
        Assert.Equal(720, resize.U16(3));
    }

    [Fact]
    public void MirrorIdentity_CarriesIdAndIdentity()
    {
        var f = RoundTrip(Frame.MirrorIdentity(15, "rule:rapportvy"));
        Assert.Equal(15, Frame.MirrorIdOf(f));
        Assert.Equal("rule:rapportvy", Frame.MirrorIdentityOf(f));
        Assert.Equal("Viewer.exe|Höger", Frame.MirrorIdentityOf(RoundTrip(Frame.MirrorIdentity(1, "Viewer.exe|Höger"))));
    }

    [Fact]
    public void DalSegnoRules_ChunksReassembleInAnyOrder()
    {
        var text = "DalSegnoRules 1\ncomputer=PC-A\nstamp=20261208101500\npositioned=rapport\n[Rules]\n"
            + string.Concat(Enumerable.Range(0, 40).Select(i => $"regel{i}=/exe:msedge.exe /desktop:2 Förhandsgranskning {i}\n"));
        var frames = Frame.DalSegnoRules(4, text).Select(RoundTrip).ToList();
        Assert.True(frames.Count > 1);
        Assert.All(frames, f => Assert.Equal(FrameType.DalSegnoRules, f.Type));
        Assert.All(frames, f => Assert.Equal(frames.Count, f.Payload[2]));
        var bytes = frames.OrderBy(f => f.Payload[1]).SelectMany(f => f.Payload[3..]).ToArray();
        Assert.Equal(text, System.Text.Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Begin_CarriesSizeAndTitle()
    {
        var f = RoundTrip(Frame.MirrorBegin(3, 1920, 1080, "Rapport – Word"));
        Assert.Equal(1920, f.U16(1));
        Assert.Equal(1080, f.U16(3));
        Assert.Equal("Rapport – Word", Frame.MirrorTitleOf(f));
    }

    [Fact]
    public void Chunk_HeaderFieldsAndDataAfterTheId()
    {
        byte[] data = [9, 8, 7];
        var f = RoundTrip(Frame.MirrorChunk(5, 300, 2, 4, 256, 512, 128, 64, false, data));
        Assert.Equal(300, f.U16(1));
        Assert.Equal(2, f.U16(3));
        Assert.Equal(4, f.U16(5));
        Assert.Equal(256, f.U16(7));
        Assert.Equal(512, f.U16(9));
        Assert.Equal(128, f.U16(11));
        Assert.Equal(64, f.U16(13));
        Assert.Equal(0, f.Payload[15]);
        Assert.Equal(data, f.Payload[Frame.MirrorChunkHeader..]);
    }
}

public class SendPacingTests
{
    [Theory]
    [InlineData(30, 0)]       // healthy: no floor
    [InlineData(100, 0)]      // a slower but steady link
    [InlineData(200, 15)]     // a backlog building
    [InlineData(600, 25)]
    [InlineData(8700, 40)]    // RS -> LU, 2026-10-07
    public void FloorFollowsRoundTrip(double rtt, int expected) => Assert.Equal(expected, SendPacing.GapMs(rtt));
}

public class BatchTests
{
    [Fact]
    public void Batch_KeepsFramesAndOrder()
    {
        var frames = new[] { Frame.MouseMove(3, -4), Frame.Key(0x41, 0x1E, false, false), Frame.MouseMove(-1, 2), Frame.Ping(123456789) };
        var batch = Frame.Batch(frames.Select(f => f.Encode()).ToList());
        Assert.True(Frame.TryDecode(batch.Encode(), out var back));
        Assert.Equal(FrameType.Batch, back.Type);
        var inner = Frame.Unbatch(back).ToList();
        Assert.Equal(frames.Length, inner.Count);
        for (int i = 0; i < frames.Length; i++)
        {
            Assert.True(Frame.TryDecode(inner[i], out var g));
            Assert.Equal(frames[i].Type, g.Type);
            Assert.Equal(frames[i].Payload, g.Payload);
        }
    }

    [Fact]
    public void Unbatch_StopsAtATruncatedFrame()
    {
        var ok = Frame.MouseMove(1, 1).Encode();
        var p = new byte[2 + ok.Length + 2 + 1];
        p[0] = (byte)ok.Length; ok.CopyTo(p, 2);
        p[2 + ok.Length] = 50;   // claims 50 bytes, has 1
        Assert.Single(Frame.Unbatch(new Frame(FrameType.Batch, p)));
    }

    [Fact]
    public void LinkCrypto_moves_to_a_key_of_its_own_and_then_takes_only_the_handshake_under_the_passphrase()
    {
        var key = Crypto.DeriveKey("correct horse");
        var pc = new LinkCrypto(key, isCentral: true, channel: 2);
        var sat = new LinkCrypto(key, isCentral: false, channel: 2);
        var other = new LinkCrypto(key, isCentral: false, channel: 2);
        var move = Frame.MouseButton(1, true);
        Assert.True(sat.Open(pc.Seal(move), out var f) && f.Type == FrameType.MouseButton);   // before: the passphrase's key
        byte[] cn = new byte[16], pn = new byte[16];
        cn[0] = 1; pn[0] = 2;
        pc.StartSession(cn, pn);
        sat.StartSession(cn, pn);
        var sealedMove = pc.Seal(move);
        Assert.True(sat.Open(sealedMove, out f) && f.Type == FrameType.MouseButton);
        Assert.False(other.Open(pc.Seal(move), out _));                 // another satellite cannot read this link
        var basePc = new LinkCrypto(key, isCentral: true, channel: 2);
        Assert.False(sat.Open(basePc.Seal(move), out _));               // nor is input under the passphrase's key taken now
        Assert.True(sat.Open(basePc.Seal(Frame.Ping(5)), out f) && f.Type == FrameType.Ping);   // the handshake is
    }

    [Fact]
    public void Link_key_matches_the_satellites_derivation()
    {
        // The same bytes as pi/tests (Python) and the Android app derive: HMAC-SHA256(key, label || central || peripheral).
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var k = LinkCrypto.SessionKey(key, Enumerable.Repeat((byte)0xAA, 16).ToArray(), Enumerable.Repeat((byte)0xBB, 16).ToArray());
        Assert.Equal("F9D93748B6DF3BB5772A430F0B87275905D78CE8E536A9CF0C50A8659F4F71A5", Convert.ToHexString(k));
    }
}
