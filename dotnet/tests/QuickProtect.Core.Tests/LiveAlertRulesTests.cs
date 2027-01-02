using QuickProtect.Core.Models;
using Xunit;
using Size = QuickProtect.Core.Models.PinnedWindowGeometry.Size;

namespace QuickProtect.Core.Tests;

/// <summary>Where the live windows of alerts go and how long they stay. Port of the macOS <c>LiveAlertRulesTests</c>.</summary>
public class LiveAlertRulesTests
{
    private static readonly AlertFrame Area = new(100, 50, 1400, 900);
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime At(double seconds) => Start.AddSeconds(seconds);

    // MARK: - Layout

    [Fact]
    public void Windows_stack_from_the_chosen_corner()
    {
        var sizes = new[] { new Size(400, 225), new Size(300, 400) };
        Assert.Equal(new[] { new AlertFrame(1084, 709, 400, 225), new AlertFrame(1184, 299, 300, 400) },
            AlertCorner.BottomRight.Frames(sizes, Area));
        Assert.Equal(new[] { new AlertFrame(116, 66, 400, 225), new AlertFrame(116, 301, 300, 400) },
            AlertCorner.TopLeft.Frames(sizes, Area));
    }

    [Fact]
    public void A_full_column_continues_further_in()
        => Assert.Equal(new AlertFrame(674, 66, 400, 400),
            AlertCorner.TopRight.Frames(Enumerable.Repeat(new Size(400, 400), 3), Area)[2]);

    [Fact]
    public void Windows_never_leave_the_screen()
    {
        foreach (var corner in Enum.GetValues<AlertCorner>())
            Assert.All(corner.Frames(Enumerable.Repeat(new Size(900, 506), 4), Area), f => Assert.True(
                f.X >= Area.X && f.Y >= Area.Y && f.Right <= Area.Right && f.Bottom <= Area.Bottom, $"{corner} {f}"));
    }

    [Theory]
    [InlineData(2, 400, 400, 200)]
    [InlineData(2, 1500, 1000, 500)]
    [InlineData(0.5, 400, 300, 600)]
    public void A_window_is_never_larger_than_its_limit(double aspect, double width, double expectedWidth, double expectedHeight)
        => Assert.Equal(new Size(expectedWidth, expectedHeight), PinnedWindowGeometry.AlertSize(aspect, width, new Size(1000, 600)));

    [Fact]
    public void Corner_names_survive_storage()
    {
        foreach (var corner in Enum.GetValues<AlertCorner>())
            Assert.Equal(corner, AlertCorners.FromRawValue(corner.RawValue()));
        Assert.Null(AlertCorners.FromRawValue("middle"));
    }

    // MARK: - Timing

    [Fact]
    public void A_short_detection_stays_long_enough_to_look_up()
    {
        var timing = new LiveAlertTiming();
        timing.Begin("e", Start);
        timing.End("e", At(3));
        Assert.Equal(At(20), timing.ClosesAt);
    }

    [Fact]
    public void Stays_while_the_detection_lasts_and_a_little_longer()
    {
        var timing = new LiveAlertTiming();
        timing.Begin("e", Start);
        Assert.Equal(At(300), timing.ClosesAt); // if the end never arrives
        timing.End("e", At(70));
        Assert.Equal(At(80), timing.ClosesAt);
    }

    [Fact]
    public void A_ring_is_over_at_once()
    {
        var timing = new LiveAlertTiming();
        timing.Begin("e", Start, isMoment: true);
        Assert.Equal(At(20), timing.ClosesAt);
    }

    [Fact]
    public void A_second_detection_extends_and_others_do_not()
    {
        var timing = new LiveAlertTiming();
        timing.Begin("e1", Start);
        timing.Begin("e2", At(15));
        timing.End("e1", At(18));
        timing.End("other", At(19));
        Assert.Equal(At(315), timing.ClosesAt);
        timing.End("e2", At(20));
        Assert.Equal(At(35), timing.ClosesAt);
    }
}
