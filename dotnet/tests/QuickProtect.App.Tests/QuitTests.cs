using Avalonia.Controls;
using Xunit;

namespace QuickProtect.App.Tests;

public class QuitTests
{
    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, true)]
    [InlineData(WindowCloseReason.OwnerWindowClosing, true)]
    [InlineData(WindowCloseReason.Undefined, true)]
    [InlineData(WindowCloseReason.ApplicationShutdown, false)]
    [InlineData(WindowCloseReason.OSShutdown, false)]
    public void Closing_a_window_hides_it_unless_the_app_is_to_end(WindowCloseReason reason, bool onlyHides)
        => Assert.Equal(onlyHides, App.OnlyHides(reason));
}
