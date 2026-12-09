using System.Runtime.InteropServices;

namespace Glissando.Mirror;

/// <summary>
/// Keeps the mirror from switching this PC's virtual desktop. The mirror drives a window by bringing it to the
/// front, and Windows switches to the desktop a window is on when it comes to the front: RS jumped to another
/// desktop under the user's hands whenever the mirror of an Edge window parked there was clicked (2026-12-08).
/// So before a window is brought forward it is moved to the desktop shown now. Windows' own
/// IVirtualDesktopManager can tell whether a window is on the current desktop but moves only the caller's own
/// windows, so the move is asked of DalSegno (DALSEGNO_CMD 14), whose desktop DLL can move any window. When
/// neither can, the window is left where it is and not brought forward: better a click that does nothing than a
/// desktop switch or a click landing in whatever window is in front.
/// </summary>
internal static class VirtualDesktop
{
    [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, [MarshalAs(UnmanagedType.Bool)] out bool onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    [ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")]
    private class VirtualDesktopManagerClass { }

    [ThreadStatic] private static IVirtualDesktopManager? _manager;

    /// <summary>False only when Windows says the window is on another virtual desktop; true when it is on this
    /// one, on all of them, or when that cannot be told (no virtual desktops, the API failed).</summary>
    public static bool IsOnCurrent(IntPtr hwnd)
    {
        try
        {
            _manager ??= (IVirtualDesktopManager)new VirtualDesktopManagerClass();
            return _manager.IsWindowOnCurrentVirtualDesktop(hwnd, out bool on) != 0 || on;
        }
        catch (Exception e)
        {
            _manager = null;
            Log.Warn("virtual desktop check: " + e.Message);
            return true;
        }
    }

    /// <summary>Make sure the window is on the desktop shown now, moving it here through DalSegno if it is on
    /// another one. False when it stays on another desktop: then it must not be brought to the front.</summary>
    public static bool BringHere(IntPtr hwnd)
    {
        if (IsOnCurrent(hwnd)) return true;
        bool asked = DalSegnoLink.MoveToCurrentDesktop(hwnd);
        if (asked && IsOnCurrent(hwnd))
        {
            Log.Info($"mirror: window {hwnd:X} was on another virtual desktop; moved to the current one");
            return true;
        }
        Log.Warn($"mirror: window {hwnd:X} is on another virtual desktop and {(asked ? "would not move" : "DalSegno could not move it (not running, or too old)")}; not brought to the front, so this PC stays on its desktop");
        return false;
    }
}
