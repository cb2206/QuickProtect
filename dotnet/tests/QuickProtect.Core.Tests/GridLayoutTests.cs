using System.Diagnostics;
using QuickProtect.Core.Models;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>Port of the macOS <c>GridLayoutTests</c>.</summary>
public class GridLayoutTests
{
    private const double Wide = 16.0 / 9.0;
    private const double Gap = GridLayout.Spacing;

    private static List<GridLayout.Item> Items(int count, double aspect = Wide, int span = 2)
        => Enumerable.Range(0, count).Select(i => new GridLayout.Item($"c{i}", aspect, span)).ToList();

    private static void AssertSound(GridLayout layout, int count, GridSize viewport)
    {
        Assert.Equal(count, layout.Frames.Count);
        var frames = layout.Frames.Values.ToList();
        for (var i = 0; i < frames.Count; i++)
        {
            var a = frames[i];
            Assert.True(a.X >= 0 && a.Y >= 0, $"{a} starts outside");
            Assert.True(a.Right <= viewport.Width + 0.5, $"{a} is wider than {viewport}");
            Assert.True(a.Bottom <= layout.ContentSize.Height + 0.5, $"{a} is below the content");
            foreach (var b in frames.Skip(i + 1))
                Assert.False(a.X + 0.1 < b.Right - 0.1 && b.X + 0.1 < a.Right - 0.1
                             && a.Y + 0.1 < b.Bottom - 0.1 && b.Y + 0.1 < a.Bottom - 0.1, $"{a} overlaps {b}");
        }
    }

    private static void Near(double expected, double actual, double tolerance, string? what = null)
        => Assert.True(Math.Abs(expected - actual) <= tolerance, $"{what} expected {expected} ± {tolerance}, got {actual}");

    // MARK: - Fit

    /// <summary>The reported case: four cameras on a full 1920×1080 screen.</summary>
    [Fact]
    public void Four_cameras_fill_a_full_HD_screen_as_two_by_two()
    {
        var screen = new GridSize(1920, 1080);
        var layout = new GridLayout(Items(4), GridMode.Fit, screen);
        AssertSound(layout, 4, screen);
        Assert.False(layout.Scrolls);
        var first = layout.Frames["c0"];
        Near(955, first.Width, 4);
        Near(537, first.Height, 2);
        Assert.True(layout.Frames["c3"].X > first.Right);
        Assert.True(layout.Frames["c3"].Y > first.Bottom);
    }

    [Fact]
    public void Fit_never_scrolls_while_tiles_are_large_enough()
    {
        for (var count = 1; count <= 16; count++)
            foreach (var size in new GridSize[] { new(1861, 979), new(900, 492), new(3440, 1340), new(700, 1000) })
            {
                var layout = new GridLayout(Items(count), GridMode.Fit, size);
                AssertSound(layout, count, size);
                Assert.False(layout.Scrolls, $"{count} cameras in {size}");
            }
    }

    /// <summary>In a wide panel the height limits the tiles; 3 + 1 would be no larger.</summary>
    [Fact]
    public void Rows_are_balanced()
    {
        var layout = new GridLayout(Items(4), GridMode.Fit, new GridSize(1700, 625));
        Near(layout.Frames["c0"].X, layout.Frames["c2"].X, 0.01);
        Assert.True(layout.Frames["c2"].Y > layout.Frames["c0"].Bottom);
    }

    /// <summary>No arrangement in equal columns may beat the one Fit picks.</summary>
    [Fact]
    public void Fit_is_as_large_as_the_best_column_count()
    {
        for (var count = 1; count <= 12; count++)
            foreach (var size in new GridSize[] { new(1861, 979), new(3440, 1340), new(640, 900) })
            {
                var best = Enumerable.Range(1, count).Max(columns =>
                {
                    var rows = (count + columns - 1) / columns;
                    return Math.Min((size.Width - 2 * Gap - (columns - 1) * Gap) / columns / Wide,
                                    (size.Height - 2 * Gap - (rows - 1) * Gap) / rows);
                });
                Near(best, new GridLayout(Items(count), GridMode.Fit, size).Frames["c0"].Height, 0.5, $"{count} in {size}");
            }
    }

    private static List<GridLayout.Item> Mixed() => new()
    {
        new("door", 0.75), new("pano", 3.55), new("a", Wide), new("b", Wide)
    };

    [Fact]
    public void Fit_keeps_each_cameras_shape()
    {
        var size = new GridSize(1400, 800);
        var layout = new GridLayout(Mixed(), GridMode.Fit, size);
        AssertSound(layout, 4, size);
        foreach (var item in Mixed())
            Near(item.Aspect, layout.Frames[item.Id].Width / layout.Frames[item.Id].Height, 0.01);
    }

    [Fact]
    public void Fit_scrolls_rather_than_show_unrecognisable_tiles()
    {
        var size = new GridSize(600, 300);
        var layout = new GridLayout(Items(40), GridMode.Fit, size);
        AssertSound(layout, 40, size);
        Assert.True(layout.Scrolls);
        Assert.All(layout.Frames.Values, f => Assert.True(f.Height >= GridLayout.MinimumTileHeight));
    }

    // MARK: - Hugging size (panel follows the grid)

    /// <summary>
    /// Shaping the panel to the hugging size must show the very same tiles,
    /// otherwise the panel would shrink again on every update.
    /// </summary>
    [Theory]
    [InlineData(GridMode.Fit)]
    [InlineData(GridMode.Featured)]
    public void Hugging_size_is_stable(GridMode mode)
    {
        for (var count = 1; count <= 9; count++)
        {
            var first = new GridLayout(Items(count), mode, new GridSize(1500, 700));
            var second = new GridLayout(Items(count), mode,
                new GridSize(Math.Ceiling(first.HuggingSize.Width), Math.Ceiling(first.HuggingSize.Height)));
            Near(first.HuggingSize.Width, second.HuggingSize.Width, 3, $"{count} width");
            Near(first.HuggingSize.Height, second.HuggingSize.Height, 3, $"{count} height");
        }
    }

    // MARK: - Featured

    [Fact]
    public void Featured_gives_the_chosen_camera_the_most_space()
    {
        var size = new GridSize(1861, 979);
        for (var count = 2; count <= 10; count++)
        {
            var layout = new GridLayout(Items(count), GridMode.Featured, size, "c1");
            AssertSound(layout, count, size);
            Assert.False(layout.Scrolls);
            foreach (var (_, frame) in layout.Frames.Where(f => f.Key != "c1"))
                Assert.True(layout.Frames["c1"].Height > frame.Height * 1.3, $"{count} cameras");
        }
    }

    /// <summary>
    /// The small tiles line up with the large one instead of floating beside it
    /// as thumbnails between black bars.
    /// </summary>
    [Fact]
    public void Featured_keeps_the_small_tiles_useful()
    {
        foreach (var size in new GridSize[] { new(846, 478), new(1920, 1080), new(1100, 900) })
            for (var count = 3; count <= 6; count++)
            {
                var layout = new GridLayout(Items(count), GridMode.Featured, size, "c1");
                var pictures = layout.Frames.Values.Sum(f => f.Area);
                Assert.True(pictures / (layout.HuggingSize.Width * layout.HuggingSize.Height) > 0.9, $"{count} cameras in {size}");
                Assert.True(layout.Frames["c0"].Height > layout.Frames["c1"].Height * 0.15, $"{count} cameras in {size}");
            }
    }

    [Fact]
    public void A_portrait_featured_camera_still_covers_the_most()
    {
        var items = Mixed().Take(3).ToList();
        foreach (var size in new GridSize[] { new(900, 500), new(1200, 900), new(1920, 1080) })
        {
            var layout = new GridLayout(items, GridMode.Featured, size, "door");
            AssertSound(layout, 3, size);
            Assert.Equal("door", layout.Frames.MaxBy(f => f.Value.Area).Key);
        }
    }

    /// <summary>Any mix of camera shapes in any panel, a flat panorama as the large camera included.</summary>
    [Fact]
    public void The_featured_camera_is_always_the_largest_and_the_others_stay_recognisable()
    {
        double[] shapes = [16.0 / 9, 4.0 / 3, 3.0 / 4, 1, 32.0 / 9];
        var random = new Random(1);
        for (var run = 0; run < 5000; run++)
        {
            var items = Enumerable.Range(0, random.Next(2, 13))
                .Select(i => new GridLayout.Item($"c{i}", shapes[random.Next(shapes.Length)], 2)).ToList();
            var size = new GridSize(random.Next(390, 2600), random.Next(240, 1500));
            var frames = new GridLayout(items, GridMode.Featured, size, "c1").Frames;
            var what = $"run {run}: {string.Join(" ", items.Select(i => $"{i.Aspect:0.##}"))} in {size}";
            foreach (var (id, frame) in frames.Where(f => f.Key != "c1"))
            {
                Assert.True(frame.Area < frames["c1"].Area, $"{id} is larger; {what}");
                Assert.True(frame.Height >= 40, $"{id} is {frame.Height:0} high; {what}");
            }
        }
    }

    /// <summary>Laid out on every step of a live resize, so it has to stay cheap.</summary>
    [Fact]
    public void Layout_is_fast_enough_for_live_resize()
    {
        var many = Items(24);
        _ = new GridLayout(many, GridMode.Featured, new GridSize(800, 900)); // JIT
        var clock = Stopwatch.StartNew();
        for (var width = 0; width < 20; width++)
            _ = new GridLayout(many, GridMode.Featured, new GridSize(900 + width * 40, 900));
        Assert.True(clock.Elapsed.TotalSeconds / 20 < 0.05, $"{clock.Elapsed.TotalMilliseconds / 20:0.0} ms per layout");
    }

    [Fact]
    public void Featured_falls_back_to_the_first_camera_when_its_choice_is_gone()
    {
        var layout = new GridLayout(Items(3), GridMode.Featured, new GridSize(1200, 700), "gone");
        Assert.Equal("c0", layout.Frames.MaxBy(f => f.Value.Height).Key);
    }

    [Fact]
    public void Featured_in_a_tiny_panel_scrolls_but_shows_every_camera()
    {
        var size = new GridSize(400, 230);
        var layout = new GridLayout(Items(20), GridMode.Featured, size, "c0");
        AssertSound(layout, 20, size);
        Assert.True(layout.Scrolls);
    }

    // MARK: - Custom sizes

    [Fact]
    public void Custom_sizes_are_fractions_of_the_width()
    {
        var items = new List<GridLayout.Item> { new("l", Wide, 4), new("s", Wide, 1), new("m", Wide, 2) };
        // 4 columns of 100 plus 3 gaps, plus the outer margin.
        var layout = new GridLayout(items, GridMode.Custom, new GridSize(400 + 3 * Gap + 2 * Gap, 300));
        Near(100, layout.Frames["s"].Width, 0.01);
        Near(200 + Gap, layout.Frames["m"].Width, 0.01);
        Near(400 + 3 * Gap, layout.Frames["l"].Width, 0.01);
        Near(Gap, layout.Frames["l"].Y, 0.01);
        Assert.True(layout.Scrolls);
    }

    [Fact]
    public void Custom_rows_break_when_the_columns_are_used_up()
    {
        var layout = new GridLayout(Items(3), GridMode.Custom, new GridSize(800, 1000));
        var (a, b, c) = (layout.Frames["c0"], layout.Frames["c1"], layout.Frames["c2"]);
        Near(a.Y, b.Y, 0.01);
        Assert.True(c.Y > a.Bottom);
        Near(400, c.X + c.Width / 2, 0.5);
    }

    // MARK: - Degenerate input

    [Fact]
    public void Empty_and_zero_sized_grids_produce_nothing()
    {
        Assert.Empty(new GridLayout(Items(0), GridMode.Fit, new GridSize(500, 500)).Frames);
        Assert.Empty(new GridLayout(Items(3), GridMode.Fit, default).Frames);
        Assert.Empty(new GridLayout(Items(3), GridMode.Fit, new GridSize(double.NaN, 500)).Frames);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(double.PositiveInfinity)]
    public void Nonsense_aspect_is_treated_as_wide(double aspect)
    {
        var frame = new GridLayout(Items(1, aspect), GridMode.Fit, new GridSize(500, 500)).Frames["c0"];
        Near(Wide, frame.Width / frame.Height, 0.01);
    }
}

/// <summary>Port of the macOS <c>GridQualityTests</c>.</summary>
public class GridQualityTests
{
    private static readonly Dictionary<string, StreamQuality> None = new();

    private static Dictionary<string, GridRect> Frames(int count, double width, double height)
        => Enumerable.Range(0, count).ToDictionary(i => $"c{i}", _ => new GridRect(0, 0, width, height));

    [Fact]
    public void Tier_follows_pixels_not_points()
    {
        Assert.Equal(StreamQuality.Low, GridQuality.Resolve(Frames(1, 480, 270), 1, None)["c0"]);
        Assert.Equal(StreamQuality.Medium, GridQuality.Resolve(Frames(1, 480, 270), 2, None)["c0"]);
    }

    /// <summary>Four cameras filling a 1080p screen must not play the 360-line stream.</summary>
    [Fact]
    public void Fitted_two_by_two_on_full_HD_gets_medium()
        => Assert.All(GridQuality.Resolve(Frames(4, 957, 538), 1, None).Values, q => Assert.Equal(StreamQuality.Medium, q));

    [Theory]
    [InlineData(470, StreamQuality.Low, StreamQuality.Low)]
    [InlineData(470, StreamQuality.Medium, StreamQuality.Medium)]
    [InlineData(400, StreamQuality.Medium, StreamQuality.Low)]
    [InlineData(1000, StreamQuality.High, StreamQuality.High)]
    [InlineData(1000, StreamQuality.Medium, StreamQuality.Medium)]
    public void Hysteresis_keeps_a_tile_from_flapping(double height, StreamQuality current, StreamQuality expected)
        => Assert.Equal(expected, GridQuality.Tier(height, current));

    [Fact]
    public void High_is_limited_to_a_few_tiles()
    {
        Assert.All(GridQuality.Resolve(Frames(2, 2560, 1440), 1, None).Values, q => Assert.Equal(StreamQuality.High, q));
        Assert.All(GridQuality.Resolve(Frames(4, 2560, 1440), 1, None).Values, q => Assert.Equal(StreamQuality.Medium, q));
    }

    [Fact]
    public void Shape_does_not_matter_only_pixels()
    {
        Assert.Equal(270, GridQuality.EquivalentHeight(new GridSize(270, 480), 1), 3);
        Assert.Equal(270, GridQuality.EquivalentHeight(new GridSize(480, 270), 1), 3);
    }

    [Fact]
    public void Board_remembers_the_current_tier()
    {
        var board = new GridQualityBoard();
        Assert.Equal(StreamQuality.Low, board.QualityFor("c0"));
        board.Update(Frames(1, 900, 506), 1);
        Assert.Equal(StreamQuality.Medium, board.QualityFor("c0"));
        board.Update(Frames(1, 800, 450), 1);
        Assert.Equal(StreamQuality.Medium, board.QualityFor("c0"));
    }
}
