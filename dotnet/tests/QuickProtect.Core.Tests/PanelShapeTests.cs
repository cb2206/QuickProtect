using QuickProtect.Core.Models;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>Port of the shape tests in the macOS <c>PanelPlacementTests</c>.</summary>
public class PanelShapeTests
{
    private static readonly GridSize Minimum = new(400, 300);

    private static GridLayout Fit(int count, GridSize requested, double chrome, double aspect = 16.0 / 9.0)
        => new(Enumerable.Range(0, count).Select(i => new GridLayout.Item($"c{i}", aspect)).ToList(), GridMode.Fit,
               requested with { Height = requested.Height - chrome });

    [Theory]
    [InlineData(1920, 1050, 898, 561)]
    [InlineData(1470, 923, 737, 461)]
    [InlineData(5120, 2880, 1400, 900)] // no larger than this
    public void First_size_is_a_quarter_of_the_screen(double w, double h, double width, double height)
        => Assert.Equal(new GridSize(width, height), PanelShape.DefaultSize(new GridSize(w, h)));

    /// <summary>The reported case: zooming the panel on a 1920×1080 screen shows all four cameras, edge to edge.</summary>
    [Fact]
    public void Shape_trims_the_bars_beside_the_cameras()
    {
        var requested = new GridSize(1920, 1050);
        var size = PanelShape.ShapedSize(requested, 71, Fit(4, requested, 71), Minimum);
        Assert.InRange(size.Height, 1049, 1050);
        Assert.InRange(size.Width, 1733, 1743);
    }

    [Fact]
    public void Shaping_a_shaped_panel_changes_nothing()
    {
        var requested = new GridSize(1200, 500);
        var once = PanelShape.ShapedSize(requested, 71, Fit(5, requested, 71), Minimum);
        var twice = PanelShape.ShapedSize(once, 71, Fit(5, once, 71), Minimum);
        Assert.InRange(twice.Width - once.Width, -1, 1);
        Assert.InRange(twice.Height - once.Height, -1, 1);
    }

    [Fact]
    public void Shape_respects_the_minimum_and_leaves_scrolling_or_empty_grids_alone()
    {
        var requested = new GridSize(900, 420);
        Assert.Equal(400, PanelShape.ShapedSize(requested, 71, Fit(1, requested, 71, 0.6), Minimum).Width);
        foreach (var count in new[] { 0, 60 })
            Assert.Equal(requested, PanelShape.ShapedSize(requested, 71, Fit(count, requested, 71), Minimum));
    }

    [Fact]
    public void Resized_frame_keeps_the_top_left_corner_on_screen()
    {
        var screen = new GridRect(0, 0, 1920, 1050);
        Assert.Equal(new GridRect(100, 250, 700, 400),
            PanelShape.ResizedFrame(new GridRect(100, 250, 800, 600), new GridSize(700, 400), screen));
        Assert.Equal(new GridRect(920, 150, 1000, 900),
            PanelShape.ResizedFrame(new GridRect(1500, 750, 400, 300), new GridSize(1000, 900), screen));
    }

    /// <summary>
    /// Mixed shapes, seen on screen: the panel was shaped to one split, and the
    /// grid then preferred another inside it, with bars above and below.
    /// </summary>
    [Fact]
    public void Shaped_panel_has_no_bars_with_mixed_camera_shapes()
    {
        const double wide = 16.0 / 9.0, chrome = 74.5;
        var items = new[] { wide, wide, wide, wide, 0.75, 2560.0 / 720 }
            .Select((aspect, i) => new GridLayout.Item($"c{i}", aspect)).ToList();
        GridLayout Layout(GridSize size)
            => new(items, GridMode.Featured, size with { Height = size.Height - chrome }, "c3");

        var size = PanelShape.SettledSize(new GridSize(700, 400),
            s => PanelShape.ShapedSize(s, chrome, Layout(s), Minimum));

        Assert.InRange(Layout(size).HuggingSize.Height - (size.Height - chrome), -3, 3);
        Assert.InRange(Layout(size).HuggingSize.Width - size.Width, -3, 3);
    }

    [Fact]
    public void Settled_size_stops_when_nothing_settles()
    {
        var calls = 0;
        PanelShape.SettledSize(new GridSize(1000, 1000), size =>
        {
            calls++;
            return size with { Width = size.Width - 50 };
        });
        Assert.Equal(4, calls);
    }

    [Fact]
    public void A_size_the_window_went_back_to_by_itself_is_not_the_users_choice()
    {
        GridSize requested = new(958, 700), shaped = new(808, 700);
        PanelShape.SizeChange Compare(GridSize size, bool byHand) => PanelShape.Compare(size, shaped, requested, byHand);

        Assert.Equal(PanelShape.SizeChange.None, Compare(new(809, 700), byHand: false));
        // Hyprland's rounding at 125 %.
        Assert.Equal(PanelShape.SizeChange.None, Compare(new(808, 701.6), byHand: false));
        Assert.Equal(PanelShape.SizeChange.Chosen, Compare(new(900, 700), byHand: false));
        // A tiled window: asking for the shape again would go on forever.
        Assert.Equal(PanelShape.SizeChange.WentBack, Compare(requested, byHand: false));
        // The same drag as last time ends at the same size, and is shaped again.
        Assert.Equal(PanelShape.SizeChange.Chosen, Compare(requested, byHand: true));
        // Moved, not resized.
        Assert.Equal(PanelShape.SizeChange.None, Compare(shaped, byHand: true));
    }

    /// <summary>The overlay opens on whichever display has the focus, a small one too.</summary>
    [Theory]
    [InlineData(968, 668, 960, 520, 960, 520)]
    [InlineData(968, 400, 960, 520, 960, 400)]
    [InlineData(600, 400, 960, 520, 600, 400)]
    public void Panel_is_no_larger_than_the_room_its_display_has(double w, double h, double roomW, double roomH, double fitW, double fitH)
    {
        Assert.Equal(new GridSize(fitW, fitH), PanelShape.Within(new GridSize(w, h), new GridSize(roomW, roomH), Minimum));
    }

    /// <summary>
    /// The reported case: a panel of 968×668 on a laptop at 200 % filled a virtual
    /// 1920×1080 display at 125 %, as the app is drawn at 200 % there too.
    /// </summary>
    [Fact]
    public void Panel_is_equally_large_on_a_display_of_another_scale()
    {
        var size = PanelShape.Within(PanelShape.Scaled(new GridSize(968, 668), 1.25 / 2), new GridSize(960, 524), Minimum);
        Assert.Equal(new GridSize(605, 417.5), size);
    }

    /// <summary>The window wouldn't get any smaller, and its real size would then pass for one the user chose.</summary>
    [Fact]
    public void Small_panel_keeps_to_the_minimum_on_a_display_of_another_scale()
    {
        var size = PanelShape.Within(PanelShape.Scaled(new GridSize(500, 320), 1.25 / 2), new GridSize(960, 524), Minimum);
        Assert.Equal(Minimum, size);
    }
}
