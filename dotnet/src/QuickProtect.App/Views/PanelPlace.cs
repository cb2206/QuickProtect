using Avalonia;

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

    /// <summary>The panel was arranged by the user, or is about to be placed anew.</summary>
    public void Forget() => _pushed = null;
}
