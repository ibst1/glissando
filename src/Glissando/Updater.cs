using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Glissando;

/// <summary>Self-update. Two sources: a newer Glissando.exe that Unisono synced over the running one (it renames
/// the running exe aside and puts the new file in place), and the newest GitHub release. Either way the new exe
/// ends up at our own path; then Glissando restarts into it once nobody is using it (not controlling, not
/// controlled, nothing mirrored). Both PCs on different builds broke dragging windows across several times
/// (2026-12-04), which is what this is for.
/// Both PCs update together, and only when asked (Sebastian, 2026-12-08: "Omstart och uppdatering ska göras manuellt
/// med ett klick från en (valfri) dator. Då ska det ske på båda datorerna samtidigt."): each tells the other which
/// build it has ready (UpdateReady), one that hears of a newer build fetches it at once, the tray shows when every
/// linked PC has it, and its menu restarts them all together (RestartTogether).</summary>
internal sealed class Updater : IDisposable
{
    private const string LatestRelease = "https://api.github.com/repos/ibst1/glissando/releases/latest";
    private static readonly TimeSpan GitHubEvery = TimeSpan.FromMinutes(15);

    private readonly Func<bool> _enabled;
    private readonly Action<string?> _announce;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5_000 };
    private readonly string _exe = Environment.ProcessPath ?? Application.ExecutablePath;
    // Spread out: both PCs share the exe through Unisono, and both writing it at once would clash.
    // A minute or two after start, then every GitHubEvery: up to half an hour of waiting after a restart left
    // a new release unnoticed (2026-12-08 13:38).
    private DateTime _nextGitHub = DateTime.UtcNow.AddSeconds(60 + Random.Shared.Next(60));
    private bool _downloading;
    private string? _pending;

    /// <summary>A newer build is now ready here (on the UI thread).</summary>
    public event Action? Changed;

    public Updater(Func<bool> enabled, Action<string?> announce)
    {
        _enabled = enabled; _announce = announce;
        CleanUp();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    /// <summary>The build number: 158 of "0.3.158+478601a" (build.ps1 numbers builds by commit count).</summary>
    internal static int Build(string? version)
    {
        var m = Regex.Match(version ?? "", @"^v?\d+\.\d+\.(\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }

    /// <summary>The build this PC has ready to restart into, if any.</summary>
    public string? Pending => _pending;

    /// <summary>The other PC has (or runs) a newer build: look on GitHub now instead of at the next round.</summary>
    /// <summary>Look on GitHub now (tray: Check for updates).</summary>
    public void CheckNow() { Log.Info("update: checking GitHub now (asked from the tray)"); _nextGitHub = DateTime.UtcNow; }

    public void CheckSoon(string version)
    {
        if (Build(version) <= Math.Max(Build(Program.Version), Build(_pending))) return;
        if (_nextGitHub > DateTime.UtcNow.AddSeconds(5)) Log.Info($"update: the other PC has {version}; fetching it too");
        _nextGitHub = DateTime.UtcNow;
    }

    private void Tick()
    {
        if (!_enabled()) return;
        if (NewerOnDisk() is string v && v != _pending)
        {
            _pending = v;
            Log.Info($"update: {v} is ready here (running {Program.Version}); restart from the tray to switch");
            _announce(v);
            Changed?.Invoke();
        }
        CheckGitHub();
    }

    private void CheckGitHub()
    {
        if (DateTime.UtcNow >= _nextGitHub && !_downloading)
        {
            _nextGitHub = DateTime.UtcNow + GitHubEvery;
            _downloading = true;
            Task.Run(CheckGitHubAsync).ContinueWith(_ => _downloading = false);
        }
    }

    /// <summary>The version of the exe now at our path, when it is a newer build than this one and has been
    /// left alone for a while (Unisono may still be writing it).</summary>
    private string? NewerOnDisk()
    {
        try
        {
            var fi = new FileInfo(_exe);
            if (!fi.Exists || DateTime.UtcNow - fi.LastWriteTimeUtc < TimeSpan.FromSeconds(20)) return null;
            string? v = FileVersionInfo.GetVersionInfo(_exe).ProductVersion;
            return Build(v) > Build(Program.Version) ? v : null;
        }
        catch (Exception ex) { Log.Warn("update: reading the exe's version: " + ex.Message); return null; }
    }

    private async Task CheckGitHubAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Glissando-updater");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(LatestRelease));
            string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            if (Build(tag) <= Math.Max(Build(Program.Version), Build(_pending))) return;
            // Another source may already have put it (or a newer one) here.
            if (Build(FileVersionInfo.GetVersionInfo(_exe).ProductVersion) >= Build(tag)) return;
            string? url = null;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
                if (string.Equals(a.GetProperty("name").GetString(), "Glissando.exe", StringComparison.OrdinalIgnoreCase))
                    url = a.GetProperty("browser_download_url").GetString();
            if (url == null) { Log.Warn($"update: release {tag} has no Glissando.exe"); return; }

            Log.Info($"update: downloading release {tag} (running {Program.Version})");
            string part = _exe + ".download";
            await using (var src = await http.GetStreamAsync(url))
            await using (var dst = File.Create(part))
                await src.CopyToAsync(dst);
            if (new FileInfo(part).Length < 1_000_000) { File.Delete(part); Log.Warn("update: download too small; dropped"); return; }
            // A running exe can be renamed but not overwritten: move it aside, the new one into its place.
            // With an update already waiting, the file at our path is that one, not the running exe: replace it.
            if (_pending != null) File.Delete(_exe);
            else File.Move(_exe, _exe + ".old", overwrite: true);
            File.Move(part, _exe);
            File.SetLastWriteTimeUtc(_exe, DateTime.UtcNow.AddMinutes(-1));   // no need to wait for it to settle
            Log.Info($"update: {tag} is in place");
        }
        catch (Exception ex) { Log.Warn("update: GitHub check failed: " + ex.Message); }
    }

    /// <summary>The exe a previous update moved aside, and a download that never finished.</summary>
    private void CleanUp()
    {
        foreach (var f in new[] { _exe + ".old", _exe + ".download" })
            try { if (File.Exists(f)) File.Delete(f); } catch { /* still in use: next time */ }
    }

    public void Dispose() { _timer.Stop(); _timer.Dispose(); }
}
