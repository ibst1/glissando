using System.Globalization;

namespace Glissando.Printing;

/// <summary>
/// Files between the PCs, on the print jobs' rails (PrintSender / PrintReceiver: chunks over the cable or the
/// network when up, else Bluetooth, resent until whole, checked by SHA-256). Two ways in:
/// <list type="bullet">
/// <item>Ctrl+C / Ctrl+X on files in Explorer: when the cursor crosses, they travel to the other PC (up to
/// <see cref="ClipboardLimit"/>) into a staging folder, and once all are there its clipboard holds them, so
/// Ctrl+V pastes them. After a cut, the originals go to the Recycle Bin once the paste on the other PC has moved
/// them out of the staging folder (FileCutDone).</item>
/// <item>"Send files to ..." in the tray menu and Explorer's Send to: into Downloads\Glissando there.</item>
/// </list>
/// Flags on the wire (PrintBeginInfo.Flags): "F" = to Downloads; "C{batch:x8},{index},{count},{move}" = clipboard.
/// </summary>
internal sealed class FileTransfer
{
    public const long ClipboardLimit = 100L * 1024 * 1024;

    public static string DownloadsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Glissando");
    public static string StagingRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glissando", "Clipboard files");
    public static string OutboxFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glissando", "Outbox");

    private readonly object _gate = new();
    private readonly Dictionary<uint, (int Count, HashSet<int> Got, bool Move)> _incoming = [];
    private readonly Dictionary<uint, string[]> _cuts = [];   // batch -> originals to recycle once pasted there
    private string? _lastSentSignature;
    private DateTime _lastNotice;
    private uint _watchBatch;
    private System.Threading.Timer? _watch;

    /// <summary>Every file of a clipboard batch is here: the top-level items to put on the clipboard, and
    /// whether they were cut. Raised on a worker thread.</summary>
    public event Action<uint, string[], bool>? ClipboardFilesReady;
    /// <summary>A cut batch was pasted on the other PC (its staging is empty): tell the PC it came from.</summary>
    public event Action<uint>? CutPasted;
    /// <summary>Something for the user: (text, error).</summary>
    public event Action<string, bool>? Notice;

    public FileTransfer()
    {
        // Staging older than a day: pasted long ago, or never.
        try
        {
            if (Directory.Exists(StagingRoot))
                foreach (var d in Directory.EnumerateDirectories(StagingRoot))
                    if (Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-1)) Directory.Delete(d, recursive: true);
        }
        catch (Exception ex) { Log.Warn("clipboard files cleanup: " + ex.Message); }
    }

    // ---- sending ----------------------------------------------------------------------------------------

    /// <summary>The jobs for files copied (or cut) in Explorer; empty when there is nothing new to send. Folders
    /// go along with what is in them.</summary>
    public List<PrintJob> ClipboardJobs(string[] items, bool move)
    {
        var jobs = new List<PrintJob>();
        // Our own staging on the clipboard (we pasted from the other PC): do not send it straight back.
        if (items.Any(i => i.StartsWith(StagingRoot, StringComparison.OrdinalIgnoreCase))) return jobs;
        var files = new List<(string Path, string Rel)>();
        long total = 0;
        foreach (var item in items)
        {
            string parent = Path.GetDirectoryName(item.TrimEnd('\\')) ?? "";
            IEnumerable<string> all = Directory.Exists(item) ? Directory.EnumerateFiles(item, "*", SearchOption.AllDirectories)
                : File.Exists(item) ? [item] : [];
            foreach (var f in all)
            {
                var fi = new FileInfo(f);
                if (fi.Length == 0) continue;   // an empty file cannot travel as a job (and is rarely the point)
                total += fi.Length;
                files.Add((f, Path.GetRelativePath(parent, f)));
            }
        }
        string signature = string.Join("|", files.Select(f => $"{f.Path}:{new FileInfo(f.Path).LastWriteTimeUtc.Ticks}")) + (move ? "|cut" : "");
        if (signature == _lastSentSignature) return jobs;
        _lastSentSignature = signature;
        if (files.Count == 0) return jobs;
        if (total > ClipboardLimit)
        {
            Notice?.Invoke($"The copied files are {total / 1048576} MB, more than the {ClipboardLimit / 1048576} MB Ctrl+C sends: use \"Send files to the other PC\" in the tray menu.", false);
            return jobs;
        }
        uint batch = (uint)Random.Shared.Next(1, int.MaxValue);
        for (int i = 0; i < files.Count; i++)
            jobs.Add(new PrintJob(files[i].Path, "", FromFolder: false, TwoSided: false,
                Flags: string.Create(CultureInfo.InvariantCulture, $"C{batch:x8},{i},{files.Count},{(move ? 1 : 0)}"), Name: files[i].Rel));
        if (move) lock (_gate) _cuts[batch] = items;
        Log.Info($"clipboard files: {files.Count} file(s), {total / 1024} kB, {(move ? "cut" : "copied")}, batch {batch:x8}");
        return jobs;
    }

    /// <summary>Files for Downloads\Glissando on the other PC, with folders' contents under their names.</summary>
    public static List<PrintJob> DownloadJobs(IEnumerable<string> items, bool fromOutbox = false, string? root = null)
    {
        var jobs = new List<PrintJob>();
        foreach (var item in items)
        {
            string parent = root ?? Path.GetDirectoryName(item.TrimEnd('\\')) ?? "";
            IEnumerable<string> all = Directory.Exists(item) ? Directory.EnumerateFiles(item, "*", SearchOption.AllDirectories)
                : File.Exists(item) ? [item] : [];
            foreach (var f in all.Where(f => new FileInfo(f).Length > 0))
                jobs.Add(new PrintJob(f, "", FromFolder: fromOutbox, TwoSided: false, Flags: "F", Name: Path.GetRelativePath(parent, f)));
        }
        return jobs;
    }

    /// <summary>The other PC has pasted a batch we cut: the originals go to the Recycle Bin (not deleted, so a
    /// mistake can be undone).</summary>
    public void OnCutPasted(uint batch)
    {
        string[]? items;
        lock (_gate) { if (!_cuts.Remove(batch, out items)) return; }
        foreach (var item in items)
        {
            try
            {
                if (Directory.Exists(item))
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(item, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else if (File.Exists(item))
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(item, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex) { Log.Warn($"cut: could not recycle {item}: {ex.Message}"); }
        }
        Log.Info($"cut batch {batch:x8} pasted on the other PC: {items.Length} item(s) moved to the Recycle Bin here");
    }

    /// <summary>"Send to > Other PC (Glissando)" in Explorer, running Glissando.exe --send. Made once.</summary>
    public static string? EnsureSendTo()
    {
        try
        {
            string link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "Other PC (Glissando).lnk");
            string exe = Environment.ProcessPath ?? "";
            if (exe == "" || File.Exists(link) && Startup.ShortcutTarget(link) is string t && t.Equals(exe, StringComparison.OrdinalIgnoreCase)) return null;
            Startup.CreateShortcut(link, exe, "--send", "Send the files to the other PC (Downloads\\Glissando there)");
            return link;
        }
        catch (Exception ex) { Log.Warn("Send to shortcut: " + ex.Message); return null; }
    }

    /// <summary>For Glissando.exe --send: the running instance picks the list up and sends the files.</summary>
    public static void QueueForSending(string[] items)
    {
        Directory.CreateDirectory(OutboxFolder);
        string list = Path.Combine(OutboxFolder, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
        File.WriteAllLines(list + ".part", items.Select(Path.GetFullPath));
        File.Move(list + ".part", list);
    }

    // ---- receiving --------------------------------------------------------------------------------------

    /// <summary>PrintReceiver.FileArrived: write the file where its flags say; returns where it went.</summary>
    public string Arrived(PrintBeginInfo info, byte[] data)
    {
        string rel = SafeRelative(info.Name);
        if (info.Flags.StartsWith('F'))
        {
            string target = Free(Path.Combine(DownloadsFolder, rel));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, data);
            Log.Info($"file received: {target}");
            // One balloon for a batch, not one per file.
            if (DateTime.UtcNow - _lastNotice > TimeSpan.FromSeconds(10))
                Notice?.Invoke($"Receiving files from the other PC into Downloads\\Glissando ({Path.GetFileName(target)}...).", false);
            _lastNotice = DateTime.UtcNow;
            return "saved in Downloads\\Glissando";
        }
        var parts = info.Flags[1..].Split(',');
        if (parts.Length != 4 || !uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint batch)
            || !int.TryParse(parts[1], out int index) || !int.TryParse(parts[2], out int count) || count <= 0 || index < 0 || index >= count)
            throw new InvalidDataException("bad clipboard file flags");
        bool move = parts[3] == "1";
        string dir = Path.Combine(StagingRoot, batch.ToString("x8"));
        string path = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        bool complete;
        lock (_gate)
        {
            if (!_incoming.TryGetValue(batch, out var b)) _incoming[batch] = b = (count, [], move);
            b.Got.Add(index);
            complete = b.Got.Count == b.Count;
            if (complete) _incoming.Remove(batch);
        }
        if (complete)
        {
            var top = Directory.EnumerateFileSystemEntries(dir).ToArray();
            Log.Info($"clipboard files: batch {batch:x8} complete, {count} file(s); on the clipboard{(move ? " (cut)" : "")}");
            ClipboardFilesReady?.Invoke(batch, top, move);
            if (move) WatchPaste(batch, dir);
        }
        return "on the clipboard";
    }

    /// <summary>After a cut lands here: once Ctrl+V has moved everything out of the staging folder, the PC it came
    /// from may recycle the originals. Watched for an hour.</summary>
    private void WatchPaste(uint batch, string dir)
    {
        lock (_gate)
        {
            _watch?.Dispose();
            _watchBatch = batch;
            var until = DateTime.UtcNow.AddHours(1);
            _watch = new System.Threading.Timer(_ =>
            {
                bool empty;
                try { empty = !Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any(); }
                catch (DirectoryNotFoundException) { empty = true; }
                catch { return; }
                lock (_gate)
                {
                    if (_watchBatch != batch) return;
                    if (!empty && DateTime.UtcNow < until) return;
                    _watch?.Dispose(); _watch = null;
                }
                if (empty) { CutPasted?.Invoke(batch); try { Directory.Delete(dir, true); } catch { } }
            }, null, 2000, 2000);
        }
    }

    /// <summary>A relative path from the other PC, made safe: no root, no "..", no characters Windows refuses.</summary>
    internal static string SafeRelative(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var parts = name.Split('\\', '/').Where(p => p != "" && p != "." && p != "..")
            .Select(p => string.Concat(p.Select(c => bad.Contains(c) ? '_' : c)).TrimEnd('.', ' '))
            .Where(p => p != "").ToArray();
        return parts.Length == 0 ? "file" : Path.Combine(parts);
    }

    /// <summary>The path, or "name (2).ext" and so on when it is taken.</summary>
    private static string Free(string path)
    {
        string target = path;
        for (int i = 2; File.Exists(target) || Directory.Exists(target); i++)
            target = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
        return target;
    }
}
