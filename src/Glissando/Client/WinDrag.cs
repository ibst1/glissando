using System.Runtime.InteropServices;
using System.Text;

namespace Glissando.Client;

/// <summary>Win + left-drag moves the window under the pointer, for a PC controlled from the other one.
/// PowerToys' Grab and Move does this for the local mouse but ignores injected input on purpose (its devdocs:
/// it "intentionally rejects input marked LLKHF_INJECTED or LLMHF_INJECTED"), and all of Glissando's input
/// is injected, so Win+drag did nothing on the controlled PC (2026-12-04). Not thread-safe: the injector's lock.</summary>
internal sealed class WinDrag
{
    private IntPtr _hwnd;
    private POINT _grab;      // cursor at the press
    private RECT _start;      // window at the press

    public bool Active => _hwnd != IntPtr.Zero;
    public IntPtr Window => _hwnd;

    /// <summary>The left button went down with Win held: grab the top-level window under the pointer. False
    /// (nothing grabbed: the click goes through as usual) over the desktop, the taskbar or our own windows.</summary>
    public bool TryBegin()
    {
        if (!GetCursorPos(out var p)) return false;
        IntPtr h = GetAncestor(WindowFromPoint(p), GA_ROOT);
        if (h == IntPtr.Zero || !IsWindowVisible(h)) return false;
        var cls = new StringBuilder(64);
        GetClassName(h, cls, cls.Capacity);
        if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;
        if (IsZoomed(h))
        {
            // A maximized window comes off at its normal size, under the pointer where it was grabbed across.
            if (!GetWindowRect(h, out var max)) return false;
            double fx = max.Right > max.Left ? (p.X - max.Left) / (double)(max.Right - max.Left) : 0.5;
            ShowWindow(h, SW_RESTORE);
            if (!GetWindowRect(h, out var r)) return false;
            int w = r.Right - r.Left;
            int x = p.X - (int)(fx * w), y = p.Y - Math.Min(p.Y - max.Top, 15);
            SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        if (!GetWindowRect(h, out _start)) return false;
        _grab = p; _hwnd = h;
        SetForegroundWindow(h);
        return true;
    }

    /// <summary>After each injected move: the window follows the pointer.</summary>
    public void Follow()
    {
        if (!Active || !GetCursorPos(out var p)) return;
        if (!IsWindow(_hwnd)) { _hwnd = IntPtr.Zero; return; }
        SetWindowPos(_hwnd, IntPtr.Zero, _start.Left + p.X - _grab.X, _start.Top + p.Y - _grab.Y, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>The local mouse moved to <paramref name="x"/>,<paramref name="y"/> (from the low-level hook, before
    /// the cursor itself has moved): the window follows.</summary>
    public void FollowTo(int x, int y)
    {
        if (!Active) return;
        if (!IsWindow(_hwnd)) { _hwnd = IntPtr.Zero; return; }
        SetWindowPos(_hwnd, IntPtr.Zero, _start.Left + x - _grab.X, _start.Top + y - _grab.Y, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public void End() => _hwnd = IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    private const uint GA_ROOT = 2, SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    private const int SW_RESTORE = 9;
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
}
