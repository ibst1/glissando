using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Glissando.Mirror;

/// <summary>
/// Source side of an interactive mirror: applies the viewer's pointer, clicks, wheel and keys to the mirrored
/// window. Everything goes through SendInput, the one path every application honours -- posting WM_* messages
/// to a background window loses the modifier state and is ignored by half the programs out there -- which
/// means the window must be on screen and in front when the input lands. So it is restored and brought forward
/// before a click or key (see Raise: Windows will not hand a background process the foreground for the asking,
/// so it attaches to the foreground thread's input queue first). The source screen shows the window while that
/// happens; nobody is sitting at it, the user is at the viewer. Pointer moves alone never raise the window,
/// they only place the cursor, so hover works once it is up; while the window is hidden here the cursor is
/// hidden with it.
/// </summary>
internal sealed class MirrorTarget
{
    private readonly IntPtr _hwnd;
    private readonly HashSet<(ushort vk, ushort scan, bool ext)> _keysDown = [];
    private readonly HashSet<byte> _buttonsDown = [];
    private readonly object _gate = new();
    private long _lastInputLog;
    private int _inputsApplied;

    public MirrorTarget(IntPtr hwnd) => _hwnd = hwnd;

    /// <summary>A mouse button pressed through the mirror and not yet released (a drag in progress).</summary>
    public bool ButtonsHeld { get { lock (_gate) return _buttonsDown.Count > 0; } }

    /// <summary>The picture the viewer sees is the window's VISIBLE frame (GPU capture), not GetWindowRect with
    /// its invisible borders, so a mirror pixel maps from the visible bounds' corner.</summary>
    public volatile bool UseVisibleBounds;

    public void Apply(Frame f)
    {
        lock (_gate)
        {
            if (f.Type is FrameType.MirrorPointer or FrameType.MirrorMouse or FrameType.MirrorKey) WindowHider.Driven(_hwnd);
            switch (f.Type)
            {
                case FrameType.MirrorPointer:
                    if (f.Payload.Length >= 5) Place(f.U16(1), f.U16(3), raise: false, slide: false);
                    break;
                case FrameType.MirrorMouse:
                    if (f.Payload.Length >= 9) Mouse(f.Payload[1], f.U16(2), f.U16(4), f.Payload[6], f.I16(7));
                    break;
                case FrameType.MirrorKey:
                    if (f.Payload.Length >= 6) Key(f.U16(1), f.U16(3), (f.Payload[5] & 1) != 0, (f.Payload[5] & 2) != 0);
                    break;
                case FrameType.MirrorResize:
                    if (f.Payload.Length >= 5) Resize(f.U16(1), f.U16(3));
                    break;
            }
            // Evidence in the log that the viewer's input reaches this side and where it lands: a line every
            // few seconds while it flows, not one per event.
            if (f.Type != FrameType.MirrorPointer)
            {
                _inputsApplied++;
                long now = Stopwatch.GetTimestamp();
                if (now - _lastInputLog > Stopwatch.Frequency * 4)
                {
                    _lastInputLog = now;
                    Log.Info($"mirror input: {_inputsApplied} click/key events applied; foreground now \"{WindowCapture.Title(GetForegroundWindow())}\"");
                    _inputsApplied = 0;
                }
            }
        }
    }

    /// <summary>Put the cursor on a source-window pixel (the capture is the window rectangle, so the offset is
    /// from its top-left corner); false if the window is gone.</summary>
    private bool Place(int x, int y, bool raise, bool slide = true)
    {
        if (!IsWindow(_hwnd)) return false;
        if (raise && !Raise()) return false;
        // The cursor is moved here for hover to work in the mirror, but over a window hidden on this PC it is
        // a pointer wandering across nothing (2026-10-05): hide it too, as if it had moved over with the window.
        // It comes back when the window shows again (WindowHider) or this PC's own mouse moves (Session).
        if (WindowHider.IsHidden(_hwnd)) Host.CursorHider.Hide(Host.CursorHider.Mirror);
        var at = Corner();
        if (at is not Point c) return false;
        var p = new Point(c.X + x, c.Y + y);
        // Only for a click or a wheel turn: sliding at every hover move shifted the window dozens of times a
        // second (2026-12-08 10:38), and a hover off the screen costs nothing.
        if (slide && !OnAScreen(p) && GetWindowRect(_hwnd, out var r))
        {
            // The point is off every screen here: the window reaches past this PC's screens (partly off the edge,
            // or bigger than the screen for a viewer on a larger one). The cursor cannot go there -- Windows keeps
            // it on the screens -- so a click on Edge's Maximize landed on its Copilot button further left
            // (2026-12-08). Slide the window, hidden here anyway, so the point lies on a screen.
            // Within the screen the window is on: onto another screen with another scaling, Windows rescaled
            // the window (Edge on RS between the 150 % panel and a 100 % screen: wrong size and resolution).
            // The whole window in that screen when it fits, else just enough for the point.
            // The work area, not the whole screen: a point under the taskbar is on a screen, but a click there
            // hits the taskbar, not the window (Google Calendar's Save button, 2026-12-08 13:05).
            var b = Screen.FromHandle(_hwnd).WorkingArea;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            int nx = w <= b.Width ? Math.Clamp(r.Left, b.Left, b.Right - w) : r.Left + Math.Clamp(p.X, b.Left + 1, b.Right - 2) - p.X;
            int ny = h <= b.Height ? Math.Clamp(r.Top, b.Top, b.Bottom - h) : r.Top + Math.Clamp(p.Y, b.Top + 1, b.Bottom - 2) - p.Y;
            int dx = nx - r.Left, dy = ny - r.Top;
            SetWindowPos(_hwnd, IntPtr.Zero, r.Left + dx, r.Top + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            Log.Info($"mirror: source window slid by ({dx},{dy}) so the viewer's pointer lands on a screen, clear of the taskbar");
            if (Corner() is Point c2) p = new Point(c2.X + x, c2.Y + y);
        }
        Native.MoveCursorAbsolute(p.X, p.Y);
        return true;
    }

    /// <summary>Screen point of the picture's top-left corner: the visible frame with GPU capture, else the
    /// window rectangle.</summary>
    private Point? Corner()
    {
        if (UseVisibleBounds)
        {
            var vb = WindowCapture.VisibleBounds(_hwnd);
            return vb.IsEmpty ? null : vb.Location;
        }
        return GetWindowRect(_hwnd, out var r) ? new Point(r.Left, r.Top) : null;
    }

    /// <summary>Within a screen's work area: off every screen the cursor cannot go, and under the taskbar (or a
    /// docked app bar) a click lands on that instead of the window.</summary>
    private static bool OnAScreen(Point p) => Screen.AllScreens.Any(s => s.WorkingArea.Contains(p));

    /// <summary>The viewer resized the mirror's window: give the source window that size (the visible frame,
    /// which is what the mirror shows), keeping its position. A maximized window is restored first, without
    /// activating it, since a maximized window cannot be sized.</summary>
    // The window's size before the viewer first resized it, and whether it was maximized: given back when the
    // mirror stops. A window mirrored LU -> RS took the size of RS's screen and kept it back on LU (2026-12-04).
    private Size? _sizeBefore;
    private bool _zoomedBefore;

    /// <summary>Give the window back the size (and maximized state) it had before the viewer resized it.</summary>
    public void RestoreSize()
    {
        lock (_gate)
        {
            if (_sizeBefore is not Size s || !IsWindow(_hwnd)) return;
            _sizeBefore = null;
            if (_zoomedBefore) { ShowWindow(_hwnd, SW_MAXIMIZE); Log.Info("mirror: source window maximized again, as before the mirror"); return; }
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, s.Width, s.Height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            Log.Info($"mirror: source window back to its own size {s.Width}x{s.Height}");
        }
    }

    private void Resize(int w, int h)
    {
        if (!IsWindow(_hwnd) || w < 50 || h < 50) return;
        if (_sizeBefore == null && GetWindowRect(_hwnd, out var first))
        {
            _zoomedBefore = IsZoomed(_hwnd);
            _sizeBefore = new Size(first.Right - first.Left, first.Bottom - first.Top);
        }
        if (IsZoomed(_hwnd)) ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        if (!GetWindowRect(_hwnd, out var r)) return;
        int extraW = 0, extraH = 0;
        if (UseVisibleBounds && WindowCapture.VisibleBounds(_hwnd) is { IsEmpty: false } vb)
        {
            extraW = (r.Right - r.Left) - vb.Width;   // the invisible resize borders around the visible frame
            extraH = (r.Bottom - r.Top) - vb.Height;
        }
        int ow = r.Right - r.Left, oh = r.Bottom - r.Top, nw = w + extraW, nh = h + extraH;
        // A Store app (Windows Settings) lives in an ApplicationFrameHost frame that put itself back to its old
        // size about a second after a bare SetWindowPos (2026-12-04, Settings mirrored LU -> RS). Its content
        // takes a new size at the end of a size/move loop, so wrap the change in one, as a drag would.
        bool frame = WindowCapture.ClassName(_hwnd) == "ApplicationFrameWindow";
        if (frame) SendMessageTimeout(_hwnd, WM_ENTERSIZEMOVE, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, nw, nh, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        // Windows caps a window at this PC's screens (WM_GETMINMAXINFO's max track size, asked during
        // WM_WINDOWPOSCHANGING), so a viewer on a bigger screen on the other PC could not make the mirror bigger
        // than this PC's screen (2026-12-08). Skipping that message lets the window take the size; most apps
        // then lay out for it like any other size.
        bool beyond = false;
        if (GetWindowRect(_hwnd, out var got) && (got.Right - got.Left < nw || got.Bottom - got.Top < nh))
        {
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, nw, nh, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
            beyond = true;
        }
        if (frame) SendMessageTimeout(_hwnd, WM_EXITSIZEMOVE, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
        Log.Info($"mirror: source window resized to {w}x{h} for the viewer{(frame ? " (app frame)" : "")}{(beyond ? " (beyond this PC's screen size)" : "")}");
        // Say so in the log when the window would not keep the size, rather than leaving only a later begin.
        var hwnd = _hwnd;
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            if (!IsWindow(hwnd) || !GetWindowRect(hwnd, out var now)) return;
            int cw = now.Right - now.Left, ch = now.Bottom - now.Top;
            if (cw == ow && ch == oh && (ow != nw || oh != nh))
                Log.Warn($"mirror: the source window went back to {ow}x{oh} instead of {nw}x{nh}; it does not take a size from outside");
        });
    }

    /// <summary>A window carried back from the other PC: put it with its title bar under the pointer, in front,
    /// so the drag goes on with it (the left button, held or pressed right after, grabs the title bar).</summary>
    internal static void PlaceUnderCursor(IntPtr hwnd)
    {
        if (!IsWindow(hwnd) || !GetWindowRect(hwnd, out var r) || !Native.GetCursorPos(out var c)) return;
        if (IsIconic(hwnd) || IsZoomed(hwnd)) { ShowWindow(hwnd, SW_RESTORE); GetWindowRect(hwnd, out r); }
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        // Into the visible frame's caption, clear of the min/max/close buttons on the right.
        var vb = WindowCapture.VisibleBounds(hwnd);
        int inset = vb.IsEmpty ? 8 : vb.Left - r.Left;
        int x = c.X - inset - Math.Min(160, w / 3), y = c.Y - (vb.IsEmpty ? 0 : vb.Top - r.Top) - 12;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        ForceForeground(hwnd);
    }

    /// <summary>Pull a window that is mostly off every screen (left where a drag over the edge took it) back so
    /// at least its caption shows.</summary>
    internal static void EnsureOnScreen(IntPtr hwnd)
    {
        if (!IsWindow(hwnd) || IsIconic(hwnd) || !GetWindowRect(hwnd, out var r)) return;
        var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        var wa = Screen.FromRectangle(rect).WorkingArea;
        int x = Math.Clamp(r.Left, wa.Left - rect.Width + 160, wa.Right - 160);
        int y = Math.Clamp(r.Top, wa.Top, wa.Bottom - 80);
        if (x == r.Left && y == r.Top) return;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        Log.Info($"mirror: window {hwnd:X} was mostly off the screen; moved back to ({x},{y})");
    }

    private const uint SWP_NOSIZE = 0x1;
    private const int SW_MAXIMIZE = 3;
    private const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
    private const uint SMTO_ABORTIFHUNG = 0x2;
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, uint flags, uint timeoutMs, out IntPtr result);

    /// <summary>Bring the source window forward for a click or key. False only when it is on another virtual
    /// desktop and could not be moved here: then the input is dropped rather than switch this PC's desktop or
    /// land in whatever window is in front.</summary>
    private bool Raise()
    {
        if (!VirtualDesktop.BringHere(_hwnd)) return false;
        if (IsIconic(_hwnd)) ShowWindow(_hwnd, SW_RESTORE);
        if (!ForceForeground(_hwnd))
            Log.Warn($"mirror: could not bring the source window to the front (foreground stays \"{WindowCapture.Title(GetForegroundWindow())}\")");
        return true;
    }

    /// <summary>Make a window the foreground window from this background process; false if Windows refused.</summary>
    internal static bool ForceForeground(IntPtr hwnd)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == hwnd) return true;
        // Never across virtual desktops: Windows would switch this PC to the window's desktop (2026-12-08).
        if (!VirtualDesktop.BringHere(hwnd)) return false;
        // Windows refuses a background process the foreground: SetForegroundWindow from here merely flashed
        // the taskbar, the window stayed buried behind whatever was in front on this PC, and the viewer's
        // clicks landed on THAT window while its picture never changed -- the "frozen mirror" (2026-09-12).
        // The permitted way round: attach to the input queue of the thread that currently owns the
        // foreground, which lets the switch through, and drop the foreground-lock timeout for the moment.
        // Nobody sits at this PC while it is being driven through the mirror, so stealing focus is the
        // intent, not a side effect.
        // The attachment that counts is OUR calling thread's: joined to the queue that owns the foreground,
        // our SetForegroundWindow is treated as coming from the foreground itself. (Attaching the foreground
        // thread to the target's, two foreign queues, was the first attempt and failed on every click.)
        uint me = GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint target = GetWindowThreadProcessId(hwnd, out _);
        SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, IntPtr.Zero, 0);
        bool toFg = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        bool toTarget = target != 0 && target != me && target != fgThread && AttachThreadInput(me, target, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (toTarget) AttachThreadInput(me, target, false);
            if (toFg) AttachThreadInput(me, fgThread, false);
        }
        return GetForegroundWindow() == hwnd;
    }

    private void Mouse(byte kind, int x, int y, byte button, int delta)
    {
        if (!Place(x, y, raise: kind is 1 or 2)) return;
        switch (kind)
        {
            case 1 or 2:
            {
                bool down = kind == 1;
                if (!ButtonFlag(button, down, out uint flag, out uint data)) return;
                if (down) _buttonsDown.Add(button); else _buttonsDown.Remove(button);
                Native.Send(Native.Mouse(flag, data: data));
                break;
            }
            case 3: Native.Send(Native.Mouse(Native.MOUSEEVENTF_WHEEL, data: unchecked((uint)delta))); break;
            case 4: Native.Send(Native.Mouse(Native.MOUSEEVENTF_HWHEEL, data: unchecked((uint)delta))); break;
        }
    }

    private static bool ButtonFlag(byte button, bool down, out uint flag, out uint data)
    {
        data = 0;
        switch (button)
        {
            case 1: flag = down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP; return true;
            case 2: flag = down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP; return true;
            case 3: flag = down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP; return true;
            case 4: flag = down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP; data = 1; return true;
            case 5: flag = down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP; data = 2; return true;
            default: flag = 0; return false;
        }
    }

    private void Key(ushort vk, ushort scan, bool up, bool ext)
    {
        if (!IsWindow(_hwnd)) return;
        if (!up && !Raise()) return;
        ext = Native.TrackedExt(vk, ext);
        var key = (vk, scan, ext);
        if (up) _keysDown.Remove(key); else _keysDown.Add(key);
        // The injector's rule: an injected held modifier sticks only to the very next key, so re-assert every
        // held modifier before each non-modifier key-down.
        if (!up && vk != 0 && !Native.IsModifierVk(vk))
            foreach (var m in _keysDown)
                if (m.vk != 0 && Native.IsModifierVk(m.vk))
                    Client.InputInjector.SendKey(m.vk, m.scan, up: false, m.ext);
        Client.InputInjector.SendKey(vk, scan, up, ext);
    }

    /// <summary>Release whatever the viewer still holds, so nothing sticks when the mirror stops.</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (var k in _keysDown.ToArray()) Client.InputInjector.SendKey(k.vk, k.scan, up: true, k.ext);
            _keysDown.Clear();
            foreach (var b in _buttonsDown.ToArray())
                if (ButtonFlag(b, false, out uint flag, out uint data)) Native.Send(Native.Mouse(flag, data: data));
            _buttonsDown.Clear();
        }
    }

    private const int SW_RESTORE = 9, SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOSENDCHANGING = 0x400;
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, IntPtr vparam, uint winIni);
    private const uint SPI_SETFOREGROUNDLOCKTIMEOUT = 0x2001;
}
