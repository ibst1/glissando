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
