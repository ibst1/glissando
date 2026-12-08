using System.Drawing.Drawing2D;

namespace Glissando.Phone;

/// <summary>
/// The window showing the phone's screen. Left button = touch (press, drag, release: a tap, long press or swipe),
/// right button or Esc = Back, middle button = Home, the wheel scrolls where the pointer is, typing goes to the
/// phone's focused field. The picture keeps the phone's shape inside the window; the phone re-encodes it at the
/// window's size once a resize ends, so it is drawn 1:1.
/// </summary>
internal sealed class PhoneScreenForm : Form
{
    private readonly PhoneScreen _owner;
    private readonly object _gate = new();
    private Bitmap? _picture;
    private string? _status = "Starting...";
    private string _path = "";
    private string _wifiDirect = "";
    private readonly string _name;
    private bool _down;
    private long _lastMove;
    private Size _lastSent;

    public PhoneScreenForm(PhoneScreen owner, string phoneName, Size phoneScreen)
    {
        _owner = owner;
        _name = string.IsNullOrEmpty(phoneName) ? "Phone" : phoneName;
        Text = _name;
        BackColor = Color.Black;
        ForeColor = Color.White;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        Icon = SystemIcons.Application;
        // The phone's shape at most 85 % of the screen's height (where the pointer is).
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var ps = phoneScreen.Width > 0 && phoneScreen.Height > 0 ? phoneScreen : new Size(1080, 2340);
        int h = (int)(area.Height * 0.85);
        int w = (int)((long)h * ps.Width / ps.Height);
        if (w > area.Width * 0.85) { w = (int)(area.Width * 0.85); h = (int)((long)w * ps.Height / ps.Width); }
        ClientSize = new Size(w, h);
        Location = new Point(area.Right - Width - 24, area.Top + (area.Height - Height) / 2);
        MinimumSize = new Size(160, 200);
        ResizeEnd += (_, _) => SendSize();
        SizeChanged += (_, _) => { if (WindowState != FormWindowState.Minimized && !_resizing) SendSize(); Invalidate(); };
    }

    private bool _resizing;
    protected override void OnResizeBegin(EventArgs e) { _resizing = true; base.OnResizeBegin(e); }
    protected override void OnResizeEnd(EventArgs e) { _resizing = false; base.OnResizeEnd(e); }

    /// <summary>The area the picture may fill, in pixels.</summary>
    public Size PictureBox() => InvokeRequired ? (Size)Invoke(() => ClientSize) : ClientSize;

    private void SendSize()
    {
        var s = ClientSize;
        if (s.Width < 64 || s.Height < 64 || s == _lastSent) return;
        _lastSent = s;
        _owner.Resized(s);
    }

    // ---- from other threads ----

    public void ShowPicture(Bitmap b)
    {
        Bitmap? old;
        lock (_gate) { old = _picture; _picture = b; }
        old?.Dispose();
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(Invalidate); } catch (InvalidOperationException) { }
    }

    public void SetStatus(string? s)
    {
        _status = s;
        if (s != null) Log.Info("phone screen: " + s);
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { UpdateTitle(); Invalidate(); }); } catch (InvalidOperationException) { }
    }

    public void SetPath(string how)
    {
        _path = how;
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(UpdateTitle); } catch (InvalidOperationException) { }
    }

    public void SetWiFiDirect(string state)
    {
        _wifiDirect = state;
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { UpdateTitle(); Invalidate(); }); } catch (InvalidOperationException) { }
    }

    private void UpdateTitle() => Text = _name + (_path != "" ? $" (over {_path})" : "");

    // ---- drawing ----

    /// <summary>Where the picture is drawn: its shape, as large as fits, centred.</summary>
    private RectangleF PictureRect(Size pic)
    {
        var c = ClientSize;
        if (pic.Width <= 0 || pic.Height <= 0) return new RectangleF(0, 0, c.Width, c.Height);
        float s = Math.Min((float)c.Width / pic.Width, (float)c.Height / pic.Height);
        float w = pic.Width * s, h = pic.Height * s;
        return new RectangleF((c.Width - w) / 2, (c.Height - h) / 2, w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        lock (_gate)
        {
            if (_picture != null)
            {
                var r = PictureRect(_picture.Size);
                bool oneToOne = Math.Abs(r.Width - _picture.Width) < 1 && Math.Abs(r.Height - _picture.Height) < 1;
                g.InterpolationMode = oneToOne ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(_picture, r);
            }
        }
        var lines = new List<string>();
        if (_status != null) lines.Add(_status);
        if (_status != null && _wifiDirect != "" && _wifiDirect != "on" && _wifiDirect != "starting") lines.Add("Wi-Fi Direct: " + _wifiDirect);
        if (lines.Count > 0)
        {
            using var f = new Font((SystemFonts.MessageBoxFont ?? Font).FontFamily, 11f);
            var rect = new Rectangle(16, 16, ClientSize.Width - 32, ClientSize.Height - 32);
            using var back = new SolidBrush(Color.FromArgb(200, 0, 0, 0));
            var size = g.MeasureString(string.Join("\n\n", lines), f, rect.Width);
            g.FillRectangle(back, rect.X - 8, rect.Y - 8, size.Width + 16, size.Height + 16);
            TextRenderer.DrawText(g, string.Join("\n\n", lines), f, rect, Color.White, TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Black around the picture only: painting the whole window first makes it flicker.
        lock (_gate)
        {
            if (_picture == null) { e.Graphics.Clear(Color.Black); return; }
            var r = PictureRect(_picture.Size);
            using var region = new Region(ClientRectangle);
            region.Exclude(r);
            e.Graphics.FillRegion(Brushes.Black, region);
        }
    }

    // ---- input ----

    /// <summary>A point in the window as 0..1 over the picture, or null outside it.</summary>
    private (double x, double y)? OnPicture(Point p, bool clamp = false)
    {
        Size pic;
        lock (_gate) pic = _picture?.Size ?? Size.Empty;
        if (pic.IsEmpty) return null;
        var r = PictureRect(pic);
        double x = (p.X - r.X) / r.Width, y = (p.Y - r.Y) / r.Height;
        if (clamp) return (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
        if (x < 0 || x > 1 || y < 0 || y > 1) return null;
        return (x, y);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        switch (e.Button)
        {
            case MouseButtons.Left:
                if (OnPicture(e.Location) is { } p) { _down = true; Capture = true; _owner.Touch(0, p.x, p.y); }
                break;
            case MouseButtons.Right:
            case MouseButtons.XButton1:
                _owner.Button(1);
                break;
            case MouseButtons.Middle:
                _owner.Button(2);
                break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_down) return;
        long now = Environment.TickCount64;
        if (now - _lastMove < 12) return;
        _lastMove = now;
        if (OnPicture(e.Location, clamp: true) is { } p) _owner.Touch(1, p.x, p.y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_down) return;
        _down = false;
        Capture = false;
        if (OnPicture(e.Location, clamp: true) is { } p) _owner.Touch(2, p.x, p.y);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (OnPicture(e.Location) is { } p) _owner.Scroll(p.x, p.y, e.Delta, 0);
    }

    private const int WM_MOUSEHWHEEL = 0x020E;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEHWHEEL)
        {
            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            var pt = PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
            if (OnPicture(pt) is { } p) _owner.Scroll(p.x, p.y, 0, delta);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    // Every key is the phone's: arrows and Tab must not move focus around this (empty) window.
    protected override bool IsInputKey(Keys keyData) => true;
    protected override bool ProcessDialogKey(Keys keyData) => false;

    private static readonly HashSet<Keys> Special =
    [
        Keys.Back, Keys.Delete, Keys.Enter, Keys.Tab, Keys.Escape, Keys.Left, Keys.Right, Keys.Up, Keys.Down,
        Keys.Home, Keys.End, Keys.PageUp, Keys.PageDown,
    ];

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Alt) return;   // Alt+F4 and the window menu stay Windows'
        if (Special.Contains(e.KeyCode) || (e.Control && e.KeyCode is >= Keys.A and <= Keys.Z))
        {
            _owner.Key((ushort)e.KeyCode, e.Control, e.Shift, "");
            e.SuppressKeyPress = true;
            e.Handled = true;
        }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        // Characters as Windows made them from this PC's layout (dead keys, AltGr included).
        if (e.KeyChar >= ' ' && e.KeyChar != '\x7f') _owner.Key(0, false, false, e.KeyChar.ToString());
        e.Handled = true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) lock (_gate) { _picture?.Dispose(); _picture = null; }
        base.Dispose(disposing);
    }
}
