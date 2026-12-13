using System.Diagnostics;
using System.Drawing.Drawing2D;
using Windows.Devices.Bluetooth;

namespace Glissando;

/// <summary>
/// Drag the other PC's screens to where they physically stand: beside, above, below, or tucked into an
/// empty corner of this PC's desktop. They snap flush against a monitor edge; green marks every stretch
/// of edge the cursor can cross. Coordinates are this PC's pixels; the drawing is scaled to fit.
/// The left button drags a whole PC: the other PC's screens (blue) or this PC's (dark) all together. The right
/// button drags one screen: one of the other PC's on its own (only the placement; Windows there is not touched),
/// or one of this PC's, which rearranges them in Windows, as Display settings does.
/// </summary>
internal sealed class PlacementCanvas : Control
{
    public event Action? PlacementChanged;

    /// <summary>One of this PC's screens was dropped somewhere new: every monitor's new top-left (by Windows
    /// number) in this PC's pixels, for DisplayArrangement.Apply.</summary>
    public event Action<(int Number, Point TopLeft)[]>? MineArranged;

    private MonitorRect[] _mine = Glissando.Layout.MyMonitors();
    public MonitorRect[] Mine
    {
        get => _mine;
        set { _mine = value; _pending = null; Invalidate(); }
    }
    public MonitorRect[] Peer { get; set; } = [];
    public string OtherName { get; set; } = "Other PC";

    /// <summary>Screens moved on their own (see Layout); null = none.</summary>
    public Point[]? MineShift { get; set; }
    /// <summary>The user put this PC's screens back where Windows has them (JoinMyScreens) and has not saved yet:
    /// a reload after the display change must not bring the old shifts back.</summary>
    public bool MineJoined { get; set; }
    public Point[]? PeerShift { get; set; }

    /// <summary>The other PC is linked now. When it is not, its screens are the last ones it reported (or a
    /// guess), drawn faded so they do not pass for a live PC.</summary>
    public bool PeerLinked { get; set; }

    /// <summary>Screen satellites (phones, Raspberry Pis) at edges of this PC's screens: drawn as small upright boxes
    /// there, dragged to another edge or screen, removed with a right click. The list is the dialog's working copy,
    /// changed in place.</summary>
    public List<SatelliteScreen> Satellites { get; set; } = [];

    /// <summary>Whether a satellite is linked now, and its name as it gives it.</summary>
    public Func<SatelliteScreen, (bool Linked, string Name)>? SatelliteState { get; set; }

    /// <summary>What a Linux satellite says about the computer beyond it: connected, pairing open, one paired, and
    /// whether the satellite speaks of it at all (glissando-hid).</summary>
    public Func<SatelliteScreen, (bool Connected, bool Pairing, bool Paired, bool Speaks)>? BeyondState { get; set; }

    /// <summary>Pair now: the satellite opens pairing for a computer beyond it for three minutes.</summary>
    public Action<SatelliteScreen>? PairBeyond { get; set; }

    /// <summary>A satellite was added, moved or removed on the canvas.</summary>
    public event Action? SatellitesChanged;

    /// <summary>Thumbnail mode: no legend, no hint, no dragging - just the two desktops and the crossings.</summary>
    public bool Compact { get; set; }

    private Point _origin;
    public Point PeerOrigin
    {
        get => _origin;
        set { _origin = value; Invalidate(); }
    }

    private enum DragKind { None, PeerAll, PeerOne, MineOne, MineAll, Phone, Beyond }
    private Point _phoneDragCenter;   // world pixels, while a satellite is dragged
    private SatelliteScreen? _phoneDragged;
    private DragKind _drag;
    private int _dragIndex;
    private Point _grab; // grab point relative to what is dragged, in world pixels
    private Point _minePos; // where the dragged screen of mine is, in world pixels
    private (int index, Point pos)? _pending; // a screen of mine dropped and sent to Windows, until Mine updates
    private (float scale, PointF origin)? _dragView;
    private Point _dragStartWorld, _dragStartOrigin; // where a drag of all of this PC's screens began

    public PlacementCanvas()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Cursor = Cursors.SizeAll;
        BackColor = Color.FromArgb(245, 245, 247);
    }

    private Glissando.Layout Current => new(Mine, Peer, _origin, MineShift, PeerShift);

    /// <summary>My screens as drawn: the placement, with a screen being dragged (or just dropped) where it is now.</summary>
    private MonitorRect[] MineDrawn()
    {
        var world = Current.MineInWorld();
        (int index, Point pos)? moved = _drag == DragKind.MineOne ? (_dragIndex, _minePos) : _pending;
        if (moved is { } m && m.index < world.Length)
            world[m.index] = world[m.index] with { Bounds = new Rectangle(m.pos, world[m.index].Bounds.Size) };
        return world;
    }

    // World: my virtual screen at (0,0). The view fits both PCs with some air; it is frozen while
    // dragging so a snap to another side cannot make it jump under the mouse.
    private (float scale, PointF origin) View()
    {
        if (_dragView is { } frozen)
        {
            // Dragging this PC's screens moves the other PC the opposite way; draw it so the other PC stays put
            // and this PC's screens follow the mouse.
            if (_drag != DragKind.MineAll) return frozen;
            return (frozen.scale, new PointF(frozen.origin.X - (_origin.X - _dragStartOrigin.X) * frozen.scale,
                frozen.origin.Y - (_origin.Y - _dragStartOrigin.Y) * frozen.scale));
        }
        var layout = Current;
        var union = Rectangle.Union(layout.MyWorldBounds, layout.PeerBounds);
        if (union.IsEmpty) union = new Rectangle(0, 0, 1920, 1080);
        foreach (var (entry, phoneBox) in PhoneBoxes(layout.MineInWorld(), layout.PeerInMine()))
        {
            union = Rectangle.Union(union, phoneBox);
            if (entry.Beyond is { } side) union = Rectangle.Union(union, BeyondBox(phoneBox, side));
        }
        float legend = Compact ? 4 : 20, hint = Compact ? 4 : 18;
        // A little air only: 18% on every side left the screens three quarters of the width. Dragging needs no room
        // beyond them, since the view is frozen and the mouse captured while it lasts.
        float margin = (Compact ? 0.08f : 0.06f) * Math.Max(union.Width, union.Height);
        float worldW = union.Width + 2 * margin, worldH = union.Height + 2 * margin;
        float scale = Math.Min((Width - 16) / worldW, (Height - legend - hint - 8) / worldH);
        var origin = new PointF(
            Width / 2f - (union.X + union.Width / 2f) * scale,
            legend + (Height - legend - hint) / 2f - (union.Y + union.Height / 2f) * scale);
        return (scale, origin);
    }

    /// <summary>A satellite drawn as a box flush against <paramref name="edge"/> of screen <paramref name="r"/>:
    /// upright, half the screen's height, centred along its part of that edge (part <paramref name="segment"/> of
    /// <paramref name="segments"/> when several share it, and smaller to fit).</summary>
    internal static Rectangle PhoneBox(Rectangle r, Dir edge, int segment = 0, int segments = 1)
    {
        segments = Math.Max(1, segments);
        int h = Math.Max(200, r.Height / 2), w = h * 46 / 100;
        if (edge is Dir.Up or Dir.Down) { w = Math.Max(120, r.Width / 5); h = w * 2; }
        if (edge is Dir.Left or Dir.Right && segments > 1) { h = Math.Min(h, r.Height * 8 / (10 * segments)); w = h * 46 / 100; }
        if (edge is Dir.Up or Dir.Down && segments > 1) { w = Math.Min(w, r.Width * 8 / (10 * segments)); h = w * 2; }
        int cy = r.Y + (int)((long)r.Height * (2 * segment + 1) / (2 * segments));
        int cx = r.X + (int)((long)r.Width * (2 * segment + 1) / (2 * segments));
        return edge switch
        {
            Dir.Right => new Rectangle(r.Right + h / 20, cy - h / 2, w, h),
            Dir.Left => new Rectangle(r.X - w - h / 20, cy - h / 2, w, h),
            Dir.Up => new Rectangle(cx - w / 2, r.Y - h - w / 10, w, h),
            _ => new Rectangle(cx - w / 2, r.Bottom + w / 10, w, h),
        };
    }

    /// <summary>Which of my screens the phone sits at: the chosen one, or (any screen) the outermost on that side.</summary>
    private static int PhoneScreen(MonitorRect[] mine, Dir edge, int monitor)
    {
        if (mine.Length == 0) return -1;
        int i = Array.FindIndex(mine, m => m.Number == monitor);
        if (i >= 0) return i;
        var best = edge switch
        {
            Dir.Right => mine.MaxBy(m => m.Bounds.Right),
            Dir.Left => mine.MinBy(m => m.Bounds.Left),
            Dir.Up => mine.MinBy(m => m.Bounds.Top),
            _ => mine.MaxBy(m => m.Bounds.Bottom),
        };
        return Array.IndexOf(mine, best);
    }

    /// <summary>The free edge of my screens nearest to a point (world pixels): where a dropped phone goes. An edge
    /// another of my screens continues past is not free, nor one the other PC's screens (<paramref name="taken"/>)
    /// stand against; only if every edge is taken that way may the phone share one with the other PC.</summary>
    internal static (Dir Edge, int Number)? NearestFreeEdge(MonitorRect[] mine, Point p, MonitorRect[]? taken = null)
        => Nearest(mine, p, taken ?? []) is { } n ? (n.Edge, n.Number) : Nearest(mine, p, []) is { } any ? (any.Edge, any.Number) : null;

    /// <summary>Where a phone or Pi dropped at a point goes: the nearest free edge of this PC's screens or of the other
    /// PC's (an edge where the two PCs meet is neither's).</summary>
    internal static (Dir Edge, int Number, bool OnPeer)? NearestPhonePlace(MonitorRect[] mine, MonitorRect[] peer, Point p)
    {
        var known = peer.Where(m => m.Number != 0).ToArray();   // "size unknown" stands in for a PC not heard from
        var a = Nearest(mine, p, peer);
        var b = known.Length > 0 ? Nearest(known, p, mine) : null;
        if (a is { } x && (b is not { } y0 || x.Distance <= y0.Distance)) return (x.Edge, x.Number, false);
        if (b is { } y) return (y.Edge, y.Number, true);
        return NearestFreeEdge(mine, p) is { } f ? (f.Edge, f.Number, false) : null;
    }

    private static (Dir Edge, int Number, double Distance)? Nearest(MonitorRect[] mine, Point p, MonitorRect[] taken)
    {
        (Dir, int, double)? best = null;
        double bestD = double.MaxValue;
        foreach (var m in mine)
        {
            var r = m.Bounds;
            foreach (Dir d in Enum.GetValues<Dir>())
            {
                var mid = d switch
                {
                    Dir.Right => new Point(r.Right, r.Y + r.Height / 2),
                    Dir.Left => new Point(r.X - 1, r.Y + r.Height / 2),
                    Dir.Up => new Point(r.X + r.Width / 2, r.Y - 1),
                    _ => new Point(r.X + r.Width / 2, r.Bottom),
                };
                if (mine.Any(o => o.Bounds.Contains(mid))) continue;
                if (taken.Any(o => o.Bounds.Contains(mid))) continue;
                double dist = Math.Sqrt(Math.Pow(p.X - mid.X, 2) + Math.Pow(p.Y - mid.Y, 2));
                if (dist < bestD) { bestD = dist; best = (d, m.Number, dist); }
            }
        }
        return best;
    }

    /// <summary>Where a newly added phone goes: the free edge on the far side of my screens from the other PC's
    /// (to the right when there are none of them).</summary>
    internal static (Dir Edge, int Number)? FirstPhonePlace(MonitorRect[] mine, MonitorRect[] peer)
    {
        if (mine.Length == 0) return null;
        var me = Glissando.Layout.Union(mine);
        var c = new Point(me.X + me.Width / 2, me.Y + me.Height / 2);
        int dx = 1, dy = 0;
        if (peer.Length > 0)
        {
            var other = Glissando.Layout.Union(peer);
            dx = c.X - (other.X + other.Width / 2);
            dy = c.Y - (other.Y + other.Height / 2);
            if (dx == 0 && dy == 0) dx = 1;
        }
        // Far beyond my screens in that direction, so the nearest free edge is the one facing it.
        double len = Math.Sqrt((double)dx * dx + (double)dy * dy), far = 4.0 * Math.Max(me.Width, me.Height);
        var target = new Point(c.X + (int)(dx / len * far), c.Y + (int)(dy / len * far));
        return NearestFreeEdge(mine, target, peer);
    }

    /// <summary>The computer beyond a satellite (reached by it over Bluetooth) drawn as a box the satellite's size,
    /// flush against <paramref name="side"/> of the satellite's box.</summary>
    internal static Rectangle BeyondBox(Rectangle sat, Dir side)
    {
        int gap = Math.Max(sat.Width, sat.Height) / 20;
        return side switch
        {
            Dir.Right => new Rectangle(sat.Right + gap, sat.Y, sat.Width, sat.Height),
            Dir.Left => new Rectangle(sat.X - gap - sat.Width, sat.Y, sat.Width, sat.Height),
            Dir.Up => new Rectangle(sat.X, sat.Y - gap - sat.Height, sat.Width, sat.Height),
            _ => new Rectangle(sat.X, sat.Bottom + gap, sat.Width, sat.Height),
        };
    }

    /// <summary>The side of a satellite's box toward this PC (or the other PC), where nothing else can stand.</summary>
    private static Dir TowardPc(SatelliteScreen e) => e.Edge switch { Dir.Left => Dir.Right, Dir.Right => Dir.Left, Dir.Up => Dir.Down, _ => Dir.Up };

    /// <summary>The side of a satellite's box nearest to a point, never the side toward the PC.</summary>
    private static Dir SideToward(SatelliteScreen e, Rectangle sat, Point p)
    {
        int dx = p.X - (sat.X + sat.Width / 2), dy = p.Y - (sat.Y + sat.Height / 2);
        Dir horizontal = dx >= 0 ? Dir.Right : Dir.Left, vertical = dy >= 0 ? Dir.Down : Dir.Up;
        // Compare in units of the box, so a tall box does not favour left and right.
        bool wide = Math.Abs(dx) * sat.Height >= Math.Abs(dy) * sat.Width;
        Dir first = wide ? horizontal : vertical, second = wide ? vertical : horizontal;
        return first != TowardPc(e) ? first : second;
    }

    private SatelliteScreen? _beyondDragged;

    /// <summary>Puts one more satellite on the canvas (Add phone or Pi on the Screens tab): at the far side from the
    /// other PC, beside any already there.</summary>
    public void AddPhone()
    {
        var layout = Current;
        var place = FirstPhonePlace(layout.MineInWorld(), layout.PeerInMine()) ?? (Dir.Right, 0);
        Satellites.Add(new SatelliteScreen { Edge = place.Edge, Monitor = place.Number });
        SatellitesChanged?.Invoke();
        Invalidate();
    }

    public void RemovePhone(SatelliteScreen e)
    {
        Satellites.Remove(e);
        SatellitesChanged?.Invoke();
        Invalidate();
    }

    /// <summary>Each satellite's part of the edge it shares with others at the same edge of the same screen.</summary>
    internal static (int Segment, int Segments) SegmentOf(IReadOnlyList<SatelliteScreen> all, SatelliteScreen e)
    {
        var same = all.Where(o => o.Edge == e.Edge && o.Monitor == e.Monitor && o.OnPeer == e.OnPeer).ToList();
        return (Math.Max(0, same.IndexOf(e)), Math.Max(1, same.Count));
    }

    /// <summary>The screen (world pixels) a satellite lies at: one of mine, or one of the other PC's.</summary>
    private static Rectangle? Anchor(SatelliteScreen e, MonitorRect[] mine, MonitorRect[] peer)
    {
        if (e.OnPeer)
        {
            int j = Array.FindIndex(peer, m => m.Number == e.Monitor);
            return j >= 0 ? peer[j].Bounds : null;
        }
        int i = PhoneScreen(mine, e.Edge, e.Monitor);
        return i >= 0 ? mine[i].Bounds : null;
    }

    /// <summary>The satellites' boxes in world pixels as drawn now (one dragged where the mouse is).</summary>
    private List<(SatelliteScreen Entry, Rectangle Box)> PhoneBoxes(MonitorRect[] mineDrawn, MonitorRect[] peerDrawn)
    {
        var boxes = new List<(SatelliteScreen, Rectangle)>();
        foreach (var e in Satellites)
        {
            if (Anchor(e, mineDrawn, peerDrawn) is not { } anchor) continue;
            var (seg, segs) = SegmentOf(Satellites, e);
            var box = PhoneBox(anchor, e.Edge, seg, segs);
            if (_drag == DragKind.Phone && e == _phoneDragged)
                box.Location = new Point(_phoneDragCenter.X - box.Width / 2, _phoneDragCenter.Y - box.Height / 2);
            boxes.Add((e, box));
        }
        return boxes;
    }

    private static RectangleF ToCanvas(Rectangle world, float scale, PointF origin)
        => new(origin.X + world.X * scale, origin.Y + world.Y * scale, world.Width * scale, world.Height * scale);

    private static Point ToWorld(Point canvas, float scale, PointF origin)
        => new((int)Math.Round((canvas.X - origin.X) / scale), (int)Math.Round((canvas.Y - origin.Y) / scale));

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var (scale, origin) = View();
        var layout = Current;
        var mineDrawn = MineDrawn();
        bool mineMoved = _drag == DragKind.MineOne || _pending != null;

        using var mineBrush = new SolidBrush(Color.FromArgb(30, 32, 46));
        bool offline = !Compact && !PeerLinked;
        using var peerBrush = new SolidBrush(offline ? Color.FromArgb(150, 175, 215) : Color.FromArgb(66, 133, 244));
        using var white = new SolidBrush(Color.White);
        using var font = new Font(Font.FontFamily, 9f);
        using var small = new Font(Font.FontFamily, 7.5f);
        using var numberFont = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        using var outline = new Pen(Color.FromArgb(120, 120, 130)) { DashStyle = DashStyle.Dash };
        using var tileBorder = new Pen(Color.FromArgb(245, 245, 247), 1.5f);
        var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        // Dashed outline of each PC's desktop (left out where its screens stand apart), then the monitors as tiles.
        var mineBox = ToCanvas(Glissando.Layout.Union(mineDrawn), scale, origin);
        var peerBox = ToCanvas(layout.PeerBounds, scale, origin);
        if (!(MineShift?.Any(p => p != Point.Empty) ?? false))
            g.DrawRectangle(outline, mineBox.X, mineBox.Y, mineBox.Width, mineBox.Height);
        if (!(PeerShift?.Any(p => p != Point.Empty) ?? false))
            g.DrawRectangle(outline, peerBox.X, peerBox.Y, peerBox.Width, peerBox.Height);

        DrawTiles(g, mineDrawn, mineBrush, tileBorder, white, numberFont, font, scale, origin, fmt,
            single: $"This PC\n{layout.MyBounds.Width} x {layout.MyBounds.Height}");
        DrawTiles(g, layout.PeerInMine(), peerBrush, tileBorder, white, numberFont, font, scale, origin, fmt,
            single: offline ? $"{OtherName}\nnot connected"
                : Peer.Length == 1 && Peer[0].Number == 0 ? $"{OtherName}\n(size unknown)" : $"{OtherName}\n{layout.PeerBounds.Width} x {layout.PeerBounds.Height}");

        // Every stretch of edge the cursor can cross (not while this PC's own screens are being rearranged:
        // the crossings follow once Windows has them).
        using var reachable = new Pen(Color.FromArgb(76, 175, 80), 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (!mineMoved)
            foreach (var s in layout.CrossingSegments())
            {
                float f = (s.Side is Dir.Left or Dir.Right ? origin.X : origin.Y) + s.Fixed * scale;
                float a = (s.Side is Dir.Left or Dir.Right ? origin.Y : origin.X) + s.From * scale;
                float b = (s.Side is Dir.Left or Dir.Right ? origin.Y : origin.X) + s.To * scale;
                if (s.Side is Dir.Left or Dir.Right) g.DrawLine(reachable, f, a, f, b);
                else g.DrawLine(reachable, a, f, b, f);
            }

        foreach (var (entry, pw) in PhoneBoxes(mineDrawn, layout.PeerInMine()))
        {
            var (phoneLinked, liveName) = SatelliteState?.Invoke(entry) ?? (false, "");
            string phoneName = liveName != "" ? liveName : entry.Name != "" ? entry.Name : entry.Id == "" ? "Phone or Pi\n(not found yet)" : "Satellite";
            var box = ToCanvas(pw, scale, origin);
            float radius = Math.Max(3, box.Width / 6);
            using var path = new GraphicsPath();
            path.AddArc(box.X, box.Y, radius * 2, radius * 2, 180, 90);
            path.AddArc(box.Right - radius * 2, box.Y, radius * 2, radius * 2, 270, 90);
            path.AddArc(box.Right - radius * 2, box.Bottom - radius * 2, radius * 2, radius * 2, 0, 90);
            path.AddArc(box.X, box.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
            path.CloseFigure();
            using var phoneFill = new SolidBrush(phoneLinked ? Color.FromArgb(124, 77, 255) : Color.FromArgb(190, 175, 230));
            g.FillPath(phoneFill, path);
            if (!phoneLinked) g.DrawPath(outline, path);
            if (box.Width > 24 && box.Height > 30)
                g.DrawString(phoneLinked || entry.Id == "" ? phoneName : phoneName + "\nnot connected", small, white, box, fmt);
            if (entry.Beyond is { } beyondSide)
            {
                var bw = BeyondBox(pw, beyondSide);
                if (_drag == DragKind.Beyond && entry == _beyondDragged)
                    bw = BeyondBox(pw, SideToward(entry, pw, _phoneDragCenter));
                var bb = ToCanvas(bw, scale, origin);
                var st = BeyondState?.Invoke(entry) ?? (false, false, false, false);
                bool beyondUp = phoneLinked && st.Connected;
                using var beyondFill = new SolidBrush(beyondUp ? Color.FromArgb(0, 150, 136) : Color.FromArgb(160, 215, 208));
                g.FillRectangle(beyondFill, bb);
                if (!beyondUp) g.DrawRectangle(outline, bb.X, bb.Y, bb.Width, bb.Height);
                string label = "Bluetooth\ncomputer\n" + (!phoneLinked ? "" : st.Pairing ? "pair it now" : beyondUp ? "" : st.Paired ? "not connected" : st.Speaks ? "not paired" : "");
                if (bb.Width > 24 && bb.Height > 30) g.DrawString(label.TrimEnd('\n'), small, white, bb, fmt);
                // The edge between them, green when the pointer can cross it.
                if (beyondUp)
                {
                    var sb = ToCanvas(pw, scale, origin);
                    switch (beyondSide)
                    {
                        case Dir.Right: g.DrawLine(reachable, sb.Right, sb.Y, sb.Right, sb.Bottom); break;
                        case Dir.Left: g.DrawLine(reachable, sb.X, sb.Y, sb.X, sb.Bottom); break;
                        case Dir.Up: g.DrawLine(reachable, sb.X, sb.Y, sb.Right, sb.Y); break;
                        default: g.DrawLine(reachable, sb.X, sb.Bottom, sb.Right, sb.Bottom); break;
                    }
                }
            }
            // The edge (or its part) the pointer crosses to it, in green like the others.
            if (!(_drag == DragKind.Phone && entry == _phoneDragged) && Anchor(entry, mineDrawn, layout.PeerInMine()) is { } anchor)
            {
                var r = ToCanvas(anchor, scale, origin);
                var (seg, segs) = SegmentOf(Satellites, entry);
                float y0 = r.Y + r.Height * seg / segs, y1 = r.Y + r.Height * (seg + 1) / segs;
                float x0 = r.X + r.Width * seg / segs, x1 = r.X + r.Width * (seg + 1) / segs;
                switch (entry.Edge)
                {
                    case Dir.Right: g.DrawLine(reachable, r.Right, y0, r.Right, y1); break;
                    case Dir.Left: g.DrawLine(reachable, r.X, y0, r.X, y1); break;
                    case Dir.Up: g.DrawLine(reachable, x0, r.Y, x1, r.Y); break;
                    default: g.DrawLine(reachable, x0, r.Bottom, x1, r.Bottom); break;
                }
            }
        }

        if (Compact) return;

        // Legend in the top corners and the hint at the bottom.
        using var legendMine = new SolidBrush(Color.FromArgb(60, 62, 76));
        using var legendPeer = new SolidBrush(Color.FromArgb(40, 90, 190));
        using var gray = new SolidBrush(Color.FromArgb(110, 110, 120));
        var left = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        var right = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        // Each line shrinks to fit the canvas (the dialog may be narrow, the scaling large), and is cut short
        // with "..." only if even the smallest size does not fit.
        string mineText = Mine.Length == 1 ? $"This PC: {layout.MyBounds.Width} x {layout.MyBounds.Height}" : $"This PC: {Mine.Length} screens";
        float mineW = FitString(g, mineText, small, legendMine, new RectangleF(6, 2, Width / 2f - 10, 16), left);
        string peerText = offline ? $"{OtherName}: not connected"
            : Peer.Length == 1 && Peer[0].Number == 0 ? $"{OtherName}: size unknown"
            : Peer.Length == 1 ? $"{OtherName}: {layout.PeerBounds.Width} x {layout.PeerBounds.Height}"
            : $"{OtherName}: {Peer.Length} screens";
        FitString(g, peerText, small, legendPeer, new RectangleF(6 + mineW + 12, 2, Width - mineW - 30, 16), right);
        string hint = _pending != null ? "Moving this PC's screen in Windows..."
            : "Left: drag a whole PC. Right: one screen. Green: the cursor crosses.";
        FitString(g, hint, small, gray, new RectangleF(4, Height - 18, Width - 8, 16), fmt);
    }

    /// <summary>Draws one line in the box, in a smaller font if it would not fit; returns the width it took.</summary>
    private static float FitString(Graphics g, string text, Font font, Brush brush, RectangleF box, StringFormat fmt)
    {
        var f = font;
        try
        {
            while (g.MeasureString(text, f).Width > box.Width && f.Size > 6f)
            {
                var smaller = new Font(f.FontFamily, f.Size - 0.5f);
                if (!ReferenceEquals(f, font)) f.Dispose();
                f = smaller;
            }
            using var cut = (StringFormat)fmt.Clone();
            cut.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(text, f, brush, box, cut);
            return Math.Min(box.Width, g.MeasureString(text, f).Width);
        }
        finally
        {
            if (!ReferenceEquals(f, font)) f.Dispose();
        }
    }

    private static void DrawTiles(Graphics g, MonitorRect[] tiles, Brush fill, Pen border, Brush text,
        Font numberFont, Font font, float scale, PointF origin, StringFormat fmt, string single)
    {
        foreach (var m in tiles)
        {
            var world = m.Bounds;
            int number = m.Label;
            var tile = ToCanvas(world, scale, origin);
            g.FillRectangle(fill, tile);
            g.DrawRectangle(border, tile.X, tile.Y, tile.Width, tile.Height);
            // A lone screen gets its description when there is room for it, with its number above when there is
            // room for that too; otherwise, like every other tile, just the number (what Identify shows).
            if (tiles.Length == 1 && tile.Width >= 90 && tile.Height >= 34)
            {
                g.DrawString(number > 0 && tile.Height >= 56 ? $"{number}\n{single}" : single, font, text, tile, fmt);
            }
            else if (number > 0 && tile.Width > 18 && tile.Height > 18)
            {
                g.DrawString(number.ToString(), numberFont, text, tile, fmt); // same numbers as Windows Display settings
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (Compact || e.Button is not (MouseButtons.Left or MouseButtons.Right) || _pending != null) return;
        bool one = e.Button == MouseButtons.Right;
        var (scale, origin) = View();
        var w = ToWorld(e.Location, scale, origin);
        var layout = Current;
        var peerWorld = layout.PeerInMine();
        var mineWorld = layout.MineInWorld();
        int peerHit = Array.FindIndex(peerWorld, m => m.Bounds.Contains(w));
        int mineHit = Array.FindIndex(mineWorld, m => m.Bounds.Contains(w));
        _dragView = (scale, origin);
        Capture = true;
        if (PhoneBoxes(mineWorld, peerWorld).FirstOrDefault(b => b.Entry.Beyond is { } bs && BeyondBox(b.Box, bs).Contains(w)) is { Entry: not null } beyondHit)
        {
            var be = beyondHit.Entry;
            if (one)
            {
                // Right click on the computer beyond a satellite: pair one now, the pointer kind, or remove it.
                _dragView = null;
                Capture = false;
                var menu = new ContextMenuStrip();
                bool linked = SatelliteState?.Invoke(be).Linked ?? false;
                var pair = menu.Items.Add("Pair now: open its Bluetooth settings within 3 minutes and pick the satellite", null, (_, _) => PairBeyond?.Invoke(be));
                pair.Enabled = linked && PairBeyond != null;
                var plain = new ToolStripMenuItem("Plain mouse pointer (if the pointer does not move there; then pair again)") { Checked = be.BeyondPlainPointer };
                plain.Click += (_, _) => { be.BeyondPlainPointer = !be.BeyondPlainPointer; SatellitesChanged?.Invoke(); Invalidate(); };
                menu.Items.Add(plain);
                menu.Items.Add("Remove the Bluetooth computer", null, (_, _) => { be.Beyond = null; SatellitesChanged?.Invoke(); Invalidate(); });
                menu.Show(this, e.Location);
                return;
            }
            _drag = DragKind.Beyond;
            _beyondDragged = be;
            _phoneDragCenter = w;
            Invalidate();
            return;
        }
        if (PhoneBoxes(mineWorld, peerWorld).FirstOrDefault(b => b.Box.Contains(w)) is { Entry: not null } hit)
        {
            if (one)
            {
                // Right click on a satellite: the menu to remove it.
                _dragView = null;
                Capture = false;
                var (_, liveName) = SatelliteState?.Invoke(hit.Entry) ?? (false, "");
                string name = liveName != "" ? liveName : hit.Entry.Name != "" ? hit.Entry.Name : "this phone or Pi";
                var menu = new ContextMenuStrip();
                if (hit.Entry.Beyond == null)
                    menu.Items.Add("Add a computer beyond it over Bluetooth (Chromebook, Mac, tablet; needs glissando-hid)", null, (_, _) =>
                    {
                        hit.Entry.Beyond = hit.Entry.Edge;     // further the same way
                        SatellitesChanged?.Invoke();
                        Invalidate();
                    });
                menu.Items.Add($"Remove {name}", null, (_, _) => RemovePhone(hit.Entry));
                menu.Show(this, e.Location);
                return;
            }
            _drag = DragKind.Phone;
            _phoneDragged = hit.Entry;
            _phoneDragCenter = w;
            Invalidate();
            return;
        }
        if (one && peerHit >= 0 && Peer.Length > 1)
        {
            _drag = DragKind.PeerOne;
            _dragIndex = peerHit;
            _grab = new Point(w.X - peerWorld[peerHit].Bounds.X, w.Y - peerWorld[peerHit].Bounds.Y);
        }
        else if (one && peerHit < 0 && mineHit >= 0 && Mine.Length > 1)
        {
            // Arranging this PC's screens in Windows: draw and snap them where Windows has them. A screen still
            // shown moved on its own (by the other PC) put a 693 px gap between 9 and 1 that no drag could close,
            // and screen 4 was lined up with the drawing and landed 693 px off in Windows (2026-10-30).
            if (MineShift != null)
            {
                JoinMyScreens();
                layout = Current;
                peerWorld = layout.PeerInMine();
                mineWorld = layout.MineInWorld();
            }
            _drag = DragKind.MineOne;
            _dragIndex = mineHit;
            _minePos = mineWorld[mineHit].Bounds.Location;
            _grab = new Point(w.X - _minePos.X, w.Y - _minePos.Y);
            return; // nothing moves until the mouse does
        }
        else if (one)
        {
            EndDrag(); // a single screen that cannot move on its own
            return;
        }
        else if (peerHit < 0 && mineHit >= 0 && Peer.Length > 0)
        {
            _drag = DragKind.MineAll;
            _dragStartWorld = w;
            _dragStartOrigin = _origin;
            return; // nothing moves until the mouse does
        }
        else if (Peer.Length > 0)
        {
            var peerBox = layout.PeerBounds;
            _drag = DragKind.PeerAll;
            _grab = peerBox.Contains(w)
                ? new Point(w.X - _origin.X, w.Y - _origin.Y)
                : new Point(peerBox.X - _origin.X + peerBox.Width / 2, peerBox.Y - _origin.Y + peerBox.Height / 2);
        }
        else
        {
            EndDrag();
            return;
        }
        Drag(e.Location);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != DragKind.None) Drag(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag == DragKind.Beyond)
        {
            if (_beyondDragged is { } be && PhoneBoxes(Current.MineInWorld(), Current.PeerInMine()).FirstOrDefault(b => b.Entry == be) is { Entry: not null } sat)
            {
                var side = SideToward(be, sat.Box, _phoneDragCenter);
                if (side != be.Beyond) { be.Beyond = side; SatellitesChanged?.Invoke(); }
            }
            _beyondDragged = null;
            EndDrag();
            return;
        }
        if (_drag == DragKind.Phone)
        {
            if (_phoneDragged is { } moved && NearestPhonePlace(Current.MineInWorld(), Current.PeerInMine(), _phoneDragCenter) is { } place)
            {
                // Dropped at an edge others already share: it goes among them by where it was dropped along it.
                Satellites.Remove(moved);
                moved.Edge = place.Edge;
                moved.Monitor = place.Number;
                moved.OnPeer = place.OnPeer;
                int at = Satellites.Count;
                var mine = Current.MineInWorld();
                var peer = Current.PeerInMine();
                for (int k = 0; k < Satellites.Count; k++)
                {
                    var o = Satellites[k];
                    if (o.Edge != moved.Edge || o.Monitor != moved.Monitor || o.OnPeer != moved.OnPeer) continue;
                    if (Anchor(o, mine, peer) is not { } oa) continue;
                    var (seg, segs) = SegmentOf(Satellites, o);
                    var ob = PhoneBox(oa, o.Edge, seg, segs);
                    bool before = o.Edge is Dir.Left or Dir.Right ? _phoneDragCenter.Y < ob.Y + ob.Height / 2 : _phoneDragCenter.X < ob.X + ob.Width / 2;
                    if (before) { at = k; break; }
                }
                Satellites.Insert(at, moved);
                SatellitesChanged?.Invoke();
            }
            _phoneDragged = null;
            EndDrag();
            return;
        }
        if (_drag == DragKind.MineOne)
        {
            var layout = Current;
            var world = layout.MineInWorld();
            if (_dragIndex < world.Length && _minePos != world[_dragIndex].Bounds.Location)
            {
                // Windows takes real positions: the dropped one less its shift (if the other PC moved it), the rest as they are.
                var shift = layout.MyShiftAt(_dragIndex);
                var moves = Mine.Select((m, i) => (m.Number, i == _dragIndex ? new Point(_minePos.X - shift.X, _minePos.Y - shift.Y) : m.Bounds.Location)).ToArray();
                _pending = (_dragIndex, _minePos);
                EndDrag();
                MineArranged?.Invoke(moves);
                return;
            }
        }
        EndDrag();
    }

    /// <summary>Windows did not take the new arrangement: draw this PC's screens where they are.</summary>
    public void CancelArrangement()
    {
        _pending = null;
        Invalidate();
    }

    private void EndDrag()
    {
        _drag = DragKind.None;
        _dragView = null;
        Capture = false;
        Invalidate();
    }

    private void Drag(Point canvasPoint)
    {
        var (scale, origin) = _dragView ?? View();
        var w = ToWorld(canvasPoint, scale, origin);
        if (_drag is DragKind.Phone or DragKind.Beyond) { _phoneDragCenter = w; Invalidate(); return; }
        var proposed = new Point(w.X - _grab.X, w.Y - _grab.Y);
        // Align edges when they are within about eight canvas pixels of each other.
        int tolerance = (int)Math.Max(16, 8 / scale);
        var layout = Current;
        switch (_drag)
        {
            case DragKind.PeerAll:
            {
                var snapped = Glissando.Layout.Snap(layout.MineInWorld(), Glissando.Layout.Shift(Peer, PeerShift), proposed, 64, tolerance);
                if (snapped == _origin) return;
                _origin = snapped;
                break;
            }
            case DragKind.MineAll:
            {
                // This PC's screens follow the mouse, which is the other PC moving the opposite way.
                var moved = new Point(_dragStartOrigin.X - (w.X - _dragStartWorld.X), _dragStartOrigin.Y - (w.Y - _dragStartWorld.Y));
                var snapped = Glissando.Layout.Snap(layout.MineInWorld(), Glissando.Layout.Shift(Peer, PeerShift), moved, 64, tolerance);
                if (snapped == _origin) return;
                _origin = snapped;
                break;
            }
            case DragKind.PeerOne:
            {
                // Flush against one of this PC's screens or another of its own, overlapping none.
                var peerWorld = layout.PeerInMine();
                var others = layout.MineInWorld().Select(m => m.Bounds)
                    .Concat(peerWorld.Where((_, i) => i != _dragIndex).Select(m => m.Bounds)).ToArray();
                if (Glissando.Layout.SnapRect(peerWorld[_dragIndex].Bounds.Size, others, others, proposed, tolerance) is not Point at
                    || at == peerWorld[_dragIndex].Bounds.Location) return;
                var shifts = Enumerable.Range(0, Peer.Length).Select(layout.PeerShiftAt).ToArray();
                var real = Peer[_dragIndex].Bounds.Location;
                shifts[_dragIndex] = new Point(at.X - real.X - _origin.X, at.Y - real.Y - _origin.Y);
                PeerShift = shifts.Any(p => p != Point.Empty) ? shifts : null;
                break;
            }
            case DragKind.MineOne:
            {
                // Flush against another of this PC's screens, as Windows wants them: where they really are, not where
                // the placement draws them. A screen of mine the other PC moved on its own is drawn beside its real
                // place; snapping to the drawing put screen 9 on top of the real screen 1, and Windows pushed it back
                // out (2026-10-30). Snap in real pixels, then draw the dropped screen with its own shift again.
                var shift = layout.MyShiftAt(_dragIndex);
                var others = Mine.Where((_, i) => i != _dragIndex).Select(m => m.Bounds).ToArray();
                var proposedReal = new Point(proposed.X - shift.X, proposed.Y - shift.Y);
                if (Glissando.Layout.SnapRect(Mine[_dragIndex].Bounds.Size, others, others, proposedReal, tolerance) is not Point real) return;
                var at = new Point(real.X + shift.X, real.Y + shift.Y);
                if (at == _minePos) return;
                _minePos = at;
                Invalidate();
                return; // nothing is placed until Windows has it
            }
            default:
                return;
        }
        Invalidate();
        PlacementChanged?.Invoke();
    }

    /// <summary>The other PC's screens back together as its Windows arranges them, where its first screen stands now.</summary>
    public void JoinPeerScreens()
    {
        if (PeerShift == null) return;
        var layout = Current;
        var keep = layout.PeerShiftAt(0);
        PeerShift = null;
        _origin = Glissando.Layout.Snap(layout.MineInWorld(), Peer, new Point(_origin.X + keep.X, _origin.Y + keep.Y));
        Invalidate();
        PlacementChanged?.Invoke();
    }

    /// <summary>This PC's screens drawn where Windows has them again. A shift of one of them, made on the other PC,
    /// can outlive its desk: screen 1 stood 693 px from where it really is at the clinic office, carried from the
    /// lab, and nothing on this PC could take it away (2026-10-30). The other PC stays where it stands.</summary>
    public void JoinMyScreens()
    {
        if (MineShift == null) return;
        MineShift = null;
        MineJoined = true;
        _origin = Glissando.Layout.Snap(Mine, Glissando.Layout.Shift(Peer, PeerShift), _origin);
        Invalidate();
        PlacementChanged?.Invoke();
    }
}

internal sealed class SettingsForm : Form
{
    public event Action<Settings>? Saved;

    /// <summary>Identify was clicked: ask the other PC to show its numbers too. Returns null when it could, else why not.</summary>
    public event Func<string?>? IdentifyRequested;

    private readonly Settings _s;
    private readonly bool _firstRun;
    private readonly string _peerName;
    private readonly TextBox _pass = new() { Width = 300 };
    private readonly Label _passWarning = new() { AutoSize = true, MaximumSize = new Size(460, 0), ForeColor = Color.Firebrick, Margin = new Padding(0, 0, 0, 4) };
    private string _originalPass = "";
    private readonly PlacementCanvas _canvas = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _peerX = new() { Minimum = -30000, Maximum = 30000, Width = 80 };
    private readonly NumericUpDown _peerY = new() { Minimum = -30000, Maximum = 30000, Width = 80 };
    private readonly CheckBox _capture = new(), _clip = new(), _autostart = new(), _hideCursor = new(), _keysFollow = new(), _hideMirror = new(), _udpMirror = new(), _networkAtWork = new(), _powerSave = new(), _wormholes = new(), _autoUpdate = new(), _offerAsScreen = new();
    private readonly Button _frameColor = new() { AutoSize = false, Size = new Size(36, 20), FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 2, 6, 0) };
    private readonly ComboBox _ble = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly Label _btInfo = new() { AutoSize = true, MaximumSize = new Size(460, 0) };
    private readonly Label _setupNow = new() { AutoSize = true, MaximumSize = new Size(460, 0) };
    private readonly FlowLayoutPanel _gallery = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, MaximumSize = new Size(TextWidth + 40, 250), AutoScroll = true, Margin = new Padding(0, 2, 0, 0) };
    private string? _selectedSetup;
    private readonly FlowLayoutPanel _galleryOther = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, MaximumSize = new Size(TextWidth + 40, 0), Margin = new Padding(0, 2, 0, 0) };
    private readonly Label _matchHeader = Header("Matching desks - the same screens on both PCs");
    private readonly Label _otherHeader = Header("Other desks");
    private readonly Button _useDesk = new() { Text = "Use its placement", AutoSize = true, Margin = new Padding(18, 0, 0, 0) };
    private readonly TextBox _deskName = new() { Width = 150 };
    private readonly ToolTip _tips = new();
    private readonly Label _deskStatus = new() { AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 4, 0, 0) };
    // The placement as it stood when the dialog opened, or as Glissando itself last set it while the dialog was
    // open (Reload): anything else on the canvas at Save is the user's edit, and only that gets a new timestamp.
    private Point _originalOrigin;
    private string _originalShifts = "";
    private bool _syncing;
    private readonly Button _join = new() { Text = "Join its screens", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
    private readonly Button _phoneButton = new() { AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
    private readonly Button _joinMine = new() { Text = "Join this PC's screens", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
    private readonly Label _identifyNote = new() { AutoSize = true, MaximumSize = new Size(TextWidth - 90, 0), ForeColor = SystemColors.GrayText, Padding = new Padding(6, 0, 0, 0) };

    // Text width for wrapped option labels and notes: the tab page minus padding, at 100 % scaling (the
    // form's Dpi auto-scaling scales it along with everything else).
    private const int TextWidth = 440;

    public SettingsForm(Settings working, bool firstRun, string peerName)
    {
        _s = working;
        _firstRun = firstRun;
        _peerName = peerName;
        var initial = Glissando.Layout.FromSettings(working);
        _originalOrigin = initial.PeerOrigin;
        _originalShifts = ShiftsText(initial);

        Text = (firstRun ? "Glissando setup" : "Glissando settings") + $"  ({Program.VersionLong})";
        // Resizable, never taller than the screen; each tab scrolls on its own if it must. The fixed 800 px
        // height of the first version ran off a laptop screen and hid the buttons.
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        int workingHeight = Screen.PrimaryScreen?.WorkingArea.Height ?? 800;
        ClientSize = new Size(540, Math.Clamp(workingHeight - 120, 420, 640));
        MinimumSize = new Size(460, 360);
        Font = new Font("Segoe UI", 9f);
        Log.Info($"settings form opening: firstRun={firstRun} peerOrigin={initial.PeerOrigin} mine={initial.Mine.Length} peer={initial.Peer.Length}");
        Log.Info("crossings: " + string.Join(" | ", initial.CrossingSegments().Select(s => $"{s.Side}@{s.Fixed} {s.From}-{s.To}")));

        // Fixed button bar at the bottom, tabs above it. Added last so it docks first.
        var buttonBar = new Panel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(14, 8, 14, 6) };
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 6) };
        Controls.Add(tabs);
        Controls.Add(buttonBar);

        tabs.TabPages.Add(BuildSetupPage(working));
        tabs.TabPages.Add(BuildScreensPage(working, initial));
        tabs.TabPages.Add(BuildDesksPage());
        tabs.TabPages.Add(BuildOptionsPage(working));
        // First run: the pairing tab; afterwards the screens, which is what one comes back to adjust.
        tabs.SelectedIndex = firstRun ? 0 : 1;

        // Save commits and closes; Close just closes. Both work whether the form is modal (first run, from
        // Program) or modeless (from the tray) -- a button's DialogResult alone only closes a modal form,
        // which is why the old Cancel button did nothing from the tray.
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, WrapContents = false };
        var save = new Button { Text = firstRun ? "Save and start" : "Save", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
        var close = new Button { Text = firstRun ? "Cancel" : "Close", AutoSize = true };
        save.Click += (_, _) => { if (!Commit()) return; if (Modal) DialogResult = DialogResult.OK; else Close(); };
        close.Click += (_, _) => { if (Modal) DialogResult = DialogResult.Cancel; else Close(); };
        buttons.Controls.Add(save);
        buttons.Controls.Add(close);
        buttonBar.Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = close;

        Shown += (_, _) => FitToScreen();
        Shown += async (_, _) => await LoadBluetoothInfoAsync();
    }

    // ---- pages ---------------------------------------------------------------------

    private static TabPage Page(string title, out TableLayoutPanel layout, bool fill = false)
    {
        var page = new TabPage(title) { UseVisualStyleBackColor = true, Padding = new Padding(0) };
        var scroller = new Panel { Dock = DockStyle.Fill, AutoScroll = !fill };
        layout = new TableLayoutPanel
        {
            Dock = fill ? DockStyle.Fill : DockStyle.Top,
            AutoSize = !fill,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = new Padding(14, 10, 14, 10),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroller.Controls.Add(layout);
        page.Controls.Add(scroller);
        return page;
    }

    private TabPage BuildSetupPage(Settings working)
    {
        var page = Page("Setup", out var layout);

        layout.Controls.Add(Header("1. Bluetooth"));
        _btInfo.Text = "Reading Bluetooth adapter...";
        layout.Controls.Add(_btInfo);
        var btRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 2, 0, 8) };
        var btBtn = new Button { Text = "Open Bluetooth settings", AutoSize = true };
        btBtn.Click += (_, _) => TryStart("ms-settings:bluetooth");
        btRow.Controls.Add(btBtn);
        btRow.Controls.Add(new Label { Text = "Bluetooth must be on on both PCs. Pairing them is not needed.", AutoSize = true, Padding = new Padding(6, 6, 0, 0) });
        layout.Controls.Add(btRow);

        layout.Controls.Add(Header("2. Passphrase (type the same one on the other PC)"));
        var passRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 2, 0, 8) };
        _pass.Text = working.Passphrase;
        _originalPass = working.Passphrase;
        var gen = new Button { Text = "Generate", AutoSize = true };
        gen.Click += (_, _) => _pass.Text = Passphrases.Generate();
        passRow.Controls.Add(_pass);
        passRow.Controls.Add(gen);
        layout.Controls.Add(passRow);
        _passWarning.Text = "This passphrase is weak: someone nearby who records the Bluetooth traffic could work it out and read what you type. "
            + "Click Generate, save, and type the new one on the other PC.";
        _pass.TextChanged += (_, _) => _passWarning.Visible = _pass.Text.Trim() != "" && !Passphrases.IsStrong(Passphrases.Normalize(_pass.Text));
        _passWarning.Visible = working.Passphrase != "" && !Passphrases.IsStrong(working.Passphrase);
        layout.Controls.Add(_passWarning);
        layout.Controls.Add(Note($"Click Generate and type the same code on the other PC (case and dashes do not matter). A passphrase of your own must be at least {Passphrases.MinCustomLength} characters."));

        layout.Controls.Add(Header("3. Bluetooth role"));
        var bleRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 2, 0, 8) };
        _ble.Items.AddRange(["Automatic (recommended)", "This PC advertises", "This PC connects"]);
        _ble.SelectedIndex = (int)working.Ble;
        bleRow.Controls.Add(_ble);
        layout.Controls.Add(bleRow);
        layout.Controls.Add(Note("Automatic lets the adapters decide: whichever can advertise does, and the PC with the lower address connects. Changing the role or the passphrase restarts Glissando."));

        layout.Controls.Add(Header("4. Start"));
        _autostart.Checked = Settings.StartWithWindows;
        layout.Controls.Add(Option(_autostart, "Start Glissando with Windows"));
        return page;
    }

    private TabPage BuildScreensPage(Settings working, Glissando.Layout initial)
    {
        var page = Page("Screens", out var layout, fill: true);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // header
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // canvas
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // identify, join
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // how to move
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // fields
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // which desk this is

        layout.Controls.Add(Header("Where do the other PC's screens stand?"));
        _canvas.Mine = initial.Mine;
        _canvas.Peer = initial.Peer;
        _canvas.OtherName = string.IsNullOrEmpty(_peerName) ? "Other PC" : _peerName;
        _canvas.PeerOrigin = initial.PeerOrigin;
        _canvas.MineShift = initial.MineShift;
        _canvas.PeerShift = initial.PeerShift;
        _canvas.PlacementChanged += () => SyncFromCanvas();
        _canvas.MineArranged += ArrangeMine;
        // The phone: added here once and kept (scanned for, at every start) until removed here; where it lies is
        // set by dragging it. There is no switch for it anywhere else.
        _canvas.Satellites = working.Satellites;
        _canvas.SatelliteState = e =>
        {
            // The working copy's entry stands for the live one with the same key, which the hub fills in.
            var link = Phone.SatelliteHub.Current?.LinkOf(e);
            return (link != null, link?.Name ?? Phone.SatelliteHub.Current?.NameOf(e) ?? "");
        };
        _canvas.BeyondState = e => Phone.SatelliteHub.Current?.LinkOf(e) is { } l
            ? (l.BeyondConnected, l.BeyondPairing, l.BeyondPaired, l.SpeaksLayout) : (false, false, false, false);
        _canvas.PairBeyond = e => Phone.SatelliteHub.Current?.PairBeyond(e);
        void ShowPhoneState()
        {
            var hub = Phone.SatelliteHub.Current;
            _phoneButton.Text = "Add phone, Pi or PC";
            _tips.SetToolTip(_phoneButton, (hub != null ? hub.Describe() + ". " : "")
                + "Use a phone running Glissando's Android app, a Raspberry Pi or other Linux machine running glissando-pi, or another PC that offers itself as a screen (Options), as one more screen "
                + "beside this PC's. Add one for each; the next one switched on that is no other PC's becomes it. Drag it to the edge where it lies; right-click it to remove it.");
            _canvas.Invalidate();
        }
        ShowPhoneState();
        _canvas.SatellitesChanged += ShowPhoneState;
        _phoneButton.Click += (_, _) => _canvas.AddPhone();
        if (Phone.SatelliteHub.Current is { } watched)
        {
            Action changed = () => { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(ShowPhoneState)); };
            watched.StateChanged += changed;
            FormClosed += (_, _) => watched.StateChanged -= changed;
        }
        var canvasHost = new Panel { Dock = DockStyle.Fill, MinimumSize = new Size(0, 150), Margin = new Padding(0, 2, 0, 4), BorderStyle = BorderStyle.FixedSingle };
        canvasHost.Controls.Add(_canvas);
        layout.Controls.Add(canvasHost);

        // Which screen is which: the numbers on the tiles, shown big on the screens themselves (as Identify in
        // Windows' Display settings), on both PCs.
        var toolRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 2) };
        var identify = new Button { Text = "Identify", AutoSize = true };
        identify.Click += (_, _) =>
        {
            IdentifyOverlay.ShowAll(otherPc: false);
            _identifyNote.Text = IdentifyRequested is { } ask ? ask() ?? "" : "The other PC is not linked: only this PC's numbers.";
        };
        toolRow.Controls.Add(identify);
        _join.Click += (_, _) => { _canvas.JoinPeerScreens(); UpdateJoin(); };
        _tips.SetToolTip(_join, "Put the other PC's screens back together as its Windows arranges them");
        toolRow.Controls.Add(_join);
        _joinMine.Click += (_, _) => { _canvas.JoinMyScreens(); UpdateJoin(); };
        _tips.SetToolTip(_joinMine, "Draw this PC's screens where Windows has them, none moved on its own");
        toolRow.Controls.Add(_joinMine);
        toolRow.Controls.Add(_phoneButton);
        toolRow.Controls.Add(_identifyNote);
        layout.Controls.Add(toolRow);
        UpdateJoin();
        layout.Controls.Add(Note("Left button: drag all the blue screens (the other PC) or all the dark ones (this PC) together. "
            + "Right button: drag one screen - one of the other PC's on its own, or one of this PC's, which rearranges them in Windows as Display settings does. "
            + "Add phone, Pi or PC puts one more screen beside this PC's (purple): a phone with Glissando's Android app, a Raspberry Pi running glissando-pi, or a third PC that offers itself as a screen. "
            + "Drag it to the edge where it lies, beside this PC's screens or the other PC's (both PCs then need this version); several can share an edge. Right-click one to remove it."));

        var placeRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
        placeRow.Controls.Add(new Label { Text = "Other PC's top-left corner, in this PC's pixels:  X", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        _peerX.Value = Math.Clamp(initial.PeerOrigin.X, (int)_peerX.Minimum, (int)_peerX.Maximum);
        _peerX.ValueChanged += (_, _) => SyncFromFields();
        placeRow.Controls.Add(_peerX);
        placeRow.Controls.Add(new Label { Text = "Y", AutoSize = true, Padding = new Padding(6, 6, 4, 0) });
        _peerY.Value = Math.Clamp(initial.PeerOrigin.Y, (int)_peerY.Minimum, (int)_peerY.Maximum);
        _peerY.ValueChanged += (_, _) => SyncFromFields();
        placeRow.Controls.Add(_peerY);
        placeRow.Controls.Add(new Label { Text = "px", AutoSize = true, Padding = new Padding(4, 6, 0, 0) });
        layout.Controls.Add(placeRow);

        layout.Controls.Add(_deskStatus);
        RefreshSetups();
        return page;
    }

    /// <summary>Every desk the placement has been saved for, as a thumbnail of its layout; the one you sit at
    /// is marked. A desk is told apart by its screens (this PC's and the other PC's); the name is yours.</summary>
    private TabPage BuildDesksPage()
    {
        var page = Page("Desks", out var layout);
        layout.Controls.Add(Header("Remembered desks"));
        layout.Controls.Add(Note("Each desk is remembered by its screens - which panels are connected to this PC and to the other one, told apart by their serial numbers - and the placement saved on the Screens tab belongs to the desk you are at. Green: this desk. Click one to select it."));
        layout.Controls.Add(_setupNow);
        _gallery.MaximumSize = new Size(TextWidth + 40, 0);
        _gallery.AutoScroll = false;
        layout.Controls.Add(_matchHeader);
        layout.Controls.Add(_gallery);
        layout.Controls.Add(_otherHeader);
        layout.Controls.Add(_galleryOther);

        var nameRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
        nameRow.Controls.Add(new Label { Text = "Name", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        var setName = new Button { Text = "Set", AutoSize = true };
        void ApplyName()
        {
            if (_selectedSetup == null || !_s.Placements.TryGetValue(_selectedSetup, out var p)) return;
            string name = _deskName.Text.Trim();
            if (name != p.Name) { p.Name = name; p.NameUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
            RefreshSetups();
        }
        setName.Click += (_, _) => ApplyName();
        _deskName.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { ApplyName(); e.SuppressKeyPress = true; } };
        nameRow.Controls.Add(_deskName);
        nameRow.Controls.Add(setName);
        // A matching desk's placement can be taken over: it lands on the Screens canvas, Save keeps it for this desk.
        _useDesk.Click += (_, _) =>
        {
            if (_selectedSetup == null || !_s.Placements.TryGetValue(_selectedSetup, out var p)) return;
            _canvas.PeerOrigin = new Point(p.PeerX, p.PeerY);
            _canvas.MineShift = Glissando.Layout.ParseShifts(_canvas.Mine, p.MyShifts);
            _canvas.PeerShift = Glissando.Layout.ParseShifts(_canvas.Peer, p.PeerShifts);
            SyncFromCanvas();
            _setupNow.Text = $"Placement of {(p.Name != "" ? $"\"{p.Name}\"" : "the selected desk")} applied on the Screens tab - Save to keep it for this desk.";
        };
        nameRow.Controls.Add(_useDesk);
        var forget = new Button { Text = "Forget selected", AutoSize = true, Margin = new Padding(18, 0, 0, 0) };
        forget.Click += (_, _) =>
        {
            if (_selectedSetup != null) { _s.Placements.Remove(_selectedSetup); _selectedSetup = null; RefreshSetups(); }
        };
        nameRow.Controls.Add(forget);
        layout.Controls.Add(nameRow);
        layout.Controls.Add(Note("Names and placements are shared with the other PC when you save; whoever named a desk last wins."));
        return page;
    }

    private TabPage BuildOptionsPage(Settings working)
    {
        var page = Page("Options", out var layout);
        layout.Controls.Add(Header("Control"));
        _capture.Checked = working.CaptureEnabled;
        _clip.Checked = working.SyncClipboard;
        _hideCursor.Checked = working.HideCursorWhileControlling;
        layout.Controls.Add(Option(_capture, "This PC's mouse and keyboard may control the other PC"));
        layout.Controls.Add(Option(_clip, "Copy clipboard text across when the cursor crosses"));
        layout.Controls.Add(Option(_hideCursor, "Hide this PC's cursor while controlling the other PC (swaps the system cursors; restored on return, and on next start if Glissando is ever killed while they are hidden)"));
        _keysFollow.Checked = working.KeyboardFollowsCursor;
        layout.Controls.Add(Option(_keysFollow, "This PC's keyboard follows the mouse used last. After the other PC's mouse has been here and gone home, keys typed here go to the other PC; the moment this PC's own mouse moves, they type here again (and a key no longer takes this PC back while the other cursor is here; moving this PC's mouse still does). Win+Alt+K keeps the keyboard here."));

        layout.Controls.Add(Header("Window mirroring"));
        _hideMirror.Checked = working.HideMirroredWindow;
        _udpMirror.Checked = working.UdpMirror;
        layout.Controls.Add(Option(_hideMirror, "Hide a window on this PC while it is mirrored to the other PC. It becomes invisible here, as if it had moved over, and shows again when the mirror stops, when you click where it was, or when you type into it."));
        layout.Controls.Add(Option(_udpMirror, "Send the mirrored picture over a network the two PCs share, Wi-Fi or a wired LAN: 25-30 frames a second instead of Bluetooth's few. Nothing to configure. A cable straight between the PCs is always used when it is there, and Bluetooth when nothing else is."));
        _networkAtWork.Checked = working.NetworkAtWork;
        // Only means something with the option above on: shown under it, and greyed out without it.
        var atWork = Option(_networkAtWork, "Also on work and public networks (domain networks, eduroam). Off: only home networks (Windows calls them Private, or you marked them in the tray menu), so a work network never carries the picture.");
        atWork.Margin = new Padding(22, 0, 0, 3);
        void SyncAtWork() => atWork.Enabled = _udpMirror.Checked;
        _udpMirror.CheckedChanged += (_, _) => SyncAtWork();
        SyncAtWork();
        layout.Controls.Add(atWork);
        _frameColor.BackColor = working.MirrorFrame;
        _frameColor.Click += (_, _) =>
        {
            using var dlg = new ColorDialog { Color = _frameColor.BackColor, FullOpen = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) _frameColor.BackColor = dlg.Color;
        };
        var frameRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 1, 0, 3) };
        frameRow.Controls.Add(_frameColor);
        frameRow.Controls.Add(new Label { Text = "Colour of the frame round a window mirrored to this PC (move it by its top edge, size it by the others, right-click the frame to close)", AutoSize = true, MaximumSize = new Size(TextWidth - 48, 0), Margin = new Padding(0, 3, 0, 0) });
        layout.Controls.Add(frameRow);

        layout.Controls.Add(Header("Power"));
        _powerSave.Checked = working.PowerSaveWhenIdle;
        layout.Controls.Add(Option(_powerSave, "Save power after 5 minutes without input (the first move after a pause is then slower)"));
        layout.Controls.Add(Header("More PCs"));
        _offerAsScreen.Checked = working.OfferAsScreen;
        layout.Controls.Add(Option(_offerAsScreen, "Other Glissando PCs may add this PC as a screen (Add phone, Pi or PC on their Screens tab) and drive its mouse and keyboard, as they drive a phone or a Pi"));
        _wormholes.Checked = working.Wormholes;
        layout.Controls.Add(Option(_wormholes, "Wormhole: an edge with no screen of the other PC next to it leads to the other PC's screen straight ahead, across the gap"));
        _autoUpdate.Checked = working.AutoUpdate;
        layout.Controls.Add(Option(_autoUpdate, "Update automatically: restart into a newer Glissando.exe that Unisono puts here, and check GitHub for a new release every few hours"));
        return page;
    }

    // ---- pieces --------------------------------------------------------------------

    private static Label Header(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Segoe UI Semibold", 9.5f),
        Margin = new Padding(0, 8, 0, 2),
    };

    private static Label Note(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(TextWidth, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(0, 0, 0, 6),
    };

    /// <summary>A check box with a wrapping label beside it. A CheckBox's own text does not wrap reliably (the
    /// long options were cut off mid-sentence), a Label does; clicking the label toggles the box.</summary>
    private static Control Option(CheckBox box, string text)
    {
        var row = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Margin = new Padding(0, 1, 0, 3) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        box.AutoSize = true;
        box.Text = "";
        box.Margin = new Padding(0, 2, 4, 0);
        var label = new Label { Text = text, AutoSize = true, MaximumSize = new Size(TextWidth - 24, 0), Margin = new Padding(0, 1, 0, 0), Cursor = Cursors.Hand };
        label.Click += (_, _) => box.Checked = !box.Checked;
        row.Controls.Add(box, 0, 0);
        row.Controls.Add(label, 1, 0);
        return row;
    }

    private string CurrentSetupKey() => Glissando.Layout.SetupKey(_canvas.Mine, _peerName, _s.OtherMonitorList);

    /// <summary>One thumbnail per remembered setup: the two desktops drawn as on the canvas above, the current
    /// one marked in green, the selected one in blue. Text alone made two desks with the same screen sizes
    /// indistinguishable; the picture shows where the other PC stands.</summary>
    private void RefreshSetups()
    {
        string current = CurrentSetupKey();
        bool complete = Glissando.Layout.IsCompleteSetupKey(current);
        string currentName = _s.Placements.TryGetValue(current, out var cp) && cp.Name != "" ? $"\"{cp.Name}\"" : "";
        _setupNow.Text = !complete
            ? "This desk is not known yet - it is remembered once the other PC has said hello."
            : _s.Placements.ContainsKey(current) ? $"You are at {(currentName != "" ? currentName : "a remembered desk")} (green)."
            : "This desk is new - Save on the Screens tab to remember it.";
        _deskStatus.Text = !complete ? "This desk is remembered once the other PC has said hello."
            : _s.Placements.ContainsKey(current) ? $"This desk: {(currentName != "" ? currentName : "unnamed")} - remembered; Save updates it. Name it on the Desks tab."
            : "This desk is new - Save remembers it. Name it on the Desks tab.";
        if (_selectedSetup != null && _s.Placements.TryGetValue(_selectedSetup, out var sp)) _deskName.Text = sp.Name; else _deskName.Text = "";
        _deskName.Enabled = _selectedSetup != null;
        _useDesk.Enabled = _selectedSetup != null && _selectedSetup != current && Glissando.Layout.SameScreens(_selectedSetup, current);
        // Controls made after the form was shown are not DPI-scaled by WinForms: scale them by hand, or at
        // 150 % the tiles come out two thirds of their size and the captions lose their second line (RS).
        float k = DeviceDpi / 96f;
        int S(int logical) => (int)Math.Round(logical * k);
        var tileFont = new Font(Font.FontFamily, 8f);
        int captionH = TextRenderer.MeasureText("Xg", tileFont).Height * 2 + S(6);
        _gallery.MaximumSize = new Size(S(TextWidth + 40), 0);
        _galleryOther.MaximumSize = new Size(S(TextWidth + 40), 0);
        _gallery.SuspendLayout(); _galleryOther.SuspendLayout();
        foreach (var g in new[] { _gallery, _galleryOther })
            foreach (Control c in g.Controls.Cast<Control>().ToArray()) { g.Controls.Remove(c); c.Dispose(); }
        // The exact desk first, then by recency; desks with the same screen counts on both PCs in the first
        // group (they are the candidates when the arrangement is new), everything else below.
        foreach (var kv in _s.Placements.OrderByDescending(kv => kv.Key == current).ThenByDescending(kv => kv.Value.Updated))
        {
            if (!Glissando.Layout.TryParseSetupKey(kv.Key, out var mine, out var name, out var peer)) continue;
            string key = kv.Key;
            bool isCurrent = key == current, isSelected = key == _selectedSetup;
            var tile = new Panel { Width = S(150), Height = S(90) + captionH, Margin = new Padding(0, 0, S(8), S(8)), Padding = new Padding(S(2)), Cursor = Cursors.Hand, Tag = key,
                BackColor = isSelected ? Color.FromArgb(66, 133, 244) : isCurrent ? Color.FromArgb(76, 175, 80) : Color.FromArgb(200, 200, 205) };
            var thumb = new PlacementCanvas { Compact = true, Mine = mine, Peer = peer, PeerOrigin = new Point(kv.Value.PeerX, kv.Value.PeerY), OtherName = name, Dock = DockStyle.Fill, Cursor = Cursors.Hand,
                MineShift = Glissando.Layout.ParseShifts(mine, kv.Value.MyShifts), PeerShift = Glissando.Layout.ParseShifts(peer, kv.Value.PeerShifts) };
            var when = DateTimeOffset.FromUnixTimeMilliseconds(kv.Value.Updated).ToLocalTime();
            string title = kv.Value.Name != "" ? kv.Value.Name : $"{mine.Length} + {peer.Length} screens";
            var caption = new Label { Dock = DockStyle.Bottom, Height = captionH, BackColor = Color.White, TextAlign = ContentAlignment.MiddleCenter, Font = tileFont, Cursor = Cursors.Hand, AutoEllipsis = true,
                Text = $"{title}\n{name}, {when:d MMM}" };
            _tips.SetToolTip(caption, $"{title}{(isCurrent ? " - you are at this desk" : "")}\n{mine.Length} + {peer.Length} screens, other PC at ({kv.Value.PeerX}, {kv.Value.PeerY})\nsaved {when:g}");
            tile.Controls.Add(thumb);
            tile.Controls.Add(caption);
            EventHandler select = (_, _) => { _selectedSetup = key; RefreshSetups(); };
            tile.Click += select; thumb.Click += select; caption.Click += select;
            (complete && Glissando.Layout.SameScreens(key, current) ? _gallery : _galleryOther).Controls.Add(tile);
        }
        bool anyMatch = _gallery.Controls.Count > 0, anyOther = _galleryOther.Controls.Count > 0;
        _matchHeader.Visible = anyMatch; _gallery.Visible = anyMatch;
        _otherHeader.Visible = anyOther; _galleryOther.Visible = anyOther;
        if (!anyMatch && !anyOther) { _otherHeader.Visible = true; _otherHeader.Text = "Remembered desks"; _galleryOther.Visible = true; _galleryOther.Controls.Add(new Label { Text = "(none yet)", AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(2, 4, 0, 4) }); }
        else _otherHeader.Text = anyMatch ? "Other desks" : "Remembered desks";
        _gallery.ResumeLayout(); _galleryOther.ResumeLayout();
    }

    /// <summary>Shrink and nudge the window so it fits, fully visible, on whatever screen it actually opened on.</summary>
    private void FitToScreen()
    {
        var wa = Screen.FromControl(this).WorkingArea;
        if (Height > wa.Height) Height = wa.Height;
        if (Width > wa.Width) Width = wa.Width;
        if (Bottom > wa.Bottom) Top = wa.Bottom - Height;
        if (Top < wa.Top) Top = wa.Top;
        if (Right > wa.Right) Left = wa.Right - Width;
        if (Left < wa.Left) Left = wa.Left;
    }

    /// <summary>Whether the other PC is linked right now; the canvas fades its screens while it is not.</summary>
    public void SetPeerLinked(bool linked)
    {
        if (_canvas.PeerLinked == linked) return;
        _canvas.PeerLinked = linked;
        _canvas.Invalidate();
    }

    /// <summary>The peer sent its monitors or a newer placement: reflect it while the form is open.</summary>
    public void Reload(Settings current, string peerName)
    {
        var now = Glissando.Layout.FromSettings(current);
        // This PC's screens rearranged (perhaps from this tab) or the other PC's changed: the shifts of the old
        // lists mean nothing for the new ones, so the placement comes from the settings as a whole.
        bool screensChanged = Glissando.Layout.MonitorSignature(now.Mine) != Glissando.Layout.MonitorSignature(_canvas.Mine)
            || Glissando.Layout.MonitorSignature(now.Peer) != Glissando.Layout.MonitorSignature(_canvas.Peer);
        _canvas.Mine = now.Mine;
        _canvas.Peer = now.Peer;
        if (!string.IsNullOrEmpty(peerName)) _canvas.OtherName = peerName;
        if (now.PeerOrigin != _originalOrigin || ShiftsText(now) != _originalShifts || screensChanged)
        {
            // Not an edit of the user's: a desk recalled when the other PC said hello, or its newer placement.
            // Counted as one, a Save for something else (a new passphrase on RS, 2026-10-09 05:27) stamped it
            // as just edited, sent it over as the newest, and it replaced the desk's placement on both PCs.
            _originalOrigin = now.PeerOrigin;
            _originalShifts = ShiftsText(now);
            _canvas.PeerOrigin = now.PeerOrigin;
            _canvas.MineShift = _canvas.MineJoined ? null : now.MineShift;
            _canvas.PeerShift = now.PeerShift;
            SyncFromCanvas();
        }
        _canvas.Invalidate();
        _s.OtherMonitorList = current.OtherMonitorList;
        RefreshSetups();
    }

    private static string ShiftsText(Glissando.Layout l) =>
        Glissando.Layout.FormatShifts(l.Peer, l.PeerShift) + "|" + Glissando.Layout.FormatShifts(l.Mine, l.MineShift);

    private string CanvasShiftsText() =>
        Glissando.Layout.FormatShifts(_canvas.Peer, _canvas.PeerShift) + "|" + Glissando.Layout.FormatShifts(_canvas.Mine, _canvas.MineShift);

    private void UpdateJoin()
    {
        _join.Visible = _canvas.PeerShift != null;
        _joinMine.Visible = _canvas.MineShift != null;
    }

    /// <summary>One of this PC's screens was dropped somewhere new on the canvas: move it in Windows. The display
    /// change that follows brings the new arrangement back here (Reload), the other PC carried along by the screen
    /// it stands beside.</summary>
    private void ArrangeMine((int Number, Point TopLeft)[] moves)
    {
        Log.Info("rearranging this PC's screens from the Screens tab: " + string.Join(", ", moves.Select(m => $"{m.Number}@({m.TopLeft.X},{m.TopLeft.Y})")));
        var error = DisplayArrangement.Apply(moves);
        if (error == null) return;
        Log.Warn("display arrangement: " + error);
        _canvas.CancelArrangement();
        MessageBox.Show(this, "Could not rearrange the screens: " + error, "Glissando", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void SyncFromCanvas()
    {
        UpdateJoin();
        if (_syncing) return;
        _syncing = true;
        _peerX.Value = Math.Clamp(_canvas.PeerOrigin.X, (int)_peerX.Minimum, (int)_peerX.Maximum);
        _peerY.Value = Math.Clamp(_canvas.PeerOrigin.Y, (int)_peerY.Minimum, (int)_peerY.Maximum);
        _syncing = false;
    }

    private void SyncFromFields()
    {
        if (_syncing) return;
        _syncing = true;
        _canvas.PeerOrigin = new Point((int)_peerX.Value, (int)_peerY.Value); // typed values are taken as they are
        _syncing = false;
    }

    private bool Commit()
    {
        var pass = Passphrases.Normalize(_pass.Text);
        // A weak passphrase already in use may stay until the user replaces it (the warning above says so):
        // refusing it here would make every other setting unsaveable. A new one has to be strong.
        if (pass == "" || (pass != _originalPass && !Passphrases.IsStrong(pass)))
        {
            MessageBox.Show(this, $"Click Generate, or enter a passphrase of at least {Passphrases.MinCustomLength} characters.", "Glissando", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _pass.Focus();
            return false;
        }
        _s.Passphrase = pass;
        _s.Ble = (BleMode)_ble.SelectedIndex;
        bool edited = _canvas.PeerOrigin != _originalOrigin || CanvasShiftsText() != _originalShifts;
        if (edited || _s.PeerX == null)
        {
            _s.PeerX = _canvas.PeerOrigin.X;
            _s.PeerY = _canvas.PeerOrigin.Y;
            _s.PeerShifts = Glissando.Layout.FormatShifts(_canvas.Peer, _canvas.PeerShift);
            _s.MyShifts = Glissando.Layout.FormatShifts(_canvas.Mine, _canvas.MineShift);
            if (edited) _s.PlacementUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        _canvas.MineJoined = false;
        _s.RememberPlacement(CurrentSetupKey());
        _s.CaptureEnabled = _capture.Checked;
        _s.SyncClipboard = _clip.Checked;
        _s.HideCursorWhileControlling = _hideCursor.Checked;
        _s.KeyboardFollowsCursor = _keysFollow.Checked;
        _s.HideMirroredWindow = _hideMirror.Checked;
        _s.UdpMirror = _udpMirror.Checked;
        _s.NetworkAtWork = _networkAtWork.Checked;
        _s.MirrorFrame = _frameColor.BackColor;
        _s.PowerSaveWhenIdle = _powerSave.Checked;
        _s.OfferAsScreen = _offerAsScreen.Checked;
        _s.Wormholes = _wormholes.Checked;
        _s.AutoUpdate = _autoUpdate.Checked;
        Settings.StartWithWindows = _autostart.Checked;
        Saved?.Invoke(_s);
        return true;
    }

    private async Task LoadBluetoothInfoAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null) { _btInfo.Text = "No Bluetooth adapter found on this PC."; return; }
            var addr = string.Join(":", Enumerable.Range(0, 6).Select(i => ((adapter.BluetoothAddress >> (8 * (5 - i))) & 0xFF).ToString("X2")));
            string can = adapter.IsPeripheralRoleSupported ? "" : " This adapter cannot advertise, so the other PC must.";
            _btInfo.Text = $"This PC is \"{Environment.MachineName}\" ({addr}).{can}";
        }
        catch (Exception ex)
        {
            _btInfo.Text = "Could not read the Bluetooth adapter: " + ex.Message;
        }
    }

    private static void TryStart(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("open: " + ex.Message); }
    }
}
