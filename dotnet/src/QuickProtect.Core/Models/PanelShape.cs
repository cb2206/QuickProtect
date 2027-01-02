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

    /// <summary>No larger than <paramref name="room"/>, but at least the minimum; the proportions may change.</summary>
    public static GridSize Within(GridSize size, GridSize room, GridSize minimum)
        => new(Math.Max(Math.Min(size.Width, room.Width), minimum.Width),
               Math.Max(Math.Min(size.Height, room.Height), minimum.Height));

    public static GridSize Scaled(GridSize size, double factor) => new(size.Width * factor, size.Height * factor);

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

    /// <summary>What a window's size says about who set it.</summary>
    public enum SizeChange { None, Chosen, WentBack }

    /// <summary>
    /// A window has <paramref name="size"/>; the app last set <paramref name="applied"/>,
    /// the user last chose <paramref name="requested"/>. Back at the latter, a window
    /// manager may be refusing the shaped size (a tiled window), unless the user is
    /// known to have dragged it there (<paramref name="byHand"/>).
    /// </summary>
    public static SizeChange Compare(GridSize size, GridSize applied, GridSize requested, bool byHand)
        => Same(size, applied) ? SizeChange.None
            : Same(size, requested) && !byHand ? SizeChange.WentBack
            : SizeChange.Chosen;

    /// <summary>
    /// Equal but for rounding. Hyprland rounds a window's place and its size to
    /// logical pixels, so at 125 % it comes back up to two real ones off.
    /// </summary>
    public static bool Same(GridSize a, GridSize b)
        => Math.Abs(a.Width - b.Width) <= 2 && Math.Abs(a.Height - b.Height) <= 2;

    /// <summary>
    /// The frame for a panel changing to <paramref name="size"/> in place: the
    /// top-left corner stays, unless that would push it off <paramref name="visible"/>.
    /// </summary>
    public static GridRect ResizedFrame(GridRect frame, GridSize size, GridRect visible)
        => new(Math.Max(visible.X, Math.Min(frame.X, visible.Right - size.Width)),
               Math.Max(visible.Y, Math.Min(frame.Y, visible.Bottom - size.Height)),
               size.Width, size.Height);
}
