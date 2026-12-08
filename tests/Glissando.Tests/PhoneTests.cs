using System.Drawing;
using Glissando.Phone;
using Xunit;

namespace Glissando.Tests;

public class PhoneTests
{
    // Two screens side by side: 1 at the left, 2 at the right.
    private static readonly MonitorRect[] Two =
    [
        new(new Rectangle(0, 0, 1920, 1080), 1),
        new(new Rectangle(1920, 0, 2560, 1440), 2),
    ];

    [Fact]
    public void Crosses_at_the_outer_right_edge_with_the_position_along_it()
    {
        var c = PhoneLink.FindCrossing(Two, 0, Dir.Right, new Point(4479, 720), 5, 0, out var from);
        Assert.NotNull(c);
        Assert.Equal(Dir.Right, c!.Value.Dir);
        Assert.Equal(Two[1].Bounds, from);
        Assert.InRange(c.Value.Target.X, 32700, 32800);   // halfway down screen 2
    }

    [Fact]
    public void The_seam_between_my_own_screens_never_leads_to_the_phone()
    {
        Assert.Null(PhoneLink.FindCrossing(Two, 0, Dir.Right, new Point(1919, 500), 5, 0, out _));
        Assert.Null(PhoneLink.FindCrossing(Two, 1, Dir.Right, new Point(1919, 500), 5, 0, out _));
    }

    [Fact]
    public void Only_the_chosen_screen_and_only_toward_the_edge()
    {
        Assert.Null(PhoneLink.FindCrossing(Two, 1, Dir.Left, new Point(1920, 500), -5, 0, out _));   // screen 2's left is the seam
        Assert.NotNull(PhoneLink.FindCrossing(Two, 1, Dir.Left, new Point(0, 500), -5, 0, out _));
        Assert.Null(PhoneLink.FindCrossing(Two, 1, Dir.Left, new Point(0, 500), 5, 0, out _));       // moving away
        Assert.Null(PhoneLink.FindCrossing(Two, 2, Dir.Left, new Point(0, 500), -5, 0, out _));      // another screen
    }

    [Fact]
    public void Below_screen_one_leaves_through_its_bottom()
    {
        var c = PhoneLink.FindCrossing(Two, 1, Dir.Down, new Point(0, 1079), 0, 3, out _);
        Assert.NotNull(c);
        Assert.Equal(0, c!.Value.Target.X);
    }

    [Fact]
    public void Coming_back_lands_on_the_same_edge_travelling_away_from_the_phone()
    {
        var r = Two[1].Bounds;
        var back = PhoneLink.ReturnCrossing(r, Dir.Right, 65535);
        Assert.Equal(Dir.Left, back.Dir);
        Assert.Equal(new Point(r.Right - 1, r.Bottom - 1), back.Target);
        var top = PhoneLink.ReturnCrossing(Two[0].Bounds, Dir.Up, 0);
        Assert.Equal(Dir.Down, top.Dir);
        Assert.Equal(new Point(0, 0), top.Target);
    }

    [Fact]
    public void A_dropped_phone_avoids_the_edge_the_other_PC_stands_against()
    {
        MonitorRect[] peer = [new(new Rectangle(4480, 0, 1920, 1080), 1)];   // the other PC to the right of screen 2
        var near = new Point(4600, 700);
        Assert.Equal((Dir.Right, 2), PlacementCanvas.NearestFreeEdge(Two, near));
        var place = PlacementCanvas.NearestFreeEdge(Two, near, peer);
        Assert.NotNull(place);
        Assert.NotEqual((Dir.Right, 2), place!.Value);
    }

    [Fact]
    public void A_new_phone_goes_on_the_far_side_from_the_other_PC()
    {
        MonitorRect[] right = [new(new Rectangle(4480, 0, 1920, 1080), 1)];
        Assert.Equal((Dir.Left, 1), PlacementCanvas.FirstPhonePlace(Two, right));
        MonitorRect[] left = [new(new Rectangle(-1920, 0, 1920, 1080), 1)];
        Assert.Equal((Dir.Right, 2), PlacementCanvas.FirstPhonePlace(Two, left));
        Assert.Equal((Dir.Right, 2), PlacementCanvas.FirstPhonePlace(Two, []));
    }

    [Fact]
    public void Two_satellites_at_one_edge_split_it_and_come_back_where_they_went()
    {
        var r = Two[1].Bounds;   // screen 2, 1440 high: the top half leads to the first, the bottom half to the second
        var upper = new Point(4479, 360);
        Assert.NotNull(PhoneLink.FindCrossing(Two, 2, Dir.Right, upper, 5, 0, out _, 0, 2));
        Assert.Null(PhoneLink.FindCrossing(Two, 2, Dir.Right, upper, 5, 0, out _, 1, 2));
        var lower = PhoneLink.FindCrossing(Two, 2, Dir.Right, new Point(4479, 1080), 5, 0, out var from, 1, 2);
        Assert.NotNull(lower);
        Assert.InRange(lower!.Value.Target.X, 32700, 32900);   // halfway down the bottom half
        var back = PhoneLink.ReturnCrossing(from, Dir.Right, lower.Value.Target.X, 1, 2);
        Assert.Equal(Dir.Left, back.Dir);
        Assert.InRange(back.Target.Y, 1078, 1082);
        Assert.Equal(PhoneLink.ReturnCrossing(r, Dir.Right, 0, 1, 2).Target.Y, PhoneLink.ReturnCrossing(r, Dir.Right, 65535, 0, 2).Target.Y);
    }

    [Fact]
    public void Satellites_at_the_same_edge_get_parts_in_order()
    {
        var a = new SatelliteScreen { Edge = Dir.Right, Monitor = 2 };
        var b = new SatelliteScreen { Edge = Dir.Left, Monitor = 1 };
        var c = new SatelliteScreen { Edge = Dir.Right, Monitor = 2 };
        var all = new List<SatelliteScreen> { a, b, c };
        Assert.Equal((0, 2), PlacementCanvas.SegmentOf(all, a));
        Assert.Equal((0, 1), PlacementCanvas.SegmentOf(all, b));
        Assert.Equal((1, 2), PlacementCanvas.SegmentOf(all, c));
        var top = PlacementCanvas.PhoneBox(Two[1].Bounds, Dir.Right, 0, 2);
        var bottom = PlacementCanvas.PhoneBox(Two[1].Bounds, Dir.Right, 1, 2);
        Assert.True(top.Bottom <= bottom.Top);
    }

    [Fact]
    public void Old_settings_with_one_phone_become_one_satellite()
    {
        var path = Path.Combine(Path.GetTempPath(), $"glissando-test-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{ \"PhoneEnabled\": true, \"PhoneEdge\": \"left\", \"PhoneMonitor\": 2 }");
        try
        {
            var s = Settings.Load(path);
            var only = Assert.Single(s.Satellites);
            Assert.Equal(Dir.Left, only.Edge);
            Assert.Equal(2, only.Monitor);
            Assert.False(s.PhoneEnabled);
            var copy = s.Clone();
            copy.Satellites[0].Edge = Dir.Up;
            Assert.Equal(Dir.Left, s.Satellites[0].Edge);   // the dialog's copy is its own
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_phone_can_be_dropped_under_one_of_the_other_PCs_screens()
    {
        MonitorRect[] peer = [new(new Rectangle(-1920, 0, 1920, 1080), 2)];   // the other PC's screen 2, left of mine
        Assert.Equal((Dir.Down, 2, true), PlacementCanvas.NearestPhonePlace(Two, peer, new Point(-960, 1300)));
        Assert.Equal((Dir.Right, 2, false), PlacementCanvas.NearestPhonePlace(Two, peer, new Point(4700, 700)));
        // Where the two PCs meet is neither's: dropped right on that seam, it goes to a free edge instead.
        var seam = PlacementCanvas.NearestPhonePlace(Two, peer, new Point(0, 540));
        Assert.NotNull(seam);
        Assert.False(seam!.Value.Edge == Dir.Left && !seam.Value.OnPeer);
        Assert.False(seam.Value.Edge == Dir.Right && seam.Value.OnPeer);
    }

    [Fact]
    public void An_unknown_other_PC_takes_no_phone()
    {
        MonitorRect[] unknown = [new(new Rectangle(-1920, 0, 1920, 1080), 0)];
        Assert.False(PlacementCanvas.NearestPhonePlace(Two, unknown, new Point(-960, 1300))!.Value.OnPeer);
    }

    [Fact]
    public void Nv12_limited_range_turns_into_black_white_and_red()
    {
        // 4x2 picture: Y plane (stride 4, 2 rows), then one row of interleaved U/V for the two 2x2 blocks.
        // Left block black (16) and white (235) on grey chroma; right block BT.709 red (Y 63, U 102, V 240).
        byte[] nv12 =
        [
            16, 235, 63, 63,
            16, 235, 63, 63,
            128, 128, 102, 240,
        ];
        var px = H264Decoder.Nv12ToBgra(nv12, 4, 2, 4, 2);
        Assert.Equal(0xFF000000u, px[0]);
        Assert.Equal(0xFFFFFFFFu, px[1]);
        uint red = px[2];
        Assert.True(((red >> 16) & 0xFF) >= 250, $"R of {red:X8}");
        Assert.True(((red >> 8) & 0xFF) <= 5, $"G of {red:X8}");
        Assert.True((red & 0xFF) <= 5, $"B of {red:X8}");
    }
}
