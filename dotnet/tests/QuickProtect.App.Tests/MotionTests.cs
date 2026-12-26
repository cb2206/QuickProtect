using Avalonia;
using QuickProtect.App.Views;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>On the UI thread: an easing curve holds an Avalonia object, which binds the dispatcher to its thread.</summary>
public class MotionTests
{
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void Every_curve_starts_at_rest_and_arrives() => UiThread.Run(() =>
    {
        foreach (var curve in new Func<TimeSpan, double>[]
                 {
                     Motion.Spring, Motion.EasePanel,
                     t => Motion.EaseInOut(t, Motion.Arrange), t => Motion.EaseOut(t, Motion.Neighbours)
                 })
        {
            Assert.Equal(0, curve(TimeSpan.Zero));
            Assert.Equal(1, curve(Ms(600)));
            for (var ms = 10; ms < 600; ms += 10)
                Assert.True(curve(Ms(ms)) >= curve(Ms(ms - 10)) - 0.006, $"goes back at {ms} ms");
        }
    });

    /// <summary>No visible bounce, and no jump when the spring is cut off.</summary>
    [Fact]
    public void The_spring_hardly_overshoots() => UiThread.Run(() =>
    {
        for (var ms = 0; ms <= 500; ms += 5) Assert.True(Motion.Spring(Ms(ms)) < 1.01);
        Assert.InRange(Motion.Spring(Ms(499)), 0.99, 1.01);
        Assert.InRange(Motion.Spring(Ms(100)), 0.4, 0.7);
    });

    [Fact]
    public void Frames_are_mixed_edge_by_edge()
        => UiThread.Run(() => Assert.Equal(new Rect(5, 10, 150, 75),
            Motion.Lerp(new Rect(0, 0, 100, 50), new Rect(10, 20, 200, 100), 0.5)));
}
