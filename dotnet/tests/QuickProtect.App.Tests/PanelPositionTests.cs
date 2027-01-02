using Avalonia;
using QuickProtect.App.Views;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>
/// Restoring the overlay panel's saved position (Hyprland): it comes back where
/// the user left it, is pulled back onto its screen if that screen changed, and
/// is dropped (the panel gets centered) when its monitor is gone.
/// </summary>
public class PanelPositionTests
{
    private static readonly PixelSize Panel = new(1400, 900);
    private static readonly PixelRect Laptop = new(0, 0, 3024, 1964);
    private static readonly PixelRect External = new(3024, 0, 2560, 1440);

    [Fact]
    public void PositionOnAScreenIsKept()
    {
        Assert.Equal(new PixelPoint(200, 300),
            MainWindow.RestorablePosition(new PixelPoint(200, 300), Panel, [Laptop]));
    }

    [Fact]
    public void PanelHangingOffItsScreenIsPulledBackOn()
    {
        // Center (2700, 1000) is on the laptop screen; the right edge (3400) overhangs.
        Assert.Equal(new PixelPoint(3024 - 1400, 550),
            MainWindow.RestorablePosition(new PixelPoint(2000, 550), Panel, [Laptop]));
    }

    [Fact]
    public void PositionOnASecondMonitorIsKeptWhileItIsConnected()
    {
        Assert.Equal(new PixelPoint(3300, 200),
            MainWindow.RestorablePosition(new PixelPoint(3300, 200), Panel, [Laptop, External]));
    }

    [Fact]
    public void PositionOnADisconnectedMonitorIsDropped()
    {
        Assert.Null(MainWindow.RestorablePosition(new PixelPoint(3300, 200), Panel, [Laptop]));
    }

    /// <summary>A panel bigger than its display is pulled to the display's corner, which stays on that display.</summary>
    [Fact]
    public void PanelTooBigForItsScreenKeepsItsCornerOnIt()
    {
        var small = new PixelRect(3024, 0, 1920, 1080);
        Assert.Equal(new PixelPoint(3024, 0),
            MainWindow.RestorablePosition(new PixelPoint(3520, 266), new PixelSize(1936, 1336), [Laptop, small]));
    }

    /// <summary>On Hyprland every display has a place of its own, and any part of the panel on it counts.</summary>
    [Theory]
    [InlineData(3300, 200, 3300, 200)]
    [InlineData(3300, 1000, 3300, 540)] // too tall until its cameras are known: the center is below the display
    [InlineData(2984, 1000, 3024, 540)] // and hanging over its left edge as well
    [InlineData(3024, 0, 3024, 0)]
    public void PlaceOnItsDisplayIsKept(int x, int y, int atX, int atY)
    {
        Assert.Equal(new PixelPoint(atX, atY), MainWindow.RestorablePositionOn(External, new PixelPoint(x, y), Panel));
    }

    [Fact]
    public void PlaceOutsideItsDisplayIsDropped()
    {
        Assert.Null(MainWindow.RestorablePositionOn(External, new PixelPoint(3300, 1500), Panel));
    }

    [Fact]
    public void PositionTheUserMovedThePanelToIsSaved()
    {
        Assert.True(MainWindow.IsUsersPosition(new(500, 300), expected: null, putAt: new PixelPoint(400, 200)));
        Assert.True(MainWindow.IsUsersPosition(new(403, 200), expected: null, putAt: new PixelPoint(400, 200)));
    }

    /// <summary>Resized by hand: the place it was put at is the user's now.</summary>
    [Fact]
    public void PositionOfAPanelArrangedByHandIsSaved()
    {
        Assert.True(MainWindow.IsUsersPosition(new(500, 300), expected: null, putAt: null));
        Assert.True(MainWindow.IsUsersPosition(new(500, 300), expected: new PixelPoint(500, 300), putAt: null));
    }

    /// <summary>The way through Hyprland's logical pixels can cost a pixel or two.</summary>
    [Theory]
    [InlineData(3024, 0)]
    [InlineData(3023, 1)]
    [InlineData(3026, 2)]
    public void PlaceThePanelWasPutAtIsNotSaved(int x, int y)
    {
        Assert.False(MainWindow.IsUsersPosition(new(x, y), expected: null, putAt: new PixelPoint(3024, 0)));
    }

    [Fact]
    public void PlaceThePanelHasNotReachedYetIsNotSaved()
    {
        Assert.False(MainWindow.IsUsersPosition(new(3274, 125), expected: new PixelPoint(400, 200), putAt: new PixelPoint(400, 200)));
        Assert.False(MainWindow.IsUsersPosition(new(3274, 125), expected: new PixelPoint(400, 200), putAt: null));
    }

    /// <summary>A double-click on the icon: its second click comes soon after the panel opened.</summary>
    [Theory]
    [InlineData(1000L, 1000L, true)]
    [InlineData(1000L, 1499L, true)]
    [InlineData(1000L, 1500L, false)]
    [InlineData(null, 1000L, false)]
    public void AClickRightAfterOpeningBelongsToTheIcon(long? openedAt, long now, bool second)
    {
        Assert.Equal(second, MainWindow.IsSecondClick(openedAt, now, TimeSpan.FromMilliseconds(500)));
    }
}
