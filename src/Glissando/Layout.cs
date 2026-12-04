namespace Glissando;

public enum Dir : byte { Left = 0, Right = 1, Up = 2, Down = 3 }

/// <summary>A monitor: bounds relative to its PC's virtual-screen origin, its device number (n of \\.\DISPLAYn,
/// what saved placements and DisplayArrangement go by), the identity of the physical panel (EDID model + serial,
/// see MonitorIdentity; empty when unknown), and the number Display settings shows for it (0 = not known).</summary>
public readonly record struct MonitorRect(Rectangle Bounds, int Number, string Id = "", int Shown = 0)
{
    public MonitorRect Offset(Point by) => this with { Bounds = new Rectangle(Bounds.X + by.X, Bounds.Y + by.Y, Bounds.Width, Bounds.Height) };

    /// <summary>The number to show people: Display settings' own, else the device number.</summary>
    public int Label => Shown > 0 ? Shown : Number;
}

/// <summary>
/// A place where the cursor crosses to the other PC: the direction it was moving, and the first
/// pixel inside the destination monitor, in the destination PC's own coordinates.
/// </summary>
public readonly record struct Crossing(Dir Dir, Point Target);

/// <summary>A stretch of one of my monitor edges that leads to the other PC, in the placement's coordinates (for
/// drawing). <see cref="Shift"/> is that monitor's own shift: subtract it to get this PC's real pixels.</summary>
public readonly record struct EdgeSegment(Dir Side, int Fixed, int From, int To, Point Shift = default);

/// <summary>
/// Both PCs' monitors in one coordinate space. <see cref="PeerOrigin"/> is where the other PC's
/// virtual-screen origin sits in my pixels; the other PC stores the negated vector with the lists swapped.
/// Anywhere one of my monitor edges borders one of the peer's monitors (with none of my own monitors in
/// between) the cursor can cross, so the peer can sit beside, above, below, or in a notch of my desktop.
/// <para>A screen can also be moved on its own (<see cref="MineShift"/>, <see cref="PeerShift"/>, one per
/// monitor, empty = none): the other PC's screens may stand apart from each other, on both sides of this PC,
/// whatever Windows there says. The placement ("world") position of a monitor is its real one plus its shift
/// (plus PeerOrigin for the peer's). Crossings are found in the world; where a monitor really borders another of
/// its own PC's, Windows moves the cursor across that seam and it is never a crossing.</para>
/// </summary>
public sealed record Layout(MonitorRect[] Mine, MonitorRect[] Peer, Point PeerOrigin, Point[]? MineShift = null, Point[]? PeerShift = null)
{
    /// <summary>Settings: cross a gap to the other PC's screen straight ahead (see Wormhole). On by default.</summary>
    public static bool WormholesEnabled { get; set; } = true;

    public Point MyShiftAt(int i) => MineShift is { } s && i < s.Length ? s[i] : Point.Empty;
    public Point PeerShiftAt(int i) => PeerShift is { } s && i < s.Length ? s[i] : Point.Empty;

    /// <summary>My monitors where the placement has them (real unless the other PC moved one on its own).</summary>
    public MonitorRect[] MineInWorld() => Mine.Select((m, i) => m.Offset(MyShiftAt(i))).ToArray();

    /// <summary>The peer's monitors in the placement's coordinates.</summary>
    public MonitorRect[] PeerInMine() => Peer.Select((m, i) => m.Offset(Add(PeerOrigin, PeerShiftAt(i)))).ToArray();

    public bool HasShifts => (MineShift?.Any(p => p != Point.Empty) ?? false) || (PeerShift?.Any(p => p != Point.Empty) ?? false);

    /// <summary>A peer monitor within this many pixels of flush against one of my edges still counts as a
    /// crossing. Mixed-resolution monitors that Windows snaps together leave a small step (DPI rounding: an
    /// 8 px gap between a 2160- and a 1080-tall screen was the case that motivated this), and the user cannot
    /// nudge it away in Display settings. One of my own monitors in the gap still blocks, so this only bridges
    /// genuinely-empty small steps, never crosses through my own screen.</summary>
    private const int EdgeTolerance = 16;

    public static Point Unit(Dir d) => d switch
    {
        Dir.Left => new Point(-1, 0),
        Dir.Right => new Point(1, 0),
        Dir.Up => new Point(0, -1),
        _ => new Point(0, 1),
    };

    public static Point Add(Point a, Point b, int times = 1) => new(a.X + b.X * times, a.Y + b.Y * times);

    public Layout Inverse() => new(Peer, Mine, new Point(-PeerOrigin.X, -PeerOrigin.Y), PeerShift, MineShift);

    public static Rectangle Union(IEnumerable<MonitorRect> monitors)
    {
        Rectangle? u = null;
        foreach (var m in monitors) u = u == null ? m.Bounds : Rectangle.Union(u.Value, m.Bounds);
        return u ?? Rectangle.Empty;
    }

    /// <summary>This PC's virtual screen (real pixels; what Hello reports as the screen size).</summary>
    public Rectangle MyBounds => Union(Mine);
    /// <summary>My monitors as placed (differs from MyBounds only when the other PC moved one on its own).</summary>
    public Rectangle MyWorldBounds => Union(MineInWorld());
    public Rectangle PeerBounds => Union(PeerInMine());

    private static bool Contains(Rectangle r, Point p) => p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;

    /// <summary>
    /// The cursor is at <paramref name="p"/> (my coordinates) and the last movement was (dx, dy).
    /// Returns where it crosses to the other PC, or null if it is not on such an edge, or if the
    /// movement does not push into that edge (sliding along it, or jitter away from it, must not
    /// cross). With no movement information (0, 0) any edge the cursor sits on counts.
    /// </summary>
    public Crossing? FindCrossing(Point p, int dx, int dy)
    {
        var peer = PeerInMine();
        var candidates = new List<Crossing>(2);
        bool hasDelta = dx != 0 || dy != 0;
        static bool Toward(Dir d, int dx, int dy) => d switch
        {
            Dir.Left => dx < 0,
            Dir.Right => dx > 0,
            Dir.Up => dy < 0,
            _ => dy > 0,
        };
        var mineWorld = MineInWorld();
        for (int mi = 0; mi < Mine.Length; mi++)
        {
            var r = Mine[mi].Bounds;
            if (!Contains(r, p)) continue;
            var shift = MyShiftAt(mi);
            foreach (Dir d in Enum.GetValues<Dir>())
            {
                bool onEdge = d switch
                {
                    Dir.Left => p.X == r.Left,
                    Dir.Right => p.X == r.Right - 1,
                    Dir.Up => p.Y == r.Top,
                    _ => p.Y == r.Bottom - 1,
                };
                if (!onEdge) continue;
                if (hasDelta && !Toward(d, dx, dy)) continue;
                // Scan up to EdgeTolerance px beyond the edge: a peer screen a few px away (a small snap step)
                // still counts, but one of my own monitors in the way blocks first, so a seam to my own screen
                // never becomes a crossing. My own monitors block both where they really are (Windows moves the
                // cursor there) and where the placement has them.
                Point? hit = null;
                int hitMonitor = -1;
                bool blocked = false;
                for (int k = 1; k <= EdgeTolerance; k++)
                {
                    var q = Add(p, Unit(d), k);
                    if (Mine.Any(o => Contains(o.Bounds, q))) { blocked = true; break; }
                    var qw = Add(q, shift);
                    if (mineWorld.Any(o => Contains(o.Bounds, qw))) { blocked = true; break; }
                    hitMonitor = Array.FindIndex(peer, o => Contains(o.Bounds, qw));
                    if (hitMonitor >= 0) { hit = qw; break; }
                }
                // Nothing within reach, and none of my own screens in the way: a screen of the other PC straight
                // ahead across a gap still counts -- a wormhole. Screens drawn by resolution, not physical size,
                // leave gaps where the real screens touch (LU's 1 beside RS's 1, 2026-12-04).
                if (hit == null && !blocked && WormholesEnabled && Wormhole(p, d, shift, mineWorld, peer) is (Point wq, int wm))
                {
                    hit = wq;
                    hitMonitor = wm;
                }
                if (hit is not Point qp) continue;
                var into = Add(PeerOrigin, PeerShiftAt(hitMonitor));
                candidates.Add(new Crossing(d, new Point(qp.X - into.X, qp.Y - into.Y)));
            }
        }
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1 || !hasDelta) return candidates[0];

        // Corner with two ways across: take the axis the mouse moves most along.
        Dir primary = Math.Abs(dx) >= Math.Abs(dy)
            ? (dx < 0 ? Dir.Left : Dir.Right)
            : (dy < 0 ? Dir.Up : Dir.Down);
        foreach (var c in candidates)
            if (c.Dir == primary) return c;
        return candidates[0];
    }

    /// <summary>The nearest screen of the other PC straight ahead of my edge point <paramref name="p"/> in
    /// direction <paramref name="d"/> (beyond the edge tolerance), with none of my own screens nearer on that
    /// line: where the cursor lands through the gap (world coordinates), and that screen's index.</summary>
    private (Point at, int monitor)? Wormhole(Point p, Dir d, Point shift, MonitorRect[] mineWorld, MonitorRect[] peer)
    {
        var pw = Add(p, shift);
        bool horizontal = d is Dir.Left or Dir.Right;
        int along = horizontal ? pw.Y : pw.X;
        // Distance from the edge to rectangle b along d, if b lies straight ahead on the line; else null.
        int? Ahead(Rectangle b)
        {
            if (horizontal ? along < b.Top || along >= b.Bottom : along < b.Left || along >= b.Right) return null;
            int dist = d switch
            {
                Dir.Right => b.Left - pw.X,
                Dir.Left => pw.X - (b.Right - 1),
                Dir.Down => b.Top - pw.Y,
                _ => pw.Y - (b.Bottom - 1),
            };
            return dist > 0 ? dist : null;
        }
        int best = int.MaxValue, bestIdx = -1;
        for (int i = 0; i < peer.Length; i++)
            if (Ahead(peer[i].Bounds) is int dd && dd < best) { best = dd; bestIdx = i; }
        if (bestIdx < 0) return null;
        foreach (var o in mineWorld.Select(m => m.Bounds).Concat(Mine.Select(m => Shifted(m.Bounds, shift))))
            if (Ahead(o) is int od && od < best) return null;   // one of my own screens is in the way
        var t = peer[bestIdx].Bounds;
        var at = d switch
        {
            Dir.Right => new Point(t.Left, pw.Y),
            Dir.Left => new Point(t.Right - 1, pw.Y),
            Dir.Down => new Point(pw.X, t.Top),
            _ => new Point(pw.X, t.Bottom - 1),
        };
        return (at, bestIdx);
    }

    /// <summary>Clamps <paramref name="p"/> into the monitor that contains <paramref name="reference"/> (or the nearest monitor).</summary>
    public Point ClampIntoMonitor(Point reference, Point p)
    {
        if (Mine.Length == 0) return p;
        Rectangle r = Mine.FirstOrDefault(m => Contains(m.Bounds, reference)).Bounds;
        if (r.IsEmpty)
            r = Mine.MinBy(m => DistanceSq(m.Bounds, reference)).Bounds;
        return new Point(Math.Clamp(p.X, r.Left, r.Right - 1), Math.Clamp(p.Y, r.Top, r.Bottom - 1));
    }

    private static long DistanceSq(Rectangle r, Point p)
    {
        long dx = p.X < r.Left ? r.Left - p.X : p.X >= r.Right ? p.X - (r.Right - 1) : 0;
        long dy = p.Y < r.Top ? r.Top - p.Y : p.Y >= r.Bottom ? p.Y - (r.Bottom - 1) : 0;
        return dx * dx + dy * dy;
    }

    /// <summary>True when <paramref name="p"/> is within <paramref name="margin"/> px of any edge that leads to the other PC.</summary>
    public bool NearCrossingEdge(Point p, int margin)
    {
        foreach (var s in CrossingSegments())
        {
            bool vertical = s.Side is Dir.Left or Dir.Right;
            var pw = Add(p, s.Shift);
            int fixedAxis = vertical ? pw.X : pw.Y;
            int alongAxis = vertical ? pw.Y : pw.X;
            if (Math.Abs(fixedAxis - s.Fixed) <= margin && alongAxis >= s.From - margin && alongAxis < s.To + margin)
                return true;
        }
        return false;
    }

    /// <summary>Every stretch of my monitor edges that leads to the other PC, in the placement's coordinates.</summary>
    public IEnumerable<EdgeSegment> CrossingSegments(bool wormholes = true)
    {
        var peer = PeerInMine().Select(m => m.Bounds).ToArray();
        var mineWorld = MineInWorld();
        for (int mi = 0; mi < Mine.Length; mi++)
        {
            var shift = MyShiftAt(mi);
            var r = mineWorld[mi].Bounds;
            foreach (Dir d in Enum.GetValues<Dir>())
            {
                bool vertical = d is Dir.Left or Dir.Right;
                // The strip reaches EdgeTolerance px beyond the edge, so a peer a small step away still shows a
                // crossing; one of my own monitors in the strip is subtracted below and blocks it.
                Rectangle strip = d switch
                {
                    Dir.Left => new Rectangle(r.Left - EdgeTolerance, r.Top, EdgeTolerance, r.Height),
                    Dir.Right => new Rectangle(r.Right, r.Top, EdgeTolerance, r.Height),
                    Dir.Up => new Rectangle(r.Left, r.Top - EdgeTolerance, r.Width, EdgeTolerance),
                    _ => new Rectangle(r.Left, r.Bottom, r.Width, EdgeTolerance),
                };
                // Rectangle.Intersect returns zero-width/height rectangles for edges that merely touch;
                // only overlaps with real area count.
                var intervals = new List<(int a, int b)>();
                foreach (var pr in peer)
                {
                    var i = Rectangle.Intersect(strip, pr);
                    if (i.Width <= 0 || i.Height <= 0) continue;
                    intervals.Add(vertical ? (i.Top, i.Bottom) : (i.Left, i.Right));
                }
                // My own monitors block where the placement has them and where they really are (a real
                // neighbour, carried into this monitor's placement by its shift).
                for (int oi = 0; oi < Mine.Length; oi++)
                {
                    if (oi == mi) continue;
                    foreach (var ob in new[] { mineWorld[oi].Bounds, Shifted(Mine[oi].Bounds, shift) })
                    {
                        var i = Rectangle.Intersect(strip, ob);
                        if (i.Width <= 0 || i.Height <= 0) continue;
                        intervals = Subtract(intervals, vertical ? (i.Top, i.Bottom) : (i.Left, i.Right));
                    }
                }
                int fixedPos = d switch { Dir.Left => r.Left, Dir.Right => r.Right, Dir.Up => r.Top, _ => r.Bottom };
                foreach (var (a, b) in intervals)
                    if (b > a) yield return new EdgeSegment(d, fixedPos, a, b, shift);

                if (!wormholes || !WormholesEnabled) continue;
                // Wormholes: the rest of the edge, where a screen of the other PC lies straight ahead across a
                // gap with none of mine nearer (see Wormhole). Sampled along the edge, in 8 px steps.
                int len = vertical ? r.Height : r.Width, start = vertical ? r.Top : r.Left;
                int? runFrom = null;
                for (int o = 0; o <= len; o += 8)
                {
                    int pos = start + Math.Min(o, len - 1);
                    bool covered = intervals.Any(iv => pos >= iv.a && pos < iv.b);
                    var edgePoint = d switch
                    {
                        Dir.Left => new Point(r.Left, pos),
                        Dir.Right => new Point(r.Right - 1, pos),
                        Dir.Up => new Point(pos, r.Top),
                        _ => new Point(pos, r.Bottom - 1),
                    };
                    bool worm = o < len && !covered && Wormhole(new Point(edgePoint.X - shift.X, edgePoint.Y - shift.Y), d, shift, mineWorld, PeerInMine()) != null;
                    if (worm) runFrom ??= pos;
                    else if (runFrom is int a0) { yield return new EdgeSegment(d, fixedPos, a0, pos, shift); runFrom = null; }
                }
                if (runFrom is int a1) yield return new EdgeSegment(d, fixedPos, a1, start + len, shift);
            }
        }
    }

    private static Rectangle Shifted(Rectangle r, Point by) => new(r.X + by.X, r.Y + by.Y, r.Width, r.Height);

    private static List<(int a, int b)> Subtract(List<(int a, int b)> src, (int a, int b) cut)
    {
        var result = new List<(int a, int b)>();
        foreach (var (a, b) in src)
        {
            if (cut.b <= a || cut.a >= b) { result.Add((a, b)); continue; }
            if (cut.a > a) result.Add((a, cut.a));
            if (cut.b < b) result.Add((cut.b, b));
        }
        return result;
    }

    /// <summary>A placement that can be used as it is: no screen of the other PC on top of one of this PC's, and at
    /// least one edge where the cursor crosses. Shifts (screens moved on their own) count. True when either side's
    /// screens are unknown. RS took LU's placement from LU's laptop-alone desk at a new desk where LU had three more
    /// screens, and LU's screens stood on top of RS's laptop panel (2026-12-03).</summary>
    public static bool IsUsable(MonitorRect[] mine, MonitorRect[] peer, Point origin, Point[]? mineShift = null, Point[]? peerShift = null)
    {
        if (mine.Length == 0 || peer.Length == 0) return true;
        return !Overlaps(Shift(mine, mineShift), Shift(peer, peerShift), origin)
            && new Layout(mine, peer, origin, mineShift, peerShift).CrossingSegments(wormholes: false).Any();
    }

    /// <summary>The placement as it is when usable (<see cref="IsUsable"/>); otherwise the nearest one that is.</summary>
    public static Point MakeUsable(MonitorRect[] mine, MonitorRect[] peer, Point origin, Point[]? mineShift = null, Point[]? peerShift = null) =>
        IsUsable(mine, peer, origin, mineShift, peerShift) ? origin : Snap(Shift(mine, mineShift), Shift(peer, peerShift), origin);

    public static bool Overlaps(MonitorRect[] mine, MonitorRect[] peer, Point origin)
    {
        foreach (var a in mine)
            foreach (var b in peer)
            {
                var r = b.Bounds;
                r.Offset(origin);
                var i = Rectangle.Intersect(a.Bounds, r);
                if (i.Width > 0 && i.Height > 0) return true;
            }
        return false;
    }

    /// <summary>
    /// Snaps a proposed peer origin so that some peer monitor edge lies flush against some monitor of
    /// mine, nothing overlaps, and the two share at least <paramref name="minOverlap"/> pixels of edge.
    /// Also snaps the other axis to a nearby edge, so the peer can be tucked into a corner or a notch.
    /// </summary>
    public static Point Snap(MonitorRect[] mine, MonitorRect[] peer, Point proposed, int minOverlap = 64, int alignTolerance = 64)
    {
        if (mine.Length == 0 || peer.Length == 0) return proposed;

        // Candidates: for every (my monitor, peer monitor, side) the peer sits flush against that side.
        // The free axis is either the proposed position (clamped to keep some overlap) or aligned with
        // an edge of one of my monitors. Aligned variants are what let the peer drop into a notch, where
        // only the combination of both axes is free of overlap.
        var candidates = new List<(Point o, bool aligned)>();
        foreach (var A in mine)
            foreach (var B in peer)
                foreach (Dir side in Enum.GetValues<Dir>())
                {
                    var a = A.Bounds; var b = B.Bounds; var o = proposed;
                    bool vertical = side is Dir.Left or Dir.Right;
                    switch (side)
                    {
                        case Dir.Right: o.X = a.Right - b.X; break;
                        case Dir.Left: o.X = a.Left - b.Right; break;
                        case Dir.Down: o.Y = a.Bottom - b.Y; break;
                        default: o.Y = a.Top - b.Bottom; break;
                    }
                    int ov = Math.Min(minOverlap, vertical ? Math.Min(a.Height, b.Height) : Math.Min(a.Width, b.Width));
                    if (vertical) o.Y = Math.Clamp(o.Y, a.Top + ov - b.Bottom, Math.Max(a.Top + ov - b.Bottom, a.Bottom - ov - b.Y));
                    else o.X = Math.Clamp(o.X, a.Left + ov - b.Right, Math.Max(a.Left + ov - b.Right, a.Right - ov - b.X));
                    candidates.Add((o, false));

                    foreach (var A2 in mine)
                    {
                        var a2 = A2.Bounds;
                        int[] options = vertical
                            ? [a2.Top - b.Y, a2.Bottom - b.Bottom, a2.Bottom - b.Y, a2.Top - b.Bottom]
                            : [a2.Left - b.X, a2.Right - b.Right, a2.Right - b.X, a2.Left - b.Right];
                        foreach (var v in options)
                            candidates.Add((vertical ? new Point(o.X, v) : new Point(v, o.Y), true));
                    }
                }

        bool Valid(Point o) => !Overlaps(mine, peer, o) && new Layout(mine, peer, o).CrossingSegments(wormholes: false).Any();
        long Dist(Point p, Point q) => Sq(p.X - q.X) + Sq(p.Y - q.Y);

        var valid = candidates.Where(c => Valid(c.o)).Distinct().ToList();
        if (valid.Count == 0)
        {
            var u = Union(mine); var pb = Union(peer);
            return new Point(u.Right - pb.X, proposed.Y);
        }
        var best = valid.MinBy(c => Dist(c.o, proposed));

        // Nearby aligned position on the same side? Prefer it, so corners and edges line up when close.
        if (!best.aligned)
        {
            var near = valid
                .Where(c => c.aligned && (c.o.X == best.o.X || c.o.Y == best.o.Y))
                .Where(c => Math.Max(Math.Abs(c.o.X - best.o.X), Math.Abs(c.o.Y - best.o.Y)) <= alignTolerance)
                .OrderBy(c => Dist(c.o, best.o))
                .Take(1).ToList();
            if (near.Count == 1) best = near[0];
        }
        return best.o;
    }

    private static long Sq(long v) => v * v;

    /// <summary>
    /// Snaps one screen being dragged on its own: flush against a side of one of <paramref name="anchors"/>, sharing
    /// at least <paramref name="minOverlap"/> px of that edge, overlapping none of <paramref name="obstacles"/>, its
    /// other axis lined up with a nearby edge when one is within <paramref name="alignTolerance"/>. Returns the new
    /// top-left, or null when there is no such place.
    /// </summary>
    public static Point? SnapRect(Size size, IReadOnlyList<Rectangle> anchors, IReadOnlyList<Rectangle> obstacles, Point proposed, int alignTolerance, int minOverlap = 64)
    {
        var candidates = new List<(Point o, bool aligned)>();
        foreach (var a in anchors)
            foreach (Dir side in Enum.GetValues<Dir>())
            {
                bool vertical = side is Dir.Left or Dir.Right;
                var o = proposed;
                switch (side)
                {
                    case Dir.Right: o.X = a.Right; break;
                    case Dir.Left: o.X = a.Left - size.Width; break;
                    case Dir.Down: o.Y = a.Bottom; break;
                    default: o.Y = a.Top - size.Height; break;
                }
                int ov = Math.Min(minOverlap, vertical ? Math.Min(a.Height, size.Height) : Math.Min(a.Width, size.Width));
                if (vertical) o.Y = Math.Clamp(o.Y, a.Top + ov - size.Height, Math.Max(a.Top + ov - size.Height, a.Bottom - ov));
                else o.X = Math.Clamp(o.X, a.Left + ov - size.Width, Math.Max(a.Left + ov - size.Width, a.Right - ov));
                candidates.Add((o, false));
                foreach (var a2 in anchors)
                {
                    int[] options = vertical
                        ? [a2.Top, a2.Bottom - size.Height, a2.Bottom, a2.Top - size.Height]
                        : [a2.Left, a2.Right - size.Width, a2.Right, a2.Left - size.Width];
                    foreach (var v in options)
                    {
                        var c = vertical ? new Point(o.X, v) : new Point(v, o.Y);
                        // Aligned along the free axis, it must still share some edge with the anchor it is flush against.
                        int shared = vertical ? Math.Min(a.Bottom, c.Y + size.Height) - Math.Max(a.Top, c.Y)
                                              : Math.Min(a.Right, c.X + size.Width) - Math.Max(a.Left, c.X);
                        if (shared >= ov) candidates.Add((c, true));
                    }
                }
            }
        bool Free(Point o)
        {
            var r = new Rectangle(o, size);
            foreach (var b in obstacles)
            {
                var i = Rectangle.Intersect(r, b);
                if (i.Width > 0 && i.Height > 0) return false;
            }
            return true;
        }
        long Dist(Point p, Point q) => Sq(p.X - q.X) + Sq(p.Y - q.Y);
        var valid = candidates.Where(c => Free(c.o)).Distinct().ToList();
        if (valid.Count == 0) return null;
        var best = valid.MinBy(c => Dist(c.o, proposed));
        if (!best.aligned)
        {
            var near = valid
                .Where(c => c.aligned && (c.o.X == best.o.X || c.o.Y == best.o.Y))
                .Where(c => Math.Max(Math.Abs(c.o.X - best.o.X), Math.Abs(c.o.Y - best.o.Y)) <= alignTolerance)
                .OrderBy(c => Dist(c.o, best.o))
                .Take(1).ToList();
            if (near.Count == 1) best = near[0];
        }
        return best.o;
    }

    // ---- screens moved on their own --------------------------------------------------

    /// <summary>What a monitor's shift is stored under: its panel identity, or its Windows number when it has
    /// none (or shares it with an identical panel, both then told apart by number).</summary>
    public static string[] ScreenKeys(MonitorRect[] monitors) =>
        monitors.Select(m => m.Id == "" ? $"#{m.Number}"
            : monitors.Count(o => o.Id == m.Id) > 1 ? $"{m.Id}#{m.Number}" : m.Id).ToArray();

    /// <summary>Shifts as text, "key=dx,dy;..." (keys escaped), leaving out the ones that are zero.</summary>
    public static string FormatShifts(MonitorRect[] monitors, Point[]? shifts)
    {
        if (shifts == null) return "";
        var keys = ScreenKeys(monitors);
        return string.Join(";", keys.Select((k, i) => (k, s: i < shifts.Length ? shifts[i] : Point.Empty))
            .Where(x => x.s != Point.Empty)
            .Select(x => $"{Uri.EscapeDataString(x.k)}={x.s.X},{x.s.Y}"));
    }

    /// <summary>The shift of each monitor (zero for any not in the text); null when none is shifted.</summary>
    public static Point[]? ParseShifts(MonitorRect[] monitors, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var map = new Dictionary<string, Point>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            var xy = kv[1].Split(',');
            if (xy.Length == 2 && int.TryParse(xy[0], out int x) && int.TryParse(xy[1], out int y))
                map[Uri.UnescapeDataString(kv[0])] = new Point(x, y);
        }
        var keys = ScreenKeys(monitors);
        var shifts = keys.Select(k => map.TryGetValue(k, out var p) ? p : Point.Empty).ToArray();
        return shifts.Any(p => p != Point.Empty) ? shifts : null;
    }

    /// <summary>The monitors moved by their shifts (shifts may be null).</summary>
    public static MonitorRect[] Shift(MonitorRect[] monitors, Point[]? shifts) =>
        monitors.Select((m, i) => shifts != null && i < shifts.Length ? m.Offset(shifts[i]) : m).ToArray();

    // ---- screen setups --------------------------------------------------------------

    /// <summary>A monitor set as text, order-independent: "x,y,w,h#n@id;...".</summary>
    public static string MonitorSignature(IEnumerable<MonitorRect> monitors) =>
        string.Join(";", monitors.OrderBy(m => m.Bounds.Y).ThenBy(m => m.Bounds.X)
            .Select(m => $"{m.Bounds.X},{m.Bounds.Y},{m.Bounds.Width},{m.Bounds.Height}#{m.Number}@{m.Id}"));

    /// <summary>A fingerprint of where a PC's monitors stand (bounds only; 0 = none known). A placement is relative
    /// to the virtual-screen origin those bounds imply, so it means something only for the same fingerprint.</summary>
    public static uint ViewHash(IEnumerable<MonitorRect> monitors)
    {
        var sig = string.Join(";", monitors.Select(m => m.Bounds).OrderBy(b => b.Y).ThenBy(b => b.X)
            .Select(b => $"{b.X},{b.Y},{b.Width},{b.Height}"));
        if (sig == "") return 0;
        uint h = BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sig)), 0);
        return h == 0 ? 1 : h;
    }

    /// <summary>Identifies a desk: this PC's monitors, the other PC's name and its monitors. Placements are
    /// remembered per key (Settings.Placements). Before the other PC has said hello its part is empty, which
    /// is a key of its own; the real one takes over when the monitors arrive.</summary>
    public static string SetupKey(MonitorRect[] mine, string peerName, MonitorRect[] peer) =>
        $"{MonitorSignature(mine)}|{peerName}|{MonitorSignature(peer)}";

    /// <summary>True when both sides are known: this PC's monitors, the other PC's name and its monitors. Only
    /// complete setups are remembered; before hello the key is provisional.</summary>
    public static bool IsCompleteSetupKey(string key)
    {
        var parts = key.Split('|');
        return parts.Length == 3 && parts[0] != "" && parts[1] != "" && parts[2] != "";
    }

    /// <summary>The monitors of both sides back out of a key (the dialog draws remembered setups from it).</summary>
    public static bool TryParseSetupKey(string key, out MonitorRect[] mine, out string peerName, out MonitorRect[] peer)
    {
        mine = []; peer = []; peerName = "";
        var parts = key.Split('|');
        if (parts.Length != 3) return false;
        static MonitorRect[] Parse(string sig) => sig.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                var at = p.Split('@', 2);
                var np = at[0].Split('#');
                var a = np[0].Split(',');
                return (a, n: np.Length > 1 && int.TryParse(np[1], out var n) ? n : 0, id: at.Length > 1 ? at[1] : "");
            })
            .Where(x => x.a.Length >= 4 && x.a.All(v => int.TryParse(v, out _)))
            .Select(x => new MonitorRect(new Rectangle(int.Parse(x.a[0]), int.Parse(x.a[1]), int.Parse(x.a[2]), int.Parse(x.a[3])), x.n, x.id))
            .ToArray();
        mine = Parse(parts[0]); peerName = parts[1]; peer = Parse(parts[2]);
        return mine.Length > 0;
    }

    /// <summary>The placement of one desk carried to the next when a screen arrangement changes (a dock pulled out,
    /// a monitor unplugged): a panel on both sides of the change - the laptop's own, by EDID identity - stays where
    /// it physically is, so the other PC keeps standing where it stood beside that panel. Null when a side changed
    /// and no panel is shared to anchor it; the old placement then means nothing for the new desk.</summary>
    public static Point? CarryPlacement(Point origin, string fromKey, string toKey)
    {
        if (!TryParseSetupKey(fromKey, out var oldMine, out var oldName, out var oldPeer)
            || !TryParseSetupKey(toKey, out var newMine, out var newName, out var newPeer)
            || oldName != newName || oldPeer.Length == 0 || newPeer.Length == 0) return null;
        // A dock pulled out or plugged in, a monitor unplugged: one side's screens are the other's plus or minus some.
        // Screens swapped for others is another desk, where the laptop's panel - shared by every desk - stands
        // somewhere else: carrying by it put LU under RS's screen 5 at a new desk instead of beside it (2026-10-27).
        if (!Nested(oldMine, newMine) || !Nested(oldPeer, newPeer)) return null;
        // How far the shared panels moved. When they disagree (screens rearranged in Display settings), go by the
        // panels the other PC stood beside - it is still beside them - and then by what most panels say.
        static Point? Moved(MonitorRect[] from, MonitorRect[] to, Func<MonitorRect, bool> preferred)
        {
            if (MonitorSignature(from) == MonitorSignature(to)) return Point.Empty;
            var moves = new List<(Point d, bool preferred)>();
            foreach (var n in to)
            {
                if (n.Id == "") continue;
                foreach (var o in from)
                    if (o.Id == n.Id && o.Bounds.Size == n.Bounds.Size) { moves.Add((new Point(n.Bounds.X - o.Bounds.X, n.Bounds.Y - o.Bounds.Y), preferred(o))); break; }
            }
            if (moves.Count == 0) return null;
            var pool = moves.Any(m => m.preferred) ? moves.Where(m => m.preferred) : moves;
            return pool.GroupBy(m => m.d).OrderByDescending(g => g.Count()).First().Key;
        }
        var oldPeerRects = oldPeer.Select(m => Shifted(m.Bounds, origin)).ToArray();
        bool Touch(Rectangle a, Rectangle b)
        {
            var i = Rectangle.Intersect(Rectangle.Inflate(a, EdgeTolerance, EdgeTolerance), b);
            return i.Width > 0 && i.Height > 0;
        }
        // On both sides, the panels where the two PCs meet are the ones to go by.
        bool BesidePeer(MonitorRect m) => oldPeerRects.Any(p => Touch(m.Bounds, p));
        bool BesideMe(MonitorRect m) => oldMine.Any(o => Touch(Shifted(m.Bounds, origin), o.Bounds));
        if (Moved(oldMine, newMine, BesidePeer) is not Point dMine || Moved(oldPeer, newPeer, BesideMe) is not Point dPeer) return null;
        // Our coordinates moved by dMine; the other PC's origin moved by dPeer within its own.
        var carried = new Point(origin.X + dMine.X - dPeer.X, origin.Y + dMine.Y - dPeer.Y);
        // Still touching and clear of our screens: keep it exactly. Otherwise (it stood beside a monitor that is
        // gone) bring it to the nearest edge.
        if (!Overlaps(newMine, newPeer, carried) && new Layout(newMine, newPeer, carried).CrossingSegments(wormholes: false).Any()) return carried;
        return Snap(newMine, newPeer, carried);
    }

    /// <summary>
    /// A placement for a desk never seen in this exact form, from a remembered desk where all of today's panels (both
    /// PCs', by EDID identity) stood - even when they were plugged into the other PC then. The panels stay where they
    /// physically were, so each PC's panels tell how its coordinates sit in that desk's world, and the two together
    /// where the other PC stands now. RS and LU at the clinic: the two HP screens moved from LU to RS, and Glissando
    /// took it for a new desk and placed LU on top of RS's screens (2026-12-03). Every one of today's panels must be
    /// in the desk, each PC's panels where that PC has them now (relative to each other, within a few pixels), and
    /// the result usable (<see cref="IsUsable"/>) after at most a small snap. The most recently edited such desk wins; null when there is none.
    /// </summary>
    public static (Point Origin, string Key)? PlaceByPanels(IEnumerable<(string Key, Point Origin, string PeerShifts, string MyShifts, long Updated)> desks,
        MonitorRect[] mine, MonitorRect[] peer)
    {
        if (mine.Length == 0 || peer.Length == 0) return null;
        var now = mine.Concat(peer).ToArray();
        if (now.Any(m => m.Id == "") || now.Select(m => m.Id).Distinct().Count() != now.Length) return null;
        const int Slack = 32;
        foreach (var d in desks.OrderByDescending(d => d.Updated))
        {
            if (!TryParseSetupKey(d.Key, out var oldMine, out _, out var oldPeer) || oldPeer.Length == 0) continue;
            // Where every panel stood in that desk, in its PC's coordinates (screens moved on their own included).
            var world = new Dictionary<string, Rectangle>(StringComparer.Ordinal);
            bool ok = true;
            foreach (var m in Shift(oldMine, ParseShifts(oldMine, d.MyShifts)).Concat(Shift(oldPeer, ParseShifts(oldPeer, d.PeerShifts)).Select(m => m.Offset(d.Origin))))
                if (m.Id == "" || !world.TryAdd(m.Id, m.Bounds)) { ok = false; break; }
            if (!ok || now.Any(m => !world.TryGetValue(m.Id, out var w) || w.Size != m.Bounds.Size)) continue;
            // How far each PC's coordinates are from that world: one move for all of its panels.
            static Point? Move(MonitorRect[] side, Dictionary<string, Rectangle> world)
            {
                // Windows nudges screens a few pixels as they come and go, so the panels rarely agree exactly: the median.
                var moves = side.Select(m => new Point(world[m.Id].X - m.Bounds.X, world[m.Id].Y - m.Bounds.Y)).ToArray();
                var d = new Point(moves.Select(p => p.X).Order().ElementAt(moves.Length / 2), moves.Select(p => p.Y).Order().ElementAt(moves.Length / 2));
                return moves.All(p => Math.Abs(p.X - d.X) <= Slack && Math.Abs(p.Y - d.Y) <= Slack) ? d : null;
            }
            if (Move(mine, world) is not Point dMine || Move(peer, world) is not Point dPeer) continue;
            // A step left by that nudging (a pixel of overlap, a gap) is snapped away; a desk that put them far apart is not this one.
            var origin = MakeUsable(mine, peer, new Point(dPeer.X - dMine.X, dPeer.Y - dMine.Y));
            if (Math.Abs(origin.X - (dPeer.X - dMine.X)) <= Slack && Math.Abs(origin.Y - (dPeer.Y - dMine.Y)) <= Slack) return (origin, d.Key);
        }
        return null;
    }

    /// <summary>Two desks with the same physical screens on this PC and on the same other PC - the same panels
    /// by EDID identity, whatever their positions or numbers - which is what makes them candidates when the exact
    /// arrangement is not remembered. Where identities are missing (fake monitors, an EDID that could not be
    /// read) that side compares by size instead, so nothing is worse than before.</summary>
    public static bool SameScreens(string a, string b)
    {
        if (!TryParseSetupKey(a, out var am, out var an, out var ap) || !TryParseSetupKey(b, out var bm, out var bn, out var bp)) return false;
        return an == bn && SameSet(am, bm) && SameSet(ap, bp);
    }

    /// <summary>
    /// This PC's screens came back (from sleep, a dock, a lid opened) in an arrangement other than the one they
    /// had when last in use: the moves, by Windows screen number, that put them back. Windows woke on 2026-10-18
    /// with the laptop's own panel top right instead of under the big screens, and the other PC on the Screens tab
    /// beside nothing. Only when the set of screens changed since <paramref name="previousKey"/> - a rearrangement
    /// of the same screens is the user's doing and stays - and every screen is known by its EDID identity and
    /// still has its size. The desk last in use with exactly these screens decides; null when it already matches.
    /// </summary>
    public static (int Number, Point TopLeft)[]? ArrangementToRestore(IEnumerable<(string Key, long Used)> desks, MonitorRect[] mine, string previousKey)
    {
        if (mine.Length == 0 || mine.Any(m => m.Id == "") || mine.Select(m => m.Id).Distinct().Count() != mine.Length) return null;
        if (!TryParseSetupKey(previousKey, out var before, out _, out _) || SameSet(before, mine)) return null;
        var last = desks
            .Select(d => (d.Used, Mine: TryParseSetupKey(d.Key, out var m, out _, out _) ? m : []))
            .Where(d => SameSet(d.Mine, mine) && mine.All(n => d.Mine.Any(o => o.Id == n.Id && o.Bounds.Size == n.Bounds.Size)))
            .OrderByDescending(d => d.Used)
            .Select(d => d.Mine)
            .FirstOrDefault();
        if (last == null) return null;
        // Positions relative to each arrangement's own top-left, so a shifted origin alone is no change.
        static Point Corner(MonitorRect[] r) => new(r.Min(m => m.Bounds.X), r.Min(m => m.Bounds.Y));
        Point now = Corner(mine), then = Corner(last);
        var moves = mine.Select(n =>
        {
            var o = last.First(m => m.Id == n.Id).Bounds;
            return (n.Number, TopLeft: new Point(o.X - then.X + now.X, o.Y - then.Y + now.Y), Moved: o.X - then.X != n.Bounds.X - now.X || o.Y - then.Y != n.Bounds.Y - now.Y);
        }).ToArray();
        return moves.Any(m => m.Moved) ? moves.Select(m => (m.Number, m.TopLeft)).ToArray() : null;
    }

    /// <summary>Which desk a placement belongs to, as the two PCs can compare it: the physical screens on both sides
    /// (EDID identity, or the size where there is none), not where they stand or how Windows numbers them, so a
    /// renumbered or nudged screen is still the same desk. <paramref name="asPeer"/> reads the key from the other
    /// PC's side, so both PCs get the same number for one desk. 0 when the key is not a complete desk.
    /// <para>LU, with one screen, is at the same "arrangement" at every desk; it filed the clinic lab's placement
    /// under the clinic office and sent it back with the lab's newer edit time, which RS took (2026-10-30). RS's
    /// screens tell the two desks apart at once.</para></summary>
    public static uint DeskPrint(string key, bool asPeer = false)
    {
        if (!IsCompleteSetupKey(key) || !TryParseSetupKey(key, out var mine, out _, out var peer) || peer.Length == 0) return 0;
        static string Side(MonitorRect[] r) => string.Join(",", r.Select(m => m.Id != "" ? m.Id : $"{m.Bounds.Width}x{m.Bounds.Height}").OrderBy(k => k, StringComparer.Ordinal));
        var sig = asPeer ? $"{Side(peer)}|{Side(mine)}" : $"{Side(mine)}|{Side(peer)}";
        uint h = BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sig)), 0);
        return h == 0 ? 1 : h;
    }

    /// <summary>One set of screens within the other, by EDID identity. True where identities are missing.</summary>
    private static bool Nested(MonitorRect[] x, MonitorRect[] y)
    {
        if (x.Any(m => m.Id == "") || y.Any(m => m.Id == "")) return true;
        var a = x.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var b = y.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        return a.IsSubsetOf(b) || b.IsSubsetOf(a);
    }

    private static bool SameSet(MonitorRect[] x, MonitorRect[] y)
    {
        if (x.Length != y.Length) return false;
        bool ids = x.All(m => m.Id != "") && y.All(m => m.Id != "");
        IEnumerable<string> Keys(MonitorRect[] r) => r.Select(m => ids ? m.Id : $"{m.Bounds.Width}x{m.Bounds.Height}").OrderBy(k => k, StringComparer.Ordinal);
        return Keys(x).SequenceEqual(Keys(y));
    }

    /// <summary>
    /// The remembered desk for this PC's screens while the other PC is not linked. Its monitor list is then
    /// whatever it had at the last desk, so the full key points at a desk that is not this one: on 2026-10-05
    /// LU came home to its four screens still holding RS's three office screens, found no such desk, and
    /// carried the office placement home. This PC's own screens say which desk it is at; the other PC's side
    /// comes from that desk until its hello brings the real one. This exact arrangement wins over the same
    /// panels moved, a named desk over an unnamed one, then the most recently edited. Null when none matches.
    /// </summary>
    public static string? DeskForMyScreens(IEnumerable<(string Key, string Name, long Updated)> desks, MonitorRect[] mine, string peerName)
    {
        string sig = MonitorSignature(mine);
        return desks
            .Where(d => IsCompleteSetupKey(d.Key) && TryParseSetupKey(d.Key, out var m, out var n, out _)
                        && (peerName == "" || n == peerName) && SameSet(m, mine))
            .OrderByDescending(d => d.Key.Split('|')[0] == sig)
            .ThenByDescending(d => d.Name != "")
            .ThenByDescending(d => d.Updated)
            .Select(d => d.Key)
            .FirstOrDefault();
    }

    /// <summary>A setup key in words, for the settings dialog.</summary>
    public static string DescribeSetup(string key, string peerNameNow)
    {
        var parts = key.Split('|');
        static string Side(string sig)
        {
            var sizes = sig.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('#')[0].Split(','))
                .Where(a => a.Length >= 4)
                .Select(a => $"{a[2]}x{a[3]}").ToArray();
            return sizes.Length == 0 ? "screens unknown" : sizes.Length == 1 ? sizes[0] : $"{sizes.Length} screens ({string.Join(", ", sizes)})";
        }
        string name = parts.Length > 1 && parts[1] != "" ? parts[1] : (string.IsNullOrEmpty(peerNameNow) ? "other PC" : peerNameNow);
        return $"this PC {Side(parts[0])} - {name} {(parts.Length > 2 ? Side(parts[2]) : "screens unknown")}";
    }

    // ---- this PC's monitors -------------------------------------------------------

    /// <summary>This PC's monitors relative to the virtual screen's top-left, numbered as in Display settings.</summary>
    public static MonitorRect[] MyMonitors()
    {
        // GLISSANDO_FAKE_MONITORS="x,y,w,h;x,y,w,h" previews a layout on a single-screen machine.
        var fake = Environment.GetEnvironmentVariable("GLISSANDO_FAKE_MONITORS");
        if (!string.IsNullOrWhiteSpace(fake))
        {
            var rects = fake.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(r => r.Split(',').Select(int.Parse).ToArray())
                .Select(a => new Rectangle(a[0], a[1], a[2], a[3])).ToArray();
            int minX = rects.Min(r => r.X), minY = rects.Min(r => r.Y);
            return rects.Select((r, i) => new MonitorRect(new Rectangle(r.X - minX, r.Y - minY, r.Width, r.Height), i + 1)).ToArray();
        }
        var v = Native.VirtualScreen();
        var ids = MonitorIdentity.Query();
        var shown = SettingsNumbers();
        var screens = LiveScreens();
        // Screens turned off with their button stay in Windows' layout: they are left out as if unplugged.
        uint off = OffScreens();
        var on = screens.Where(s => (off & DisplayBit(s.device)) == 0).ToList();
        if (on.Count > 0) screens = on;
        var list = screens
            .Select((s, i) => new MonitorRect(
                new Rectangle(s.bounds.X - v.X, s.bounds.Y - v.Y, s.bounds.Width, s.bounds.Height),
                DisplayNumber(s.device, i + 1),
                ids.TryGetValue(s.device, out var info) ? info.Id : "",
                shown.TryGetValue(s.device, out var n) ? n : 0))
            .ToArray();
        return list.Length > 0 ? list : [new MonitorRect(new Rectangle(0, 0, v.Width, v.Height), 1)];
    }

    /// <summary>The monitors straight from Windows (EnumDisplayMonitors) rather than WinForms' Screen.AllScreens,
    /// which is a cache refreshed by a display-change notice that a tray app with no visible window does not
    /// always get: the other PC kept reporting one monitor of four for hours after waking (2026-09-24).</summary>
    private static List<(Rectangle bounds, string device)> LiveScreens()
    {
        var list = new List<(Rectangle, string)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(h, ref mi))
                list.Add((Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom), mi.szDevice ?? ""));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>The screens DalSegno found turned off although Windows still counts them (a DisplayPort screen
    /// switched off with its button stays in the layout, 2026-11-02): bit n-1 for \\.\DISPLAYn, from the
    /// "DalSegno.OffScreens" property of DalSegno's hidden script window. 0 without DalSegno.</summary>
    public static uint OffScreens()
    {
        IntPtr h = IntPtr.Zero;
        var title = new System.Text.StringBuilder(512);
        while ((h = FindWindowExW(IntPtr.Zero, h, "AutoHotkey", null)) != IntPtr.Zero)
        {
            title.Clear();
            GetWindowTextW(h, title, title.Capacity);
            var t = title.ToString();
            // "...\DalSegno.ahk - AutoHotkey v2..." or the release's DalSegno.exe; not DalSegnoPower/DalSegnoProbe
            if (t.Contains(@"\DalSegno.ahk", StringComparison.OrdinalIgnoreCase) || t.Contains(@"\DalSegno.exe", StringComparison.OrdinalIgnoreCase))
                return (uint)(long)GetPropW(h, "DalSegno.OffScreens");
        }
        return 0;
    }

    private static uint DisplayBit(string deviceName)
    {
        int n = DisplayNumber(deviceName, 0);
        return n >= 1 && n <= 32 ? 1u << (n - 1) : 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder text, int max);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetPropW(IntPtr hWnd, string name);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    /// <summary>The virtual screen this PC's monitor coordinates are relative to (fake layouts have none).</summary>
    public static Rectangle MyVirtualScreen()
    {
        var fake = Environment.GetEnvironmentVariable("GLISSANDO_FAKE_MONITORS");
        if (!string.IsNullOrWhiteSpace(fake)) return new Rectangle(Point.Empty, Union(MyMonitors()).Size);
        return Native.VirtualScreen();
    }

    private static Size DefaultPeerSize(MonitorRect[] mine)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GLISSANDO_FAKE_MONITORS")))
        {
            var primary = Screen.PrimaryScreen?.Bounds.Size ?? Size.Empty;
            if (!primary.IsEmpty) return primary;
        }
        return mine.Length > 0 ? mine.MaxBy(m => (long)m.Bounds.Width * m.Bounds.Height).Bounds.Size : new Size(1920, 1080);
    }

    /// <summary>The numbers Display settings shows, by device name: the active paths in QueryDisplayConfig's
    /// order, 1 up. Not the n of \\.\DISPLAYn - on the laptop at the desk 1 is DISPLAY4, then DISPLAY1-3
    /// (2026-11-02). Empty when Windows will not tell.</summary>
    private static Dictionary<string, int> SettingsNumbers()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        const uint QDC_ONLY_ACTIVE_PATHS = 2;
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return map;
        var paths = new byte[np * 72];
        var modes = new byte[nm * 64];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;
        for (int i = 0; i < np; i++)
        {
            // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME for the path's source: adapter LUID + source id.
            var req = new byte[84];
            BitConverter.GetBytes(1u).CopyTo(req, 0);
            BitConverter.GetBytes(84u).CopyTo(req, 4);
            Array.Copy(paths, i * 72, req, 8, 8);
            Array.Copy(paths, i * 72 + 8, req, 16, 4);
            if (DisplayConfigGetDeviceInfo(req) != 0) continue;
            var name = System.Text.Encoding.Unicode.GetString(req, 20, 64).TrimEnd('\0');
            if (name != "" && !map.ContainsKey(name)) map[name] = map.Count + 1;   // a clone shares its source
        }
        return map;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, byte[] paths, ref uint numModes, byte[] modes, IntPtr topology);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(byte[] request);

    /// <summary>"\\.\DISPLAY3" -> 3.</summary>
    private static int DisplayNumber(string deviceName, int fallback)
    {
        int i = deviceName.Length;
        while (i > 0 && char.IsDigit(deviceName[i - 1])) i--;
        return i < deviceName.Length && int.TryParse(deviceName.AsSpan(i), out int n) ? n : fallback;
    }

    /// <summary>Builds the layout for this PC from settings: my monitors, the peer's last known monitors, and the stored origin.</summary>
    public static Layout FromSettings(Settings s)
    {
        var mine = MyMonitors();
        var peer = s.OtherMonitorList;
        if (peer.Length == 0)
        {
            // Nothing known about the other PC yet: assume one screen like our primary one,
            // not a copy of our whole multi-monitor desktop.
            var size = s.OtherScreen.IsEmpty ? DefaultPeerSize(mine) : s.OtherScreen;
            peer = [new MonitorRect(new Rectangle(Point.Empty, size), 0)];
        }
        var mineShift = ParseShifts(mine, s.MyShifts);
        var peerShift = ParseShifts(peer, s.PeerShifts);
        Point origin;
        if (s.PeerX is int x && s.PeerY is int y)
        {
            origin = new Point(x, y);
        }
        else
        {
            // Never placed: put the other PC to the right, level with our biggest monitor, flush against an edge.
            var anchor = mine.MaxBy(m => (long)m.Bounds.Width * m.Bounds.Height).Bounds;
            var peerBounds = Union(peer);
            var proposed = new Point(Union(mine).Right - peerBounds.X, anchor.Top + (anchor.Height - peerBounds.Height) / 2 - peerBounds.Y);
            origin = Snap(Shift(mine, mineShift), Shift(peer, peerShift), proposed);
        }
        return new Layout(mine, peer, origin, mineShift, peerShift);
    }
}
