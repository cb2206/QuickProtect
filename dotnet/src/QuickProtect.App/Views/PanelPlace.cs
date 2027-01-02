using Avalonia;
using QuickProtect.Core.Models;

namespace QuickProtect.App.Views;

/// <summary>
/// Remembers where the user left the panel while it has to be elsewhere to fit
/// the screen. Before the cameras are known it is as tall as the user made it,
/// which near the bottom edge pushes it up; once it has taken the grid's shape it
/// goes back, and the place on the way is never saved.
/// </summary>
internal sealed class PanelPlace
{
    private (PixelPoint Chosen, PixelPoint PutAt)? _pushed;

    /// <summary>The panel is put at <paramref name="at"/>, though it belongs at <paramref name="chosen"/>.</summary>
    public PixelPoint Put(PixelPoint chosen, PixelPoint at)
    {
        _pushed = chosen == at ? null : (chosen, at);
        return at;
    }

    /// <summary>The user's place for a panel that is at <paramref name="now"/>: that one, if it was moved since.</summary>
    public PixelPoint Chosen(PixelPoint now)
        => _pushed is { } pushed && MainWindow.SamePlace(now, pushed.PutAt) ? pushed.Chosen : now;

    /// <summary>
    /// Where a panel that is at <paramref name="now"/> goes with this size: to the
    /// user's place, as far as it fits <paramref name="area"/>. Everything in pixels.
    /// </summary>
    public PixelPoint Resized(PixelPoint now, GridSize size, PixelRect area)
    {
        var chosen = Chosen(now);
        // A place past the left or top edge is none to go back to, whatever the size.
        chosen = new PixelPoint(Math.Max(chosen.X, area.X), Math.Max(chosen.Y, area.Y));
        var frame = PanelShape.ResizedFrame(new GridRect(chosen.X, chosen.Y, 0, 0), size,
            new GridRect(area.X, area.Y, area.Width, area.Height));
        return Put(chosen, new PixelPoint((int)Math.Round(frame.X), (int)Math.Round(frame.Y)));
    }

    /// <summary>The panel was arranged by the user, or is about to be placed anew.</summary>
    public void Forget() => _pushed = null;
}
