using System.Text;

namespace Glissando.Phone;

/// <summary>
/// Clipboard text over a screen-satellite link, with a machine that says it takes it (version 3 or later in its
/// hello: the Mac app). It travels as the PCs' own Clipboard frames, id(1) index(1) total(1) + UTF-8, in chunks
/// small enough for one Bluetooth write. The machine the pointer leaves sends its text, if it changed, when the
/// pointer crosses: this PC on entering a satellite (PhoneLink) and on going back from being driven
/// (SatelliteServer); the other machine the same way round.
/// </summary>
public sealed class SatelliteClipboard
{
    /// <summary>Version in a hello from which the machine takes clipboard text.</summary>
    public const int Version = 3;
    private const int Chunk = 140;
    private const int MaxBytes = 255 * Chunk;

    /// <summary>The clipboard, set once at start (the tray marshals it to the UI thread).</summary>
    public static IClipboardAccess? Access { get; set; }
    /// <summary>Settings.SyncClipboard, read when needed.</summary>
    public static Func<bool> Enabled { get; set; } = () => false;

    private readonly Dictionary<byte, byte[]?[]> _in = [];
    private string? _lastSynced;
    private byte _id;

    /// <summary>The frames to send this machine's clipboard text, if it changed since the link last carried it.
    /// Reads the clipboard: call off the input-hook thread.</summary>
    public List<Frame> Outgoing()
    {
        var frames = new List<Frame>();
        if (!Enabled() || Access is not { } c) return frames;
        string? text;
        try { text = c.GetText(); } catch (Exception ex) { Log.Warn("clipboard read: " + ex.Message); return frames; }
        lock (_in)
        {
            if (string.IsNullOrEmpty(text) || text == _lastSynced) return frames;
            _lastSynced = text;
            _id++;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxBytes)
        {
            int n = MaxBytes;
            while (n > 0 && (bytes[n] & 0xC0) == 0x80) n--;   // cut on a character boundary
            bytes = bytes[..n];
        }
        int total = Math.Max(1, (bytes.Length + Chunk - 1) / Chunk);
        for (int i = 0; i < total; i++)
        {
            int len = Math.Min(Chunk, bytes.Length - i * Chunk);
            var p = new byte[3 + len];
            p[0] = _id; p[1] = (byte)i; p[2] = (byte)total;
            bytes.AsSpan(i * Chunk, len).CopyTo(p.AsSpan(3));
            frames.Add(new Frame(FrameType.Clipboard, p));
        }
        return frames;
    }

    /// <summary>A Clipboard frame from the other machine; once the text is whole it goes on the clipboard.</summary>
    public void Incoming(Frame f, string from)
    {
        if (f.Payload.Length < 3 || !Enabled() || Access is not { } c) return;
        byte id = f.Payload[0], index = f.Payload[1], total = f.Payload[2];
        if (total == 0 || index >= total) return;
        string text;
        lock (_in)
        {
            if (!_in.TryGetValue(id, out var chunks) || chunks.Length != total) _in[id] = chunks = new byte[]?[total];
            chunks[index] = f.Payload[3..];
            if (chunks.Any(x => x == null)) return;
            _in.Remove(id);
            text = Encoding.UTF8.GetString(chunks.SelectMany(x => x!).ToArray());
            _lastSynced = text;   // not straight back on the return crossing
        }
        // Off the Bluetooth thread: setting the clipboard waits for the UI thread.
        _ = Task.Run(() =>
        {
            try { c.SetText(text); Log.Info($"clipboard received from {from} ({text.Length} chars)"); }
            catch (Exception ex) { Log.Warn("clipboard write: " + ex.Message); }
        });
    }
}
