namespace QuickProtect.Core.Models;

/// <summary>
/// The panel takes the grid's shape, so no empty bars remain around the
/// cameras. Port of the shape rules in the macOS <c>PanelPlacement</c>.
/// </summary>
public static class PanelShape
{
    /// <summary>The first size, before the user has chosen one: a quarter of the visible screen at 16:10.</summary>
    public static GridSize DefaultSize(GridSize visible)
    {
        var width = Math.Round(Math.Sqrt(visible.Width * visible.Height * 0.25 * 16 / 10), MidpointRounding.AwayFromZero);
        var height = Math.Round(width * 10 / 16, MidpointRounding.AwayFromZero);
        return new GridSize(Math.Min(width, 1400), Math.Min(height, 900));
    }

    /// <summary>
    /// Repeats <paramref name="shape"/> until it stops changing the size. In the
    /// smaller panel another arrangement can be the best one, which would leave
    /// bars again.
    /// </summary>
    public static GridSize SettledSize(GridSize requested, Func<GridSize, GridSize> shape)
    {
        var size = requested;
        for (var i = 0; i < 4; i++)
        {
            var next = shape(size);
            var settled = Math.Abs(next.Width - size.Width) < 2 && Math.Abs(next.Height - size.Height) < 2;
            size = next;
            if (settled) break;
        }
        return size;
    }

    /// <summary>
    /// The panel size that shows <paramref name="layout"/> without empty bars.
    /// The layout was computed for <paramref name="requested"/>, the size the
    /// user gave the panel; the result never exceeds that and never drops below
    /// <paramref name="minimum"/>. A grid that scrolls or is empty has no shape
    /// of its own.
    /// </summary>
    public static GridSize ShapedSize(GridSize requested, double chromeHeight, GridLayout layout, GridSize minimum)
    {
        if (layout.Frames.Count == 0 || layout.Scrolls) return requested;
        return new GridSize(
            Math.Min(requested.Width, Math.Max(minimum.Width, Math.Ceiling(layout.HuggingSize.Width))),
            Math.Min(requested.Height, Math.Max(minimum.Height, Math.Ceiling(layout.HuggingSize.Height + chromeHeight))));
    }

    /// <summary>
    /// The frame for a panel changing to <paramref name="size"/> in place: the
    /// top-left corner stays, unless that would push it off <paramref name="visible"/>.
    /// </summary>
    public static GridRect ResizedFrame(GridRect frame, GridSize size, GridRect visible)
        => new(Math.Max(visible.X, Math.Min(frame.X, visible.Right - size.Width)),
               Math.Max(visible.Y, Math.Min(frame.Y, visible.Bottom - size.Height)),
               size.Width, size.Height);
}
