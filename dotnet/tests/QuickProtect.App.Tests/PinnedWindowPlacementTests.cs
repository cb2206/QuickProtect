using Avalonia;
using QuickProtect.App.Services;
using QuickProtect.Core.Models;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>A pinned window reopens where it was, and always with the whole window on a display.</summary>
public class PinnedWindowPlacementTests
{
    private static readonly PinnedWindowGeometry.Size Size = new(400, 225);
    /// <summary>The primary display, above a 40 px taskbar.</summary>
    private static readonly (PixelRect, double) Primary = (new PixelRect(0, 0, 1920, 1040), 1);
    /// <summary>A second display on the right at 200 %: the window has 800 × 450 pixels there.</summary>
    private static readonly (PixelRect, double) Right = (new PixelRect(1920, 0, 3840, 2080), 2);

    private static PixelPoint Place(int x, int y, params (PixelRect, double)[] displays)
        => PinnedWindowManager.OnScreen(new PixelPoint(x, y), Size, displays);

    [Fact]
    public void Position_on_a_display_is_kept()
    {
        Assert.Equal(new PixelPoint(100, 200), Place(100, 200, Primary, Right));
        Assert.Equal(new PixelPoint(3000, 1500), Place(3000, 1500, Primary, Right));
    }

    [Fact]
    public void Position_on_a_display_that_is_gone_moves_onto_the_primary_one()
        => Assert.Equal(new PixelPoint(1920 - 400, 1040 - 225), Place(3000, 1500, Primary));

    [Fact]
    public void A_display_left_of_the_primary_one_has_negative_positions()
    {
        var left = (new PixelRect(-1920, 0, 1920, 1080), 1.0);
        Assert.Equal(new PixelPoint(-1000, 50), Place(-1000, 50, Primary, left));
        Assert.Equal(new PixelPoint(0, 50), Place(-1000, 50, Primary));
    }

    [Fact]
    public void A_window_over_the_edge_is_pulled_onto_the_display_it_is_mostly_on()
    {
        Assert.Equal(new PixelPoint(1520, 100), Place(1600, 100, Primary));
        // 80 px of it on the primary display, the rest on the right one.
        Assert.Equal(new PixelPoint(1920, 100), Place(1840, 100, Primary, Right));
        // The second display's scaling counts: 800 px wide there.
        Assert.Equal(new PixelPoint(5760 - 800, 2080 - 450), Place(5500, 2000, Primary, Right));
    }

    [Fact]
    public void A_window_larger_than_the_display_keeps_its_header_in_sight()
    {
        var small = (new PixelRect(100, 50, 300, 200), 1.0);
        Assert.Equal(new PixelPoint(100, 50), Place(150, 90, small));
    }

    [Fact]
    public void Without_any_known_display_the_position_stays()
        => Assert.Equal(new PixelPoint(3000, 1500), Place(3000, 1500));
}
