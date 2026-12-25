using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace QuickProtect.App.Views;

/// <summary>
/// The grid's header: brand, stream count and profile on the left (child 0),
/// search and buttons on the right (child 1). When they don't fit side by side
/// the panel sets <c>:tight1</c>, <c>:tight2</c>… one after the other, which
/// the window's styles use to shrink or drop the least important part next.
/// The panel follows the shape of the camera grid, so it can get much narrower
/// than its usual width.
/// </summary>
public sealed class GridHeaderPanel : Panel
{
    internal const int MaximumTightness = 6;
    private const double Gap = 8;

    // What the header needed at each step, remembered so the panel knows when
    // there is room to go back.
    private readonly double[] _needed = new double[MaximumTightness + 1];

    /// <summary>0 = everything shown.</summary>
    public int Tightness { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 2) return default;
        var width = availableSize.Width;
        var size = MeasureStep(availableSize.Height);
        while (Tightness > 0 && size.Width <= width && _needed[Tightness - 1] <= width)
        {
            SetTightness(Tightness - 1);
            size = MeasureStep(availableSize.Height);
        }
        while (size.Width > width && Tightness < MaximumTightness)
        {
            SetTightness(Tightness + 1);
            size = MeasureStep(availableSize.Height);
        }
        return new Size(double.IsInfinity(width) ? size.Width : width, size.Height);
    }

    /// <summary>
    /// Measures the current step and remembers what it needs. When that changed
    /// (the loading indicator went away, a longer profile name), the roomier
    /// steps changed with it: without that the header would stay as tight as it
    /// was at its fullest.
    /// </summary>
    private Size MeasureStep(double height)
    {
        var size = Natural(height);
        if (_needed[Tightness] > 0)
        {
            var change = size.Width - _needed[Tightness];
            for (var i = 0; i < Tightness; i++) _needed[i] += change;
        }
        _needed[Tightness] = size.Width;
        return size;
    }

    private Size Natural(double height)
    {
        var unlimited = new Size(double.PositiveInfinity, height);
        Children[0].Measure(unlimited);
        Children[1].Measure(unlimited);
        var (left, right) = (Children[0].DesiredSize, Children[1].DesiredSize);
        return new Size(left.Width + Gap + right.Width, Math.Max(left.Height, right.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2) return finalSize;
        var right = Children[1].DesiredSize.Width;
        Children[0].Arrange(new Rect(0, 0, Children[0].DesiredSize.Width, finalSize.Height));
        Children[1].Arrange(new Rect(finalSize.Width - right, 0, right, finalSize.Height));
        return finalSize;
    }

    private void SetTightness(int value)
    {
        Tightness = value;
        // Applied synchronously by the styles. A change deep inside only
        // invalidates its direct parent at once; the next measure, still in
        // this layout pass, must see all of it.
        for (var i = 1; i <= MaximumTightness; i++) PseudoClasses.Set($":tight{i}", i <= value);
        foreach (var part in this.GetVisualDescendants().OfType<Layoutable>()) part.InvalidateMeasure();
    }
}
