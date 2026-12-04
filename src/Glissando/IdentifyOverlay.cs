namespace Glissando;

/// <summary>
/// The big number Windows' Display settings shows on each screen under "Identify": one borderless box near the
/// bottom-left corner of every monitor, gone after six seconds. The numbers are the ones the Screens tab draws
/// on the tiles. Click-through and never activated, so it does not take focus from whatever is in front.
/// </summary>
internal sealed class IdentifyOverlay : Form
{
    private const int ShowMs = 6000;
    private static readonly List<IdentifyOverlay> Open = [];

    private readonly string _number;
    private readonly string _caption;

    /// <summary>Shows the numbers on this PC's screens. <paramref name="otherPc"/>: the other PC asked for it
    /// (blue, like its screens on that PC's Screens tab); otherwise dark, like this PC's tiles.</summary>
    public static void ShowAll(bool otherPc)
    {
        foreach (var o in Open.ToArray()) o.Close();
        var monitors = Glissando.Layout.MyMonitors();
        var origin = Glissando.Layout.MyVirtualScreen().Location;
        var color = otherPc ? Color.FromArgb(66, 133, 244) : Color.FromArgb(30, 32, 46);
        foreach (var m in monitors)
        {
            var b = m.Bounds;
            b.Offset(origin);
            // Sized from the monitor itself (physical pixels), so it looks the same on every screen whatever its scaling.
            int side = Math.Clamp(b.Height / 4, 120, 400);
            int margin = side / 6;
            var at = new Rectangle(b.Left + margin, b.Bottom - margin - side, side, side);
            // Created where it is shown: made off-screen and moved onto a screen with other scaling than the main one
            // (the laptop's own panel, number 1 on both PCs), it got a DPI change on the way, and the box never showed
            // there (2026-12-03).
            var overlay = new IdentifyOverlay(m.Label > 0 ? m.Label.ToString() : "?", Environment.MachineName, color, at);
            overlay.Show();
            SetWindowPos(overlay.Handle, HWND_TOPMOST, at.X, at.Y, at.Width, at.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Log.Info($"identify: screen {m.Label} (DISPLAY{m.Number}) at {b}{(otherPc ? " (asked by the other PC)" : "")}");
        }
    }

    private IdentifyOverlay(string number, string caption, Color color, Rectangle at)
    {
        _number = number;
        _caption = caption;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = color;
        AutoScaleMode = AutoScaleMode.None;
        Opacity = 0.92;
        DoubleBuffered = true;
        Bounds = at;
        Open.Add(this);
        var timer = new System.Windows.Forms.Timer { Interval = ShowMs };
        timer.Tick += (_, _) => { timer.Dispose(); Close(); };
        timer.Start();
        FormClosed += (_, _) => Open.Remove(this);
    }

    protected override bool ShowWithoutActivation => true;

    /// <summary>Its size and place are physical pixels of its own screen: a DPI change must not rescale or move it.</summary>
    protected override void WndProc(ref Message m)
    {
        const int WM_DPICHANGED = 0x02E0;
        if (m.Msg == WM_DPICHANGED) { m.Result = IntPtr.Zero; return; }
        base.WndProc(ref m);
    }

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOOLWINDOW = 0x80, WS_EX_TRANSPARENT = 0x20, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8;
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        int h = ClientSize.Height;
        using var big = new Font("Segoe UI Semibold", h * 0.5f, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", Math.Max(10, h * 0.08f), GraphicsUnit.Pixel);
        g.DrawString(_number, big, Brushes.White, new RectangleF(0, 0, ClientSize.Width, h * 0.82f), fmt);
        g.DrawString(_caption, small, Brushes.White, new RectangleF(0, h * 0.74f, ClientSize.Width, h * 0.2f), fmt);
    }
}
