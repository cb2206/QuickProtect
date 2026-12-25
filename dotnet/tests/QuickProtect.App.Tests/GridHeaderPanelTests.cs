using Avalonia;
using Avalonia.Controls;
using QuickProtect.App.Views;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>The grid header drops one part after the other as the panel narrows, and gets each back.</summary>
public class GridHeaderPanelTests
{
    /// <summary>Stands in for the window's styles: every step makes this side 50 narrower.</summary>
    private sealed class Side(GridHeaderPanel panel, double width) : Control
    {
        public double Extra { get; set; }
        protected override Size MeasureOverride(Size availableSize)
            => new(width + Extra - 50 * panel.Tightness, 30);
    }

    private static (GridHeaderPanel Panel, Side Left, Border Right) Header()
    {
        var panel = new GridHeaderPanel();
        var left = new Side(panel, 400);
        var right = new Border { Width = 200, Height = 30 };
        panel.Children.Add(left);
        panel.Children.Add(right);
        return (panel, left, right);
    }

    private static int Layout(GridHeaderPanel panel, double width)
    {
        panel.Measure(new Size(width, 40));
        panel.Arrange(new Rect(0, 0, width, 40));
        return panel.Tightness;
    }

    [Fact]
    public void Tightens_only_as_far_as_needed_and_relaxes_again() => UiThread.Run(() =>
    {
        var (panel, left, right) = Header(); // needs 400 + 8 + 200
        Assert.Equal(0, Layout(panel, 700));
        Assert.Equal(2, Layout(panel, 510));
        Assert.True(left.Bounds.Right <= right.Bounds.X);
        Assert.Equal(510, right.Bounds.Right, precision: 3);
        Assert.Equal(1, Layout(panel, 560));
        Assert.Equal(0, Layout(panel, 608));
        Assert.Equal(GridHeaderPanel.MaximumTightness, Layout(panel, 200));
        Assert.Equal(0, Layout(panel, 900));
    });

    /// <summary>The loading indicator made it tight; at the same width it must relax once that is gone.</summary>
    [Fact]
    public void Relaxes_when_its_content_shrinks() => UiThread.Run(() =>
    {
        var (panel, left, _) = Header();
        left.Extra = 90;
        Assert.Equal(2, Layout(panel, 610));
        left.Extra = 0;
        left.InvalidateMeasure();
        panel.InvalidateMeasure();
        Assert.Equal(0, Layout(panel, 610));
    });
}
