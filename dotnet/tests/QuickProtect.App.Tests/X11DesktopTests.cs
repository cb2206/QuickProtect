using QuickProtect.App.Platform;
using Xunit;

namespace QuickProtect.App.Tests;

public class X11DesktopTests
{
    [Theory]
    [InlineData(1u, 1u, true)]
    [InlineData(1u, 0u, false)]
    [InlineData(0xFFFFFFFFu, 2u, true)] // on all of them
    [InlineData(0xFFFFFFFFu, null, true)]
    [InlineData(1u, null, null)]
    [InlineData(null, 1u, null)]
    public void A_window_is_shown_on_its_own_workspace(uint? window, uint? current, bool? shown)
        => Assert.Equal(shown, X11Desktop.IsShown(window, current));
}
