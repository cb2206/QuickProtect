using QuickProtect.App.Platform;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>A drag Windows runs lasts from its first message to its last, whatever arrives in between.</summary>
public class WindowsSizeMoveTests
{
    private const uint WmSize = 0x0005;

    [Fact]
    public void It_ends_once_and_only_when_the_button_is_released()
    {
        var drag = new WindowsSizeMove();
        var ended = 0;
        drag.Ended += (_, _) =>
        {
            Assert.False(drag.IsUnderWay);
            ended++;
        };

        drag.Handle(WindowsSizeMove.WmExitSizeMove); // nothing was under way
        Assert.Equal(0, ended);

        drag.Handle(WindowsSizeMove.WmEnterSizeMove);
        drag.Handle(WmSize);
        drag.Handle(WmSize);
        Assert.True(drag.IsUnderWay);
        Assert.Equal(0, ended);

        drag.Handle(WindowsSizeMove.WmExitSizeMove);
        drag.Handle(WmSize);
        Assert.False(drag.IsUnderWay);
        Assert.Equal(1, ended);
    }
}
