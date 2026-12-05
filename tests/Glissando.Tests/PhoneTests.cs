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
}
