using System.Runtime.InteropServices;
using System.Text;

namespace Glissando;

/// <summary>The bridge to DalSegno (the AutoHotkey window manager, github.com/ibst1/dalsegno) on this PC. DalSegno
/// owns the window menu and the window rules; Glissando owns the link between the PCs. Through here:
/// <list type="bullet">
/// <item>a mirrored window's identity -- the DalSegno rule (or program) it falls under -- is asked of DalSegno on
/// the source PC, carried to the viewer PC (MirrorIdentity) and put on the mirror's window as the property
/// "DalSegno.Identity" (a global atom), so the DalSegno there places the mirror without a title rule of its own;</item>
/// <item>DalSegno's rules travel between the PCs (DalSegnoRules): DalSegno hands its rules to Glissando with
/// WM_COPYDATA, Glissando sends them over, and the other PC's Glissando hands them to its DalSegno, which decides
/// what to take. Glissando never reads or writes DalSegno's files.</item>
/// </list>
/// DALSEGNO_CMD (to DalSegno's hidden script window): 12 = the identity of window lParam, answered with a global
/// atom holding it (0: none); 13 = send your rules to Glissando now; 14 = move window lParam to the current
/// virtual desktop, answered with 1 when it is there (Mirror.VirtualDesktop).</summary>
internal static class DalSegnoLink
{
    /// <summary>WM_COPYDATA dwData from DalSegno to Glissando: this PC's DalSegno rules for the other PC.</summary>
    public const int RulesToGlissando = 0x44530001;
    /// <summary>WM_COPYDATA dwData from Glissando to DalSegno: the other PC's DalSegno rules.</summary>
    public const int RulesFromPeer = 0x44530002;

    public const string IdentityProp = "DalSegno.Identity";
    private const int CmdIdentity = 12, CmdSendRules = 13, CmdToCurrentDesktop = 14;
    private const int WM_COPYDATA = 0x004A;
    private const uint SMTO_ABORTIFHUNG = 0x2;

    private static readonly uint WM_DALSEGNO_CMD = RegisterWindowMessage("DALSEGNO_CMD");

    /// <summary>DalSegno's hidden script window, or zero when DalSegno is not running.</summary>
    public static IntPtr FindWindow()
    {
        IntPtr h = IntPtr.Zero;
        var title = new StringBuilder(512);
        while ((h = FindWindowExW(IntPtr.Zero, h, "AutoHotkey", null)) != IntPtr.Zero)
        {
            title.Clear();
            GetWindowTextW(h, title, title.Capacity);
            var t = title.ToString();
            // "...\DalSegno.ahk - AutoHotkey v2..." or the release's DalSegno.exe; not DalSegnoPower/DalSegnoProbe
            if (t.Contains(@"\DalSegno.ahk", StringComparison.OrdinalIgnoreCase) || t.Contains(@"\DalSegno.exe", StringComparison.OrdinalIgnoreCase))
                return h;
        }
        return IntPtr.Zero;
    }

    /// <summary>The DalSegno identity of a window on this PC ("rule:&lt;alias&gt;" or "&lt;exe&gt;|&lt;class&gt;"), "" when
    /// DalSegno is not running, gives it none, or is too old to say. Never on the UI thread: DalSegno may be
    /// waiting on Glissando (a /mirror rule sends GLISSANDO_CMD) and is given half a second to answer.</summary>
    public static string IdentityOf(IntPtr hwnd)
    {
        var ds = FindWindow();
        if (ds == IntPtr.Zero || WM_DALSEGNO_CMD == 0) return "";
        if (SendMessageTimeoutW(ds, WM_DALSEGNO_CMD, (IntPtr)CmdIdentity, hwnd, SMTO_ABORTIFHUNG, 500, out var r) == IntPtr.Zero) return "";
        ushort atom = (ushort)(long)r;
        if (atom == 0) return "";
        var sb = new StringBuilder(256);
        int n = GlobalGetAtomNameW(atom, sb, sb.Capacity);
        return n > 0 ? sb.ToString(0, n) : "";
    }

    /// <summary>Ask this PC's DalSegno to move a window to the virtual desktop shown now (Windows lets no program
    /// move another program's window between desktops; DalSegno's desktop DLL can). True when DalSegno answered
    /// that the window is there; false when DalSegno is not running, is too old to know the command, or could
    /// not. Waits up to half a second.</summary>
    public static bool MoveToCurrentDesktop(IntPtr hwnd)
    {
        var ds = FindWindow();
        if (ds == IntPtr.Zero || WM_DALSEGNO_CMD == 0) return false;
        return SendMessageTimeoutW(ds, WM_DALSEGNO_CMD, (IntPtr)CmdToCurrentDesktop, hwnd, SMTO_ABORTIFHUNG, 500, out var r) != IntPtr.Zero
            && (long)r == 1;
    }

    /// <summary>Put a mirrored window's identity on the mirror's window here, for this PC's DalSegno.</summary>
    public static void SetIdentity(IntPtr mirror, string identity)
    {
        if (mirror == IntPtr.Zero || identity.Length == 0) return;
        if (identity.Length > 250) identity = identity[..250]; // an atom holds 255 characters
        ClearIdentity(mirror);
        ushort atom = GlobalAddAtomW(identity);
        if (atom != 0 && !SetPropW(mirror, IdentityProp, (IntPtr)atom)) GlobalDeleteAtom(atom);
    }

    /// <summary>Take the identity off a mirror's window (it is closing), releasing its atom.</summary>
    public static void ClearIdentity(IntPtr mirror)
    {
        if (mirror == IntPtr.Zero) return;
        var old = RemovePropW(mirror, IdentityProp);
        if (old != IntPtr.Zero) GlobalDeleteAtom((ushort)(long)old);
    }

    /// <summary>Ask this PC's DalSegno to send its rules to Glissando (posted; it answers with WM_COPYDATA).</summary>
    public static void RequestRules()
    {
        var ds = FindWindow();
        if (ds != IntPtr.Zero && WM_DALSEGNO_CMD != 0) PostMessageW(ds, WM_DALSEGNO_CMD, (IntPtr)CmdSendRules, IntPtr.Zero);
    }

    /// <summary>Hand the other PC's rules to this PC's DalSegno. False when DalSegno is not running or did not take
    /// them. Never on the UI thread (it waits up to two seconds).</summary>
    public static bool DeliverPeerRules(string text)
    {
        var ds = FindWindow();
        if (ds == IntPtr.Zero) return false;
        var bytes = Encoding.Unicode.GetBytes(text + "\0");
        var mem = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            var cds = new COPYDATASTRUCT { dwData = (IntPtr)RulesFromPeer, cbData = bytes.Length, lpData = mem };
            var pcds = Marshal.AllocHGlobal(Marshal.SizeOf<COPYDATASTRUCT>());
            try
            {
                Marshal.StructureToPtr(cds, pcds, false);
                return SendMessageTimeoutW(ds, (uint)WM_COPYDATA, IntPtr.Zero, pcds, SMTO_ABORTIFHUNG, 2000, out var r) != IntPtr.Zero && r != IntPtr.Zero;
            }
            finally { Marshal.FreeHGlobal(pcds); }
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    /// <summary>The text of a WM_COPYDATA from DalSegno with its rules (lParam of the message), or null when the
    /// message is something else.</summary>
    public static string? RulesFromCopyData(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero) return null;
        var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
        if ((long)cds.dwData != RulesToGlissando || cds.lpData == IntPtr.Zero || cds.cbData <= 0 || cds.cbData > 1 << 20) return null;
        return Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2).TrimEnd('\0');
    }

    /// <summary>Let DalSegno reach this window even if one of the two runs with UI access (UIPI).</summary>
    public static void AllowMessages(IntPtr hwnd, uint glissandoCmd)
    {
        try
        {
            ChangeWindowMessageFilterEx(hwnd, (uint)WM_COPYDATA, 1, IntPtr.Zero);
            if (glissandoCmd != 0) ChangeWindowMessageFilterEx(hwnd, glissandoCmd, 1, IntPtr.Zero);
        }
        catch (Exception ex) { Log.Warn("message filter: " + ex.Message); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetPropW(IntPtr hwnd, string name, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemovePropW(IntPtr hwnd, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern ushort GlobalAddAtomW(string name);
    [DllImport("kernel32.dll")] private static extern ushort GlobalDeleteAtom(ushort atom);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GlobalGetAtomNameW(ushort atom, StringBuilder buffer, int size);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr changeInfo);
}
