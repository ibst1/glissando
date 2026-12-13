using System.Diagnostics;
using System.Drawing.Drawing2D;
using Glissando.Client;
using Glissando.Host;
using Glissando.Transport;

namespace Glissando;

/// <summary>Hidden top-level window: receives WM_INPUT and gives us an STA thread to invoke on.</summary>
internal sealed class HiddenWindow : Form
{
    public event Action<IntPtr>? RawInput;
    public event Action? DisplayChanged;

    public HiddenWindow()
    {
        Text = "Glissando";
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);
        Opacity = 0;
        _ = Handle; // create the window without showing it
        DalSegnoLink.AllowMessages(Handle, (uint)WM_GLISSANDO_CMD);
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

    /// <summary>GLISSANDO_CMD: other programs on this PC (DalSegno's /mirror rules) post or send it to this window,
    /// found by its title "Glissando" in Glissando.exe. wParam is the command, lParam its window; the result
    /// is the answer (see TrayContext.OnCommand).</summary>
    public static readonly int WM_GLISSANDO_CMD = (int)RegisterWindowMessage("GLISSANDO_CMD");
    public Func<int, IntPtr, int>? Command;

    /// <summary>DalSegno handed over its rules for the other PC (WM_COPYDATA, see DalSegnoLink); true = taken.</summary>
    public Func<string, bool>? DalSegnoRules;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x004A /* WM_COPYDATA */ && DalSegnoLink.RulesFromCopyData(m.LParam) is { } rules)
        {
            bool ok = false;
            try { ok = DalSegnoRules?.Invoke(rules) ?? false; } catch (Exception ex) { Log.Warn("DalSegno rules: " + ex.Message); }
            m.Result = ok ? 1 : 0;
            return;
        }
        if (WM_GLISSANDO_CMD != 0 && m.Msg == WM_GLISSANDO_CMD && Command is { } cmd)
        {
            int r = 0;
            try { r = cmd((int)m.WParam, m.LParam); } catch (Exception ex) { Log.Warn("GLISSANDO_CMD: " + ex.Message); }
            m.Result = r;
            return;
        }
        if (m.Msg == Native.WM_INPUT) RawInput?.Invoke(m.LParam);
        else if (m.Msg == Native.WM_DISPLAYCHANGE) DisplayChanged?.Invoke();
        base.WndProc(ref m);
    }
}

internal sealed class TrayContext : ApplicationContext, IClipboardAccess
{
    private readonly Settings _settings;
    private readonly HiddenWindow _window = new();
    private Updater? _updater;
    private readonly ScrollCatcher _scrollCatcher = new();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _status;
    private readonly Session _session;
    private readonly InputCapture _capture;
    private readonly InputInjector _injector;
    private readonly Icon _iconIdle, _iconReady, _iconControlling, _iconControlled, _iconLocked, _iconError;
    private readonly ToolStripMenuItem _lockItem;
    private readonly ToolStripMenuItem _restartItem;
    private Font? _boldFont, _plainFont;
    private readonly ToolStripSeparator _networkSeparator;
    private readonly List<ToolStripItem> _networkItems = [];
    private readonly ToolStripMenuItem _mirrorItem;
    private readonly ToolStripMenuItem _mirrorListItem;
    private readonly ToolStripMenuItem _printItem;
    private Phone.SatelliteHub? _phone;
    private readonly List<ToolStripItem> _phoneScreenItems = [];
    private readonly Printing.PrintFolder _printFolder;
    private readonly System.Threading.Timer _outboxWatch;
    private int _filesSent;

    /// <summary>Lists of files from Explorer's Send to (Glissando.exe --send): send each, once the other PC is linked.</summary>
    private void ScanOutbox()
    {
        if (!_session.Authenticated) return;
        try
        {
            if (!Directory.Exists(Printing.FileTransfer.OutboxFolder)) return;
            foreach (var list in Directory.EnumerateFiles(Printing.FileTransfer.OutboxFolder, "*.txt"))
            {
                var items = File.ReadAllLines(list).Where(l => l.Trim() != "").ToArray();
                File.Delete(list);
                int n = _session.SendFiles(items);
                Log.Info($"send to the other PC: {n} file(s) from {items.Length} item(s)");
            }
        }
        catch (Exception ex) { Log.Warn("outbox: " + ex.Message); }
    }

    private void SendFilesDialog()
    {
        using var dlg = new OpenFileDialog { Multiselect = true, Title = $"Send files to {PeerLabel}" };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        int n = _session.SendFiles(dlg.FileNames);
        _tray.ShowBalloonTip(3000, "Glissando", $"Sending {n} file{(n == 1 ? "" : "s")} to {PeerLabel}...", ToolTipIcon.Info);
    }
    private readonly ToolStripMenuItem _bluetoothItem;
    private string _bluetoothShown = "";
    private readonly ContextMenuStrip _menu;
    private readonly List<ToolStripItem> _mirrorStopItems = [];
    // Viewer side: one receiver (and window) per mirror id. An id just ended is ignored for a few seconds, so a
    // late chunk of a stopped mirror cannot open a fresh empty window. Touched on the receive threads.
    private readonly Dictionary<byte, Mirror.MirrorReceiver> _mirrorRx = [];
    private readonly Dictionary<byte, long> _mirrorEnded = [];
    private readonly System.Windows.Forms.Timer _fgTimer = new() { Interval = 400 };
    private readonly System.Threading.Timer _uiProbe;
    // The icon watchdog (see TrayIconProbe): checks at 2, 5, 10, 20, 40, 60 and 120 s after start.
    private readonly System.Windows.Forms.Timer _trayCheck = new();
    private static readonly int[] TrayCheckDelaysMs = [2000, 3000, 5000, 10000, 20000, 20000, 60000];
    private int _trayCheckStep;
    private bool? _trayVerified;
    private IntPtr _lastRealWindow;
    private SettingsForm? _openForm;
    private readonly Microsoft.Win32.PowerModeChangedEventHandler _powerHandler;
    private readonly Microsoft.Win32.SessionSwitchEventHandler _sessionHandler;

    public TrayContext(Settings settings)
    {
        _settings = settings;
        Layout.WormholesEnabled = settings.Wormholes;
        // Clipboard text to and from a Mac over a satellite link (Phone/SatelliteClipboard.cs).
        Phone.SatelliteClipboard.Access = this;
        Phone.SatelliteClipboard.Enabled = () => _settings.SyncClipboard;
        _iconIdle = TrayIcons.Make(Color.FromArgb(150, 150, 150));
        _iconReady = TrayIcons.Make(Color.FromArgb(76, 175, 80));
        _iconControlling = TrayIcons.Make(Color.FromArgb(66, 133, 244));
        _iconControlled = TrayIcons.Make(Color.FromArgb(255, 152, 0));
        _iconLocked = TrayIcons.Make(Color.FromArgb(171, 71, 188));
        _iconError = TrayIcons.Make(Color.FromArgb(229, 57, 53));

        _status = new ToolStripMenuItem("Starting") { Enabled = false };
        _lockItem = new ToolStripMenuItem("Lock cursor to this PC") { ShortcutKeyDisplayString = "Win+Alt+K", CheckOnClick = true };
        _lockItem.Click += (_, _) => _session?.SetLocked(_lockItem.Checked);
        _mirrorItem = new ToolStripMenuItem("Mirror the active window to the other PC") { ShortcutKeyDisplayString = "Win+Alt+M" };
        _mirrorItem.Click += (_, _) => StartMirror();
        // Every open window, ticked if mirrored: tick several in one go. The list stays open while ticking.
        _mirrorListItem = new ToolStripMenuItem("Mirror windows");
        _mirrorListItem.DropDownItems.Add(new ToolStripMenuItem("(none)") { Enabled = false });   // so the arrow shows
        _mirrorListItem.DropDownOpening += (_, _) => RebuildMirrorList();
        _mirrorListItem.DropDown.Closing += (_, e) => { if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true; };
        _printItem = new ToolStripMenuItem("Print on the other PC");
        _bluetoothItem = new ToolStripMenuItem { Visible = false, ForeColor = Color.FromArgb(198, 40, 40), Font = new Font(SystemFonts.MenuFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
        _bluetoothItem.Click += (_, _) => ShowBluetoothBalloon(_session.BluetoothProblem);
        var menu = _menu = new ContextMenuStrip();
        menu.Opening += (_, _) => { RebuildMirrorStopItems(); RebuildPrintMenu(); RebuildNetworkItems(); RebuildPhoneScreenItems(); };
        menu.Items.Add(new ToolStripMenuItem($"Glissando {Program.VersionLong}") { Enabled = false });
        menu.Items.Add(_status);
        menu.Items.Add(_bluetoothItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_lockItem);
        menu.Items.Add(_mirrorItem);
        menu.Items.Add(_mirrorListItem);
        menu.Items.Add(_printItem);
        menu.Items.Add("Send files to the other PC...", null, (_, _) => SendFilesDialog());
        _networkSeparator = new ToolStripSeparator { Visible = false };
        menu.Items.Add(_networkSeparator);
        menu.Items.Add("Settings...", null, (_, _) => OpenSettings());
        menu.Items.Add("Reconnect", null, (_, _) => _session?.Reconnect());
        menu.Items.Add("Open log", null, (_, _) => OpenPath(Log.FilePath));
        menu.Items.Add("Copy diagnostics", null, (_, _) => CopyDiagnostics());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Check for updates now", null, (_, _) => _updater?.CheckNow());
        _restartItem = new ToolStripMenuItem("Restart", null, (_, _) => RestartAll());
        menu.Items.Add(_restartItem);
        menu.Items.Add("Exit", null, (_, _) => Exit());
        // Track the last real application window that was in front, so "Mirror the active window" targets what
        // the user was actually using -- reading the foreground when the tray menu opens grabs the wrong (tiny
        // shell) window, since clicking the tray already moved focus.
        _fgTimer.Tick += (_, _) => TrackForeground();
        _fgTimer.Start();
        // How promptly does this UI thread answer? It runs our low-level mouse and keyboard hooks, so a stall here
        // stalls every key and move on this PC, injected ones included. Probed four times a second.
        _uiProbe = new System.Threading.Timer(_ =>
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _window.BeginInvoke(() =>
                {
                    int ms = (int)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000 / System.Diagnostics.Stopwatch.Frequency);
                    int cur;
                    while (ms > (cur = Volatile.Read(ref Session.UiLagMaxMs)) && Interlocked.CompareExchange(ref Session.UiLagMaxMs, ms, cur) != cur) { }
                    if (ms > 500) Log.Warn($"UI thread answered after {ms} ms (it runs the input hooks)");
                });
            }
            catch { }
        }, null, 1000, 250);

        _tray = new NotifyIcon { Icon = _iconIdle, Visible = true, Text = "Glissando", ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => OpenSettings();
        // Explorer may have refused the icon (NIM_ADD times out on a busy shell at logon) and WinForms does not
        // notice; verify and re-add until Explorer holds it. And listen for another Glissando process asking us
        // to exit or to show the settings, which is how the instance is reached when the icon is missing.
        _trayCheck.Tick += (_, _) => CheckTrayIcon();
        StartTrayCheck();
        InstanceSignals.Listen(onExit: () => _window.BeginInvoke(() => Exit()), onSetup: () => _window.BeginInvoke(OpenSettings));
        // A passphrase from before the strong generator still works, but a recording of the radio traffic is
        // enough to guess it (see Passphrases). The settings dialog says so; a balloon at every start was a nag.
        if (!Passphrases.IsStrong(settings.Passphrase))
            Log.Warn("the passphrase is weak; generate a new one in the settings");

        var layout = Layout.FromSettings(settings);
        _capture = new InputCapture(layout, _window.Handle);
        _window.RawInput += _capture.OnRawInput;
        _capture.Install();
        // Touchpad scroll reaches no hook; a window under the frozen cursor catches it (see ScrollCatcher).
        _scrollCatcher.Wheel += _capture.ForwardWheel;
        // These may now be raised on the input-hook thread (a hotkey): the scroll catcher is a form of the UI thread.
        _capture.EnteredRemote += () => { Native.GetCursorPos(out var p); _window.BeginInvoke(() => _scrollCatcher.ShowAt(new Point(p.X, p.Y))); };
        _capture.LeftRemote += () => _window.BeginInvoke(_scrollCatcher.HideAway);

        _injector = new InputInjector(layout);
        // The open dialog redraws this PC's screens too: they may just have been rearranged from its Screens tab.
        _window.DisplayChanged += () => { _session?.ScreenChanged(); _openForm?.Reload(_settings, _session?.PeerName ?? ""); };

        IChannel channel = settings.Ble switch
        {
            BleMode.Advertise => new BlePeripheralChannel(),
            BleMode.Connect => new BleCentralChannel(),
            _ => new BleAutoChannel(() => settings.BleLastRole, r => { settings.BleLastRole = r; settings.Save(); }),
        };

        _session = new Session(settings, channel, _capture, _injector, this);
        _session.StateChanged += () => _window.BeginInvoke(() => { UpdateTray(); _openForm?.SetPeerLinked(_session.Authenticated); });
        _session.SettingsChanged += () => _window.BeginInvoke(() => _openForm?.Reload(_settings, _session.PeerName));
        _session.IdentifyRequested += () => _window.BeginInvoke(() => IdentifyOverlay.ShowAll(otherPc: true));
        _session.MirrorHotkey += () => _window.BeginInvoke(ToggleActiveMirror);
        _window.Command = OnCommand;
        // DalSegno's rules travel between the PCs (DalSegnoLink): asked for when the link comes up, sent on as
        // DalSegno hands them over, and the other PC's handed to DalSegno here -- again whenever this DalSegno
        // speaks up (a restart), so one that was not running when they came still gets them.
        _window.DalSegnoRules = text =>
        {
            bool sent = _session.SendDalSegnoRules(text);
            if (Volatile.Read(ref _peerDalSegnoRules) is { } peer) _ = Task.Run(() => DeliverPeerRules(peer));
            return sent;
        };
        _session.PeerDalSegnoRules += text => { Volatile.Write(ref _peerDalSegnoRules, text); _ = Task.Run(() => DeliverPeerRules(text)); };
        _session.AuthenticatedNow += DalSegnoLink.RequestRules;
        // A viewer dragged over the edge to the PC it mirrors: the mirror ends, the original shows there again.
        _session.OwnWindowDraggedOut += (h, endsHere) => _window.BeginInvoke(() =>
        {
            Mirror.MirrorReceiver? rx;
            lock (_mirrorRx) rx = _mirrorRx.Values.FirstOrDefault(r => r.WindowHandle == h);
            if (rx == null) return;
            Log.Info($"mirror of \"{rx.Title}\" dragged back to the PC it comes from: it goes on there under the pointer");
            rx.CloseCarriedHome();
            _session.CarryHome(rx.Id, endsHere);
        });
        // A drag carried over from the other PC ends where this PC's own mouse lets go.
        _capture.LocalLeftButtonUp += () => _window.BeginInvoke(() =>
        {
            Mirror.MirrorReceiver[] all;
            lock (_mirrorRx) all = [.. _mirrorRx.Values];
            foreach (var rx in all) rx.SetCarry(false);
        });
        // Incoming window-mirroring frames arrive on the receive threads; the receiver reassembles and decodes
        // there and asks for the UI thread only to paint.
        _session.MirrorReceived += OnMirrorFrame;

        // Printing on the other PC: files dropped in the print folder go to the printer last chosen in the menu,
        // once the other PC is linked and has said which printers it has.
        _printFolder = new Printing.PrintFolder(() => _session.Authenticated && _session.PeerPrinters is { All.Length: > 0 });
        _printFolder.FileReady += (path, twoSided) => _session.Print(new Printing.PrintJob(path, FolderPrinter(), FromFolder: true, twoSided ?? _settings.PrintTwoSided));
        _session.PeerPrintersChanged += _printFolder.Scan;
        // "Send to > Other PC (Glissando)" writes a list of paths into the outbox; send them once linked.
        _outboxWatch = new System.Threading.Timer(_ => ScanOutbox(), null, 3000, 3000);
        if (Printing.FileTransfer.EnsureSendTo() is string sendLink) Log.Info($"made the Send to entry {sendLink}");
        // The Explorer menu names the other PC once it is known.
        _session.PeerPrintersChanged += () => Printing.PrintFolder.EnsureExplorerMenu(PeerLabel);
        Printing.PrintFolder.EnsureExplorerMenu(PeerLabel);
        _session.PrintFinished += (job, ok, message) =>
        {
            if (job.IsFile)
            {
                // Files sent (not printed): one balloon when the batch is through; a failure at once.
                string fname = job.Name ?? Path.GetFileName(job.Path);
                if (ok) { if (job.Flags.StartsWith('F')) Interlocked.Increment(ref _filesSent); }
                else _window.BeginInvoke(() => _tray.ShowBalloonTip(15000, "Glissando", $"Could not send {fname} to {PeerLabel}: {message}.", ToolTipIcon.Warning));
                if (_session.PrintsPending == 0 && Interlocked.Exchange(ref _filesSent, 0) is int n && n > 0)
                    _window.BeginInvoke(() => _tray.ShowBalloonTip(5000, "Glissando", $"Sent {n} file{(n == 1 ? "" : "s")} to {PeerLabel}: in Downloads\\Glissando there.", ToolTipIcon.Info));
                return;
            }
            if (job.FromFolder) _printFolder.Done(job.Path, ok);
            string name = Path.GetFileName(job.Path);
            _window.BeginInvoke(() => _tray.ShowBalloonTip(ok ? 5000 : 15000, "Glissando",
                ok ? $"Printed {name} on {PeerLabel}: {message}."
                   : $"Could not print {name} on {PeerLabel}: {message}." + (job.FromFolder ? " The file is in Glissando print\\Failed." : ""),
                ok ? ToolTipIcon.Info : ToolTipIcon.Warning));
        };
        _session.VersionMismatch += (peer, version) => _window.BeginInvoke(() => _tray.ShowBalloonTip(15000, "Glissando",
            $"{peer} runs Glissando {version}, this PC {Program.Version}. Different builds can break mirroring and dragging windows across: update the older one.",
            ToolTipIcon.Warning));
        _updater = new Updater(enabled: () => _settings.AutoUpdate, announce: v => _session.AnnounceUpdate(v));
        _updater.Changed += UpdateTray;
        _session.RestartRequested += () => _window.BeginInvoke(() =>
        {
            Log.Info("the other PC restarts both PCs: restarting");
            Exit(restart: true);
        });
        _session.PeerUpdateReady += v => _window.BeginInvoke(() => { _updater?.CheckSoon(v); UpdateTray(); });
        _session.VersionMismatch += (_, v) => _window.BeginInvoke(() => _updater?.CheckSoon(v));
        _session.PrintNotice += (text, error) => _window.BeginInvoke(() =>
            _tray.ShowBalloonTip(error ? 15000 : 5000, "Glissando", text, error ? ToolTipIcon.Warning : ToolTipIcon.Info));
        if (Printing.PrintFolder.EnsureSendTo() is string link) Log.Info($"made the Send to entry {link}");

        // Let go of the radio before sleep and start over after it: a live GATT server carried through
        // suspend is what left the Bluetooth stack with a dead LE server (2026-09-13). Suspend runs inline
        // (the handler has a couple of seconds); Resume is marshalled like everything else.
        _powerHandler = (_, e) =>
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Suspend) _session.Suspend();
            else if (e.Mode == Microsoft.Win32.PowerModes.Resume) _window.BeginInvoke(() => { _session.Resume(); StartTrayCheck(); });
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += _powerHandler;

        // Lock screen: release whatever we hold and tell the peer.
        _sessionHandler = (_, e) =>
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock) _window.BeginInvoke(() => _session.SetLocalLocked(true));
            else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) _window.BeginInvoke(() => { _session.SetLocalLocked(false); StartTrayCheck(); });
        };
        Microsoft.Win32.SystemEvents.SessionSwitch += _sessionHandler;

        _session.Start();
        StartPhone();
        StartScreenServer();
        UpdateTray();
    }

    private bool _versionWarned;

    // ---- tray icon watchdog ----

    private void StartTrayCheck()
    {
        _trayCheck.Stop();
        _trayCheckStep = 0;
        _trayVerified = null;
        _trayCheck.Interval = TrayCheckDelaysMs[0];
        _trayCheck.Start();
    }

    private void CheckTrayIcon()
    {
        _trayCheck.Stop();
        int n = _trayCheckStep + 1;
        bool? ok = TrayIconProbe.IsRegistered(_tray);
        if (ok == true)
        {
            _trayVerified = true;
            Log.Info(n > 1 ? $"tray icon verified after re-adding it ({n - 1}x)" : "tray icon verified");
            return;
        }
        if (ok == null)
        {
            // Explorer cannot be asked (NotifyIcon's internals changed): one blind re-add at the second check.
            if (n == 2) { Log.Warn("tray icon: cannot verify it; re-adding once blindly"); ReAddTrayIcon(); return; }
        }
        else
        {
            Log.Warn($"tray icon missing, re-adding ({n})");
            ReAddTrayIcon();
        }
        _trayCheckStep++;
        if (_trayCheckStep >= TrayCheckDelaysMs.Length)
        {
            _trayVerified = false;
            Log.Warn("tray icon: Explorer still does not hold it after two minutes of retries (Glissando.exe --exit still works)");
            return;
        }
        _trayCheck.Interval = TrayCheckDelaysMs[_trayCheckStep];
        _trayCheck.Start();
    }

    /// <summary>NIM_DELETE then NIM_ADD: WinForms resets its "added" flag in between, so the add is really retried.</summary>
    private void ReAddTrayIcon()
    {
        try { _tray.Visible = false; _tray.Visible = true; }
        catch (Exception ex) { Log.Warn("tray icon re-add: " + ex.Message); }
    }

    /// <summary>Remember the front application window (not ours, visible, titled, of a real size), so mirroring
    /// can target the window the user was using rather than whatever tiny window has focus at menu time.</summary>
    private void TrackForeground()
    {
        var h = Mirror.WindowCapture.Foreground();
        // A mirrored window comes to the front whenever the viewer clicks into it; that is not the user choosing it.
        if (_session.IsMirroring(h)) return;
        if (h == IntPtr.Zero || h == _window.Handle) return;
        if (Mirror.WindowCapture.ProcessId(h) == (uint)Environment.ProcessId) return;
        if (!Mirror.WindowCapture.Visible(h) || string.IsNullOrEmpty(Mirror.WindowCapture.Title(h))) return;
        if (Mirror.WindowCapture.SizeOf(h) is not Size s || s.Width < 200 || s.Height < 150) return;
        _lastRealWindow = h;
    }

    /// <summary>The "Mirror windows" list: every open application window here, ticked when mirrored; a click
    /// starts or stops that one.</summary>
    private void RebuildMirrorList()
    {
        var dd = _mirrorListItem.DropDownItems;
        foreach (ToolStripItem old in dd.Cast<ToolStripItem>().ToArray()) { dd.Remove(old); old.Dispose(); }
        var windows = Mirror.WindowCapture.AppWindows();
        if (windows.Count == 0) { dd.Add(new ToolStripMenuItem("(no windows)") { Enabled = false }); return; }
        foreach (var (hwnd, title) in windows.OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new ToolStripMenuItem(Short(title, 60)) { Checked = _session.IsMirroring(hwnd) };
            item.Click += (_, _) =>
            {
                if (_session.IsMirroring(hwnd)) _session.StopMirror(hwnd);
                else if (Mirror.WindowCapture.SizeOf(hwnd) != null) _session.StartMirror(hwnd);
                item.Checked = _session.IsMirroring(hwnd);
                UpdateTray();
            };
            dd.Add(item);
        }
    }

    /// <summary>Win+Alt+M on this PC's active window: stop mirroring it if it is mirrored; close it if it is a
    /// mirror shown here from the other PC; otherwise start mirroring it.</summary>
    private void ToggleActiveMirror()
    {
        var fg = Mirror.WindowCapture.Foreground();
        if (_session.IsMirroring(fg)) { _session.StopMirror(fg); UpdateTray(); return; }
        Mirror.MirrorReceiver? shownHere;
        lock (_mirrorRx) shownHere = _mirrorRx.Values.FirstOrDefault(rx => rx.WindowHandle == fg && fg != IntPtr.Zero);
        if (shownHere != null) { shownHere.StopFromViewer(); UpdateTray(); return; }
        TrackForeground();
        if (_lastRealWindow != fg)
        {
            _tray.ShowBalloonTip(3000, "Glissando", "Win+Alt+M: the active window cannot be mirrored (too small, untitled, or Glissando's own).", ToolTipIcon.Info);
            return;
        }
        StartMirror();
    }

    /// <summary>Mirror the window last used, beside any already mirrored.</summary>
    private void StartMirror()
    {
        var h = _lastRealWindow;
        if (h == IntPtr.Zero || Mirror.WindowCapture.SizeOf(h) == null)
        {
            _tray.ShowBalloonTip(3000, "Glissando", "No window to mirror. Click the window you want, then use the tray menu.", ToolTipIcon.Info);
            return;
        }
        string title = Mirror.WindowCapture.Title(h);
        if (!_session.StartMirror(h))
        {
            _tray.ShowBalloonTip(3000, "Glissando", $"\"{title}\" is already mirrored. Click another window first to mirror that one too.", ToolTipIcon.Info);
            return;
        }
        // Name both PCs: a window titled "... - RS - Edge" on LU, mirrored from LU's tray by mistake, read as
        // RS failing to hide its own window (2026-10-06).
        string direction = $"from this PC ({Environment.MachineName}) to {PeerLabel}";
        _tray.ShowBalloonTip(5000, "Glissando", _session.MirrorHidden(h)
            ? $"Mirroring \"{title}\" {direction}. It is invisible here until the mirror stops, or until you click or type on this PC."
            : $"Mirroring \"{title}\" {direction}.", ToolTipIcon.Info);
        UpdateTray();
    }

    /// <summary>The other PC's DalSegno rules as they last came (null: none yet since Glissando started).</summary>
    private string? _peerDalSegnoRules;

    private static void DeliverPeerRules(string text)
    {
        try
        {
            bool ok = DalSegnoLink.DeliverPeerRules(text);
            Log.Info(ok ? "DalSegno rules from the other PC handed to DalSegno" : "DalSegno rules from the other PC kept: DalSegno not running here or did not take them");
        }
        catch (Exception ex) { Log.Warn("handing DalSegno the other PC's rules: " + ex.Message); }
    }

    /// <summary>GLISSANDO_CMD from another program on this PC (on the UI thread). wParam:
    /// 1 = mirror window lParam to the other PC: 1 started or already mirrored, 0 not (no other PC linked, the
    ///     window gone, too small or Glissando's own);
    /// 2 = stop mirroring window lParam: 1;
    /// 3 = status: +1 the other PC is linked, +2 window lParam is mirrored from here, +4 it is a mirror shown here
    ///     from the other PC, +8 that mirror is being dragged over from there right now (leave it be);
    /// 4 = version: the build number (Program.Version's last part), so a caller can tell an old Glissando.</summary>
    private int OnCommand(int cmd, IntPtr hwnd)
    {
        switch (cmd)
        {
            case 1:
            {
                if (!_session.Authenticated || hwnd == IntPtr.Zero) return 0;
                if (_session.IsMirroring(hwnd)) return 1;
                if (Mirror.WindowCapture.ProcessId(hwnd) == (uint)Environment.ProcessId) return 0;
                if (Mirror.WindowCapture.SizeOf(hwnd) == null) return 0;
                bool ok = _session.StartMirror(hwnd);
                Log.Info($"GLISSANDO_CMD: mirror {hwnd:X} \"{Mirror.WindowCapture.Title(hwnd)}\" asked by another program: {(ok ? "started" : "not started")}");
                UpdateTray();
                return ok ? 1 : 0;
            }
            case 2:
                if (_session.IsMirroring(hwnd))
                {
                    Log.Info($"GLISSANDO_CMD: stop mirroring {hwnd:X} asked by another program");
                    _session.StopMirror(hwnd);
                    UpdateTray();
                }
                return 1;
            case 3:
            {
                int r = _session.Authenticated ? 1 : 0;
                if (hwnd != IntPtr.Zero && _session.IsMirroring(hwnd)) r |= 2;
                if (hwnd != IntPtr.Zero)
                {
                    Mirror.MirrorReceiver? rx;
                    lock (_mirrorRx) rx = _mirrorRx.Values.FirstOrDefault(x => x.WindowHandle == hwnd);
                    if (rx != null) r |= rx.Carrying ? 4 | 8 : 4;
                }
                return r;
            }
            case 4:
                return int.TryParse(Program.Version.Split('.', '+').ElementAtOrDefault(2), out int b) ? b : 0;
        }
        return 0;
    }

    private string PeerLabel =>string.IsNullOrEmpty(_session.PeerName) ? "the other PC" : _session.PeerName;

    // ---- printing on the other PC ----

    /// <summary>The other PC's printer for the print folder, right-click and Send to: the one chosen in the menu,
    /// while the other PC still has it, else its default.</summary>
    private string FolderPrinter() =>
        _session.PeerPrinters is { } pp && pp.All.Contains(_settings.PrintPrinter) ? _settings.PrintPrinter : _session.PeerPrinters?.Default ?? "";

    /// <summary>The "Print on ..." submenu, rebuilt each time the menu opens: one item per printer of the other
    /// PC (choose files, print them there), the printer for right-click, Send to and the print folder, one- or
    /// two-sided, the print folder, and whether the other PC may print here.</summary>
    private void RebuildPrintMenu()
    {
        foreach (ToolStripItem old in _printItem.DropDownItems.Cast<ToolStripItem>().ToList()) old.Dispose();
        _printItem.DropDownItems.Clear();
        _printItem.Text = $"Print on {PeerLabel}";
        var items = _printItem.DropDownItems;
        var pp = _session.PeerPrinters;
        string state = pp == null ? (_session.Authenticated ? $"{PeerLabel} needs this Glissando build ({Program.Version}) to print" : $"{PeerLabel} is not linked")
            : pp.Value.All.Length == 0 ? $"{PeerLabel} does not take print jobs (or has no printers)"
            : $"Choose PDFs or pictures and print them on {PeerLabel}:";
        items.Add(new ToolStripMenuItem(state) { Enabled = false });
        if (pp is { } p && p.All.Length > 0)
        {
            foreach (var printer in p.All)
            {
                var item = new ToolStripMenuItem(Short(printer, 60) + (printer == p.Default ? "   (default)" : ""));
                item.Click += (_, _) => PrintFilesOn(printer);
                items.Add(item);
            }
            items.Add(new ToolStripSeparator());
            // Where Explorer's right-click entries, Send to and the print folder print: chosen here and nowhere else.
            string current = FolderPrinter();
            var choose = new ToolStripMenuItem($"Printer for right-click, Send to and the print folder: {Short(current, 40)}");
            foreach (var printer in p.All)
            {
                var item = new ToolStripMenuItem(Short(printer, 60) + (printer == p.Default ? "   (default)" : "")) { Checked = printer == current };
                item.Click += (_, _) =>
                {
                    _settings.PrintPrinter = printer;
                    try { _settings.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
                    Log.Info($"print: right-click and folder printer is now \"{printer}\"");
                };
                choose.DropDownItems.Add(item);
            }
            items.Add(choose);
        }
        else items.Add(new ToolStripSeparator());
        var twoSided = new ToolStripMenuItem("Two-sided (both sides of the paper)") { Checked = _settings.PrintTwoSided, CheckOnClick = true };
        twoSided.Click += (_, _) =>
        {
            _settings.PrintTwoSided = twoSided.Checked;
            try { _settings.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
        };
        items.Add(twoSided);
        items.Add("Open the print folder: PDFs saved there print on the printer chosen above", null, (_, _) => OpenPath(Printing.PrintFolder.FolderPath));
        items.Add($"Open the files printed here from {PeerLabel}", null, (_, _) => { Directory.CreateDirectory(Printing.PrintReceiver.Folder); OpenPath(Printing.PrintReceiver.Folder); });
        var accept = new ToolStripMenuItem($"Let {PeerLabel} print on this PC's printers") { Checked = _settings.AcceptPrintJobs, CheckOnClick = true };
        accept.Click += (_, _) =>
        {
            _settings.AcceptPrintJobs = accept.Checked;
            try { _settings.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
            _session.AnnouncePrinters();
        };
        items.Add(accept);
    }

    private void PrintFilesOn(string printer)
    {
        using var dlg = new OpenFileDialog
        {
            Title = $"Print on {printer} ({PeerLabel})",
            Filter = "PDF files and pictures|" + string.Join(';', Printing.PrintFrames.Extensions.Select(e => "*" + e)),
            Multiselect = true,
        };
        if (dlg.ShowDialog() != DialogResult.OK || dlg.FileNames.Length == 0) return;
        foreach (var f in dlg.FileNames) _session.Print(new Printing.PrintJob(f, printer, FromFolder: false, _settings.PrintTwoSided));
        string what = dlg.FileNames.Length == 1 ? Path.GetFileName(dlg.FileNames[0]) : $"{dlg.FileNames.Length} files";
        _tray.ShowBalloonTip(4000, "Glissando", $"Sending {what} to {printer} on {PeerLabel}...", ToolTipIcon.Info);
    }

    private static string Short(string title, int max = 50) =>
        (title == "" ? "(untitled)" : title.Length > max ? title[..(max - 3)] + "..." : title).Replace("&", "&&");

    /// <summary>The mirror items, rebuilt each time the menu opens, each saying which way it goes: the one that
    /// starts a mirror names the window and both PCs; one "Stop mirroring" per window this PC mirrors to the
    /// other (plus "Stop all" for several); one "Close" per window the other PC mirrors to this one.</summary>
    private void RebuildMirrorStopItems()
    {
        foreach (var item in _mirrorStopItems) { _menu.Items.Remove(item); item.Dispose(); }
        _mirrorStopItems.Clear();
        var h = _lastRealWindow;
        _mirrorItem.Text = h != IntPtr.Zero && Mirror.WindowCapture.SizeOf(h) != null && !_session.IsMirroring(h)
            ? $"Mirror \"{Short(Mirror.WindowCapture.Title(h), 40)}\" from this PC to {PeerLabel}"
            : $"Mirror the active window from this PC to {PeerLabel}";
        var windows = _session.MirroredWindows;
        int at = _menu.Items.IndexOf(_mirrorItem) + 1;
        foreach (var (hwnd, title) in windows)
        {
            var item = new ToolStripMenuItem($"Stop mirroring \"{Short(title)}\" (this PC \u2192 {PeerLabel})");
            item.Click += (_, _) => { _session.StopMirror(hwnd); UpdateTray(); };
            _mirrorStopItems.Add(item);
        }
        if (windows.Length > 1)
        {
            var all = new ToolStripMenuItem("Stop all mirrors");
            all.Click += (_, _) => { _session.StopAllMirrors(); UpdateTray(); };
            _mirrorStopItems.Add(all);
        }
        Mirror.MirrorReceiver[] incoming;
        lock (_mirrorRx) incoming = [.. _mirrorRx.Values];
        foreach (var rx in incoming)
        {
            var item = new ToolStripMenuItem($"Close mirror of \"{Short(rx.Title)}\" ({PeerLabel} \u2192 this PC)");
            item.Click += (_, _) => rx.StopFromViewer();
            _mirrorStopItems.Add(item);
        }
        foreach (var item in _mirrorStopItems) _menu.Items.Insert(at++, item);
    }

    /// <summary>Receive thread: route a mirror frame to its receiver, opening one for a new mirror.</summary>
    private void OnMirrorFrame(Frame f)
    {
        byte id = Frame.MirrorIdOf(f);
        Mirror.MirrorReceiver? rx;
        lock (_mirrorRx)
        {
            long now = Environment.TickCount64;
            if (_mirrorEnded.TryGetValue(id, out long endedAt))
            {
                if (now - endedAt < 5000) return;
                _mirrorEnded.Remove(id);
            }
            if (f.Type == FrameType.MirrorEnd)
            {
                _mirrorEnded[id] = now;
                if (!_mirrorRx.Remove(id, out rx)) return;
            }
            else if (!_mirrorRx.TryGetValue(id, out rx))
            {
                rx = new Mirror.MirrorReceiver(id)
                {
                    Ui = a => { try { _window.BeginInvoke(a); } catch (Exception ex) { Log.Warn("mirror ui: " + ex.Message); } },
                    Send = _session.SendMirrorInput,
                    FrameColor = () => _settings.MirrorFrame,
                };
                _mirrorRx[id] = rx;
            }
        }
        rx.Handle(f);
    }

    /// <summary>UI thread: close every viewer window (exit).</summary>
    private void CloseAllMirrorReceivers()
    {
        Mirror.MirrorReceiver[] all;
        lock (_mirrorRx) { all = [.. _mirrorRx.Values]; _mirrorRx.Clear(); }
        foreach (var rx in all) rx.Close();
    }

    private async void CopyDiagnostics()
    {
        string adapter;
        try
        {
            var a = await Windows.Devices.Bluetooth.BluetoothAdapter.GetDefaultAsync();
            adapter = a == null ? "no adapter"
                : $"{a.BluetoothAddress:X12} LE={a.IsLowEnergySupported} central={a.IsCentralRoleSupported} peripheral={a.IsPeripheralRoleSupported} extAdv={a.IsExtendedAdvertisingSupported}";
        }
        catch (Exception ex) { adapter = "error: " + ex.Message; }
        try
        {
            string tray = _trayVerified switch { true => "yes", false => "no", null => "not yet" };
            Clipboard.SetText(_session.Diagnostics(adapter) + Environment.NewLine
                + $"Process: exe={Environment.ProcessPath}; startWithWindows={Startup.RegisteredValue() ?? "(off)"}; trayIconVerified={tray}");
            _tray.ShowBalloonTip(3000, "Glissando", "Diagnostics copied to the clipboard.", ToolTipIcon.Info);
        }
        catch (Exception ex) { Log.Warn("diagnostics: " + ex.Message); }
    }

    private void UpdateTray()
    {
        string text = _session.StatusText;
        string printing = _session.PrintProgress;
        _status.Text = printing == "" ? text : text + "\n" + printing;
        _lockItem.Checked = _session.Locked;
        _mirrorItem.Enabled = _session.Authenticated;
        bool mismatch = _session.TransportStatus.StartsWith("other PC runs");
        if (mismatch && !_versionWarned)
        {
            _versionWarned = true;
            _tray.ShowBalloonTip(8000, "Glissando", $"The other PC runs another Glissando version. Install {Program.Version} there too.", ToolTipIcon.Warning);
        }
        if (_session.Authenticated) _versionWarned = false;
        // Bluetooth trouble on either PC (BleHealth): a red line at the top of the menu that says what to do,
        // a red icon, and a balloon each time the advice changes.
        string problem = _session.BluetoothProblem;
        _bluetoothItem.Visible = problem != "";
        _bluetoothItem.Text = problem;
        if (problem != _bluetoothShown)
        {
            _bluetoothShown = problem;
            // Bluetooth switched off here (airplane mode, by hand) is the user's own doing: menu row and icon
            // only, no balloon. The other cases are faults the user cannot see otherwise.
            if (problem != "" && !problem.Contains("switched off")) ShowBluetoothBalloon(problem);
        }
        // Windows truncates a long tray tooltip on hover, so the tip is a short summary; the full multi-line
        // status lives in the first menu row (_status.Text above), which has no such limit.
        // Build id first so it survives the 63-char trim; the live status fills the rest.
        string tip = $"Glissando {Program.Version}";
        if (!_session.Authenticated)
            tip += ": " + _session.TransportStatus;                          // scanning / advertising / BLE error ...
        else
        {
            string role = _session.Controlling ? "controlling" : _session.Controlled ? "controlled" : "linked";
            string peer = string.IsNullOrEmpty(_session.PeerName) ? "" : " " + _session.PeerName;
            string locked = _session.Locked ? ", locked" : "";
            string via = _session.CableUp ? " via cable" : _session.UdpUp ? " via network" : " via Bluetooth";
            tip += $": {role}{peer}{locked}{via}";   // no round trip here: it changes all the time (see below)
        }
        // Every change of the tooltip or icon is a call into Explorer that waits for its answer, on this UI thread,
        // which also runs our low-level input hooks; with the round trip in the tip it changed with nearly every
        // state change. So: no round trip in the tip (it is in the menu's status line), and no call unless
        // something actually changed.
        string tipText = problem.Contains("switched off") ? Trim(tip, 44) + " - BLUETOOTH OFF"
            : problem.Contains("restart Windows") ? Trim(tip, 40) + " - BLUETOOTH STUCK"
            : problem != "" ? Trim(tip, 42) + " - Bluetooth not answering" : Trim(tip, 63);
        var icon = _session.TransportStatus.StartsWith("BLE error") || problem != "" ? _iconError
            : _session.Controlling ? _iconControlling
            : _session.Controlled ? _iconControlled
            : _session.Locked ? _iconLocked
            : _session.Authenticated ? _iconReady
            : _iconIdle;
        // Which link carries the traffic, as a badge in the icon's lower right corner: a solid white square for
        // the cable straight to the other PC, a white ring for the shared network (Wi-Fi), none for Bluetooth
        // alone. Only once linked; before that there is nothing to carry.
        var badge = !_session.Authenticated ? TrayIcons.Badge.None
            : _session.CableUp ? TrayIcons.Badge.Cable
            : _session.UdpUp ? TrayIcons.Badge.Network
            : TrayIcons.Badge.None;
        // A newer build: a green dot in the upper right corner when every linked PC has it ready (the Restart
        // item then updates them all at once), an amber ring while only some have it.
        var updates = Updates();
        icon = TrayIcons.WithBadge(icon, badge, updates);
        if (updates != UpdateState.None) tipText = Trim((updates == UpdateState.All ? "UPDATE READY - " : "update on its way - ") + tipText, 63);
        string newest = NewestBuild();
        bool both = _session.Authenticated && Updater.Build(_session.PeerVersion) >= CoordinatedUpdatesSince;
        _restartItem.Text = updates == UpdateState.All ? $"Update {(both ? "both PCs" : "this PC")} to {newest} (restart)"
            : updates == UpdateState.Some ? $"Restart {(both ? "both PCs" : "")} (update {newest} not yet on every PC)".Replace("  ", " ")
            : both ? "Restart both PCs" : "Restart";
        _boldFont ??= new Font(_restartItem.Font, FontStyle.Bold);
        _plainFont ??= _restartItem.Font;
        _restartItem.Font = updates == UpdateState.All ? _boldFont : _plainFont;
        if (_tray.Text != tipText) _tray.Text = tipText;
        if (!ReferenceEquals(_tray.Icon, icon)) _tray.Icon = icon;
    }

    /// <summary>One row per shared network this PC is on: ticked when the picture and input may go over it.
    /// A Private (home) network is ticked by Windows' own say and cannot be unticked here; a work (domain)
    /// network cannot be ticked (Settings allows work networks); any other -- a new Wi-Fi, which Windows calls
    /// Public -- is ticked by marking it as home here. eduroam is a work network and is left unticked.</summary>
    private void RebuildNetworkItems()
    {
        foreach (var it in _networkItems) { _menu.Items.Remove(it); it.Dispose(); }
        _networkItems.Clear();
        var nets = _session?.NetworksHere ?? [];
        int at = _menu.Items.IndexOf(_networkSeparator) + 1;
        foreach (var n in nets)
        {
            bool marked = _settings.HomeNetworks.Contains(n.Name, StringComparer.OrdinalIgnoreCase);
            string why = _settings.NetworkAtWork ? " (all networks allowed in Settings)"
                : n.Category == UdpPixelLink.Category.Private ? " (a private network in Windows)"
                : n.Category == UdpPixelLink.Category.Domain ? " (a work network)" : "";
            var item = new ToolStripMenuItem($"Home network: use \"{n.Name}\"{why}")
            {
                Checked = n.Used,
                Enabled = !_settings.NetworkAtWork && n.Category is not (UdpPixelLink.Category.Private or UdpPixelLink.Category.Domain),
            };
            string name = n.Name;
            item.Click += (_, _) =>
            {
                _session?.SetHomeNetwork(name, !marked);
                try { _settings.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
            };
            _menu.Items.Insert(at++, item);
            _networkItems.Add(item);
        }
        _networkSeparator.Visible = nets.Length > 0;
    }

    private void ShowBluetoothBalloon(string problem)
    {
        if (problem == "") return;
        string detail = problem.Contains("switched off")
            ? "Turn Bluetooth on in the quick settings or Settings > Bluetooth & devices (check that airplane mode is off). Glissando links up by itself once it is on."
            : problem.Contains("restart Windows")
            ? "Windows' Bluetooth has been stuck for minutes; turning it off and on does not cure this. Glissando reconnects by itself after the restart."
            : "Windows' Bluetooth stopped answering (it happens after sleep). Turn it off and on in Settings > Bluetooth & devices; Glissando reconnects by itself. If it keeps happening, restart Windows.";
        _tray.ShowBalloonTip(20000, "Glissando: " + problem, detail, ToolTipIcon.Warning);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 3)] + "...";

    private void OpenSettings()
    {
        if (_openForm != null) { _openForm.Activate(); return; }
        var working = _settings.Clone();
        _openForm = new SettingsForm(working, firstRun: false, _session.PeerName);
        _openForm.SetPeerLinked(_session.Authenticated);
        _openForm.Saved += Apply;
        _openForm.IdentifyRequested += () => _session.SendIdentify();
        _openForm.FormClosed += (_, _) => { _openForm.Dispose(); _openForm = null; };
        _openForm.Show();
    }

    private void Apply(Settings working)
    {
        bool restart = working.Passphrase != _settings.Passphrase || working.Ble != _settings.Ble || working.UdpMirror != _settings.UdpMirror || working.NetworkAtWork != _settings.NetworkAtWork;
        _settings.Passphrase = working.Passphrase;
        _settings.Ble = working.Ble;
        _settings.PeerX = working.PeerX;
        _settings.PeerY = working.PeerY;
        _settings.PeerShifts = working.PeerShifts;
        _settings.MyShifts = working.MyShifts;
        _settings.PlacementUpdated = working.PlacementUpdated;
        _settings.CaptureEnabled = working.CaptureEnabled;
        _settings.SyncClipboard = working.SyncClipboard;
        _settings.HideCursorWhileControlling = working.HideCursorWhileControlling;
        _settings.KeyboardFollowsCursor = working.KeyboardFollowsCursor; // forgotten here at first, like the two below
        _settings.HideMirroredWindow = working.HideMirroredWindow;   // these two were never copied: the boxes looked dead
        _settings.PowerSaveWhenIdle = working.PowerSaveWhenIdle;
        bool offerChanged = _settings.OfferAsScreen != working.OfferAsScreen;
        _settings.OfferAsScreen = working.OfferAsScreen;
        _settings.Wormholes = working.Wormholes;
        _settings.AutoUpdate = working.AutoUpdate;
        Layout.WormholesEnabled = working.Wormholes;
        _settings.UdpMirror = working.UdpMirror;
        _settings.NetworkAtWork = working.NetworkAtWork;
        _settings.MirrorFrameColor = working.MirrorFrameColor;
        bool phoneChanged = MergeSatellites(working.Satellites);   // added, removed and dragged on the Screens tab only
        _settings.Placements = working.Placements;
        try { _settings.Save(); } catch (Exception ex) { Log.Warn("save settings: " + ex.Message); }
        Log.Info($"settings saved: ble={_settings.Ble} peer origin=({_settings.PeerX},{_settings.PeerY}) capture={_settings.CaptureEnabled}");

        if (restart)
        {
            Log.Info("passphrase, Bluetooth role or network mirroring changed; restarting");
            _session.Dispose();
            _capture.Dispose();
            _tray.Visible = false;
            Application.Restart();
            return;
        }
        _session.ApplySettings();
        if (offerChanged) StartScreenServer();
        if (phoneChanged)
        {
            Log.Info($"satellites changed on the Screens tab: {_settings.Satellites.Count} now");
            StartPhone();
        }
    }

    /// <summary>The dialog's satellites into the live settings: where each lies from the dialog, and the id and name
    /// the hub filled in meanwhile from the live entry, which the dialog's copy predates. True when one was added or
    /// removed (the hub starts over); a moved one takes effect at once.</summary>
    private bool MergeSatellites(List<SatelliteScreen> edited)
    {
        var live = _settings.Satellites;
        var merged = edited.Select(w =>
        {
            var l = live.FirstOrDefault(x => x.Key == w.Key);
            if (l == null) return w.Clone();
            l.Edge = w.Edge;
            l.Monitor = w.Monitor;
            l.OnPeer = w.OnPeer;
            return l;
        }).ToList();
        bool changed = merged.Count != live.Count || merged.Any(m => !live.Contains(m));
        _settings.Satellites = merged;
        return changed;
    }

    // ---- screen satellites (phones, Raspberry Pis) ----

    private Phone.SatelliteServer? _screenServer;

    /// <summary>This PC offered to other PCs as a screen they drive (Settings.OfferAsScreen).</summary>
    private void StartScreenServer()
    {
        _screenServer?.Dispose();
        _screenServer = null;
        if (!_settings.OfferAsScreen) return;
        _screenServer = new Phone.SatelliteServer(_settings,
            () => !_session.LocalLocked && !_capture.Remote && !_session.Controlled);
        _screenServer.Start();
    }

    /// <summary>How far the linked PCs are with a newer build: none has one, some do, or all do (then the tray
    /// offers to restart them all into it together).</summary>
    internal enum UpdateState { None, Some, All }

    /// <summary>Builds from this one on say which build they have ready (UpdateReady) and restart together
    /// (RestartTogether). An older peer does neither: it is left out of "all".</summary>
    private const int CoordinatedUpdatesSince = 227;

    private string NewestBuild()
    {
        string best = Program.Version;
        foreach (var v in new[] { _updater?.Pending, _session.PeerVersion, _session.PeerPendingUpdate })
            if (Updater.Build(v) > Updater.Build(best)) best = v!;
        return best;
    }

    private UpdateState Updates()
    {
        int running = Updater.Build(Program.Version);
        int here = Math.Max(running, Updater.Build(_updater?.Pending));
        if (!_session.Authenticated) return here > running ? UpdateState.All : UpdateState.None;
        int peerRunning = Updater.Build(_session.PeerVersion);
        int peer = Math.Max(peerRunning, Updater.Build(_session.PeerPendingUpdate));
        int newest = Math.Max(here, peer);
        // Nothing downloaded anywhere: all well if both run the same build; otherwise one lags behind.
        if (here == running && peer == peerRunning) return running == peerRunning ? UpdateState.None : UpdateState.Some;
        // Every PC has the newest build ready (or runs it), and something is to restart into it.
        if (here == newest && (peer == newest || peerRunning < CoordinatedUpdatesSince)) return UpdateState.All;
        return UpdateState.Some;
    }

    /// <summary>Restart every linked PC together (into the newest build each has ready): one click from either.</summary>
    private void RestartAll()
    {
        if (_session.Authenticated && Updater.Build(_session.PeerVersion) >= CoordinatedUpdatesSince)
        {
            _session.RestartTogether();
            // Let the frame (sent several times) get out before this PC goes.
            var t = new System.Windows.Forms.Timer { Interval = 500 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); Exit(restart: true); };
            t.Start();
        }
        else Exit(restart: true);
    }

    /// <summary>"Show the screen of ..." for each linked satellite (a phone shares it; see Phone/PhoneScreen.cs), after
    /// the mirror items; "Close ..." while one is shown.</summary>
    private void RebuildPhoneScreenItems()
    {
        foreach (var old in _phoneScreenItems) { _menu.Items.Remove(old); old.Dispose(); }
        _phoneScreenItems.Clear();
        var hub = _phone;
        int at = _menu.Items.IndexOf(_mirrorListItem) + 1;
        if (Phone.PhoneScreen.Current != null)
        {
            var close = new ToolStripMenuItem("Close the phone's screen");
            close.Click += (_, _) => Phone.PhoneScreen.Current?.Dispose();
            _phoneScreenItems.Add(close);
        }
        else if (hub != null)
        {
            foreach (var link in hub.Linked())
            {
                var l = link;
                var item = new ToolStripMenuItem($"Show the screen of {l.Label}");
                item.Click += (_, _) => { if (_phone is { } h) Phone.PhoneScreen.Open(_settings, h, l); };
                _phoneScreenItems.Add(item);
            }
        }
        foreach (var item in _phoneScreenItems) _menu.Items.Insert(at++, item);
    }

    private void StartPhone()
    {
        Phone.PhoneScreen.Current?.Dispose();
        _phone?.Dispose();
        _phone = null;
        _capture.CanEnterPhone = null;
        _injector.CanRelayToPhone = null;
        _session.PhonePlacement = null;
        _session.PeerPhoneReached = null;
        if (_settings.Satellites.Count == 0) { _session.SendPhonePlace(); return; }
        var phone = _phone = new Phone.SatelliteHub(_settings, _capture, _injector);
        _capture.CanEnterPhone = () => phone.AnyLinked && !_session.Locked && !_session.LocalLocked && !_session.Controlled;
        _injector.CanRelayToPhone = () => phone.AnyLinked && !_session.LocalLocked;
        _session.PhonePlacement = phone.PeerPlacements;
        _session.PeerPhoneReached = (c, driving) => !_session.LocalLocked && phone.FromPeer(c, driving);
        // A satellite at the other PC's screen linked or lost: that PC learns whether its edge leads there now.
        string sent = "";
        phone.StateChanged += () =>
        {
            string now = string.Join(";", phone.PeerPlacements());
            if (now == sent) return;
            sent = now;
            _session.SendPhonePlace();
        };
        // A phone started sharing its screen from its own button: open the window for it.
        phone.MirrorStateReceived += (link, state) =>
        {
            if (state.Length > 0 && state[0] == 1 && Phone.PhoneScreen.Current == null && link.Entry != null)
                _window.BeginInvoke(() => Phone.PhoneScreen.OnUnaskedReady(_settings, phone, link, state));
        };
        phone.Start();
    }

    private static void OpenPath(string path)
    {
        try
        {
            if (!File.Exists(path)) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, "");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("open: " + ex.Message); }
    }

    private bool _exiting;

    /// <param name="restart">Start the exe again once this one has let go: a newer build that Unisono has put in
    /// place (the running exe is replaced on its next start) then takes over, without a trip to the Start menu.</param>
    private void Exit(bool restart = false)
    {
        if (_exiting) return;
        _exiting = true;
        Log.Info(restart ? "restarting" : "exiting");
        try
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= _powerHandler;
            Microsoft.Win32.SystemEvents.SessionSwitch -= _sessionHandler;
            _fgTimer.Stop();
            _updater?.Dispose();
            _fgTimer.Dispose();
            _printFolder.Dispose();
            _outboxWatch.Dispose();
            _trayCheck.Stop();
            _trayCheck.Dispose();
            InstanceSignals.Dispose();
            CloseAllMirrorReceivers();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Phone.PhoneScreen.Current?.Dispose();
            _phone?.Dispose();
            _screenServer?.Dispose();
            _session.Dispose();
            _capture.Dispose();
            // One exit took 44 s with nothing logged (2026-09-15); say how long the teardown took.
            Log.Info($"session closed in {sw.ElapsedMilliseconds} ms");
            Host.CursorHider.RestoreAll();
            _tray.Visible = false;
            _tray.Dispose();
        }
        catch (Exception ex) { Log.Warn("exit cleanup: " + ex.Message); }
        if (restart)
        {
            // The new instance waits up to 5 s for this one's single-instance mutex, which goes with this process.
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? Application.ExecutablePath) { UseShellExecute = false }); }
            catch (Exception ex) { Log.Warn("restart: " + ex.Message); }
        }
        ExitThread();
        // Guarantee the process actually terminates and releases the exe, even if some background or
        // WinRT thread would otherwise keep it alive (which once left it running with no tray icon).
        Log.Info("exit: process ending");
        Environment.Exit(0);
    }

    // ---- IClipboardAccess (marshalled to the STA thread) ----

    public string? GetText()
    {
        string? result = null;
        _window.Invoke(() => { if (Clipboard.ContainsText()) result = Clipboard.GetText(); });
        return result;
    }

    public void SetText(string text) => _window.Invoke(() => Clipboard.SetText(text));

    // The picture last put on the clipboard by the other PC, with the clipboard's sequence number at that
    // moment: while nothing has replaced it, GetImage hands back these very bytes, so the hash the session
    // compares matches and the picture is not sent straight back on the return crossing (a re-encoded PNG of
    // the same bitmap would not be byte-identical).
    private uint _setImageSeq;
    private byte[]? _setImageBytes;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();

    public byte[]? GetImage(int maxBytes)
    {
        byte[]? result = null;
        _window.Invoke(() =>
        {
            if (!Clipboard.ContainsImage() || Clipboard.ContainsText()) return;
            if (_setImageBytes != null && GetClipboardSequenceNumber() == _setImageSeq) { result = _setImageBytes; return; }
            using var img = Clipboard.GetImage();
            if (img == null) return;
            using var ms = new MemoryStream();
            img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            if (ms.Length <= maxBytes) { result = ms.ToArray(); return; }
            long pngSize = ms.Length;
            ms.SetLength(0);
            var jpeg = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var p = new System.Drawing.Imaging.EncoderParameters(1);
            p.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            img.Save(ms, jpeg, p);
            if (ms.Length <= maxBytes) result = ms.ToArray();
            else Log.Warn($"clipboard picture not sent: {pngSize / 1024} kB as PNG, {ms.Length / 1024} kB as JPEG, more than the {maxBytes / 1024} kB that Bluetooth carries in reasonable time");
        });
        return result;
    }

    public string[]? GetFiles(out bool move)
    {
        string[]? result = null;
        bool cut = false;
        _window.Invoke(() =>
        {
            if (!Clipboard.ContainsFileDropList()) return;
            result = Clipboard.GetFileDropList().Cast<string>().ToArray();
            // Explorer marks Ctrl+X with "Preferred DropEffect" = DROPEFFECT_MOVE (2).
            if (Clipboard.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                var b = new byte[4];
                ms.Position = 0;
                ms.ReadExactly(b);
                cut = (BitConverter.ToInt32(b) & 2) != 0;
            }
        });
        move = cut;
        return result;
    }

    public void SetFiles(string[] paths, bool move) => _window.Invoke(() =>
    {
        var data = new DataObject();
        var list = new System.Collections.Specialized.StringCollection();
        list.AddRange(paths);
        data.SetFileDropList(list);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(move ? 2 : 5)));   // move | copy+link
        Clipboard.SetDataObject(data, copy: true);
    });

    public void SetImage(byte[] encoded) => _window.Invoke(() =>
    {
        using var ms = new MemoryStream(encoded);
        using var img = Image.FromStream(ms);
        Clipboard.SetImage(img);
        _setImageSeq = GetClipboardSequenceNumber();
        _setImageBytes = encoded;
    });
}

internal static class TrayIcons
{
    /// <summary>The link the traffic goes over, drawn as a corner badge.</summary>
    public enum Badge { None, Network, Cable }

    // One icon per (state icon, badge), made once: the tray swaps icons by reference, and a fresh Icon each
    // update would be a call into Explorer every time (see TrayContext.UpdateStatus).
    private static readonly Dictionary<(Icon, Badge, TrayContext.UpdateState), Icon> _badged = [];
    private static readonly Dictionary<Icon, Color> _accents = [];

    public static Icon WithBadge(Icon plain, Badge badge, TrayContext.UpdateState update = TrayContext.UpdateState.None)
    {
        if ((badge == Badge.None && update == TrayContext.UpdateState.None) || !_accents.TryGetValue(plain, out var accent)) return plain;
        if (!_badged.TryGetValue((plain, badge, update), out var icon)) _badged[(plain, badge, update)] = icon = Make(accent, badge, update);
        return icon;
    }

    /// <summary>Rounded dark square with a slur curve; the curve's colour shows the state, a white badge in
    /// the lower right corner the link (none: Bluetooth).</summary>
    public static Icon Make(Color accent) { var i = Make(accent, Badge.None); _accents[i] = accent; return i; }

    private static Icon Make(Color accent, Badge badge, TrayContext.UpdateState update = TrayContext.UpdateState.None)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(30, 32, 46));
            using var path = RoundedRect(new Rectangle(1, 1, size - 2, size - 2), 7);
            g.FillPath(bg, path);
            using var pen = new Pen(accent, 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawBezier(pen, new PointF(6, 23), new PointF(11, 6), new PointF(21, 26), new PointF(26, 9));
            if (badge != Badge.None)
            {
                // Big enough to read at 16 px, with a dark rim so it stands apart from the curve.
                var r = new RectangleF(19, 19, 12, 12);
                using var rim = new SolidBrush(Color.FromArgb(30, 32, 46));
                g.FillRectangle(rim, RectangleF.Inflate(r, 1.5f, 1.5f));
                if (badge == Badge.Cable)
                    g.FillRectangle(Brushes.White, r);
                else
                {
                    using var ring = new Pen(Color.White, 3f);
                    g.DrawEllipse(ring, RectangleF.Inflate(r, -1.5f, -1.5f));
                }
            }
            if (update != TrayContext.UpdateState.None)
            {
                // Upper right: a solid green dot = the update is ready on every linked PC; an amber ring = only
                // on some of them so far.
                var r = new RectangleF(18, 1, 13, 13);
                using var rim = new SolidBrush(Color.FromArgb(30, 32, 46));
                g.FillEllipse(rim, RectangleF.Inflate(r, 1.5f, 1.5f));
                if (update == TrayContext.UpdateState.All)
                {
                    using var dot = new SolidBrush(Color.FromArgb(60, 220, 90));
                    g.FillEllipse(dot, r);
                }
                else
                {
                    using var ring = new Pen(Color.FromArgb(255, 180, 40), 3f);
                    g.DrawEllipse(ring, RectangleF.Inflate(r, -1.5f, -1.5f));
                }
            }
        }
        IntPtr h = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(h);
            return (Icon)tmp.Clone();
        }
        finally { Native.DestroyIcon(h); }
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
