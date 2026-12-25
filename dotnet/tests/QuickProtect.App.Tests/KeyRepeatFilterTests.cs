using Avalonia.Input;
using QuickProtect.App.Views;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>Holding F must not make the window flicker between fullscreen and back.</summary>
public class KeyRepeatFilterTests
{
    [Fact]
    public void A_held_key_counts_once()
    {
        var keys = new KeyRepeatFilter();
        Assert.True(keys.Press(Key.F, 0));
        Assert.False(keys.Press(Key.F, 500));
        Assert.False(keys.Press(Key.F, 530));
    }

    /// <summary>X11 reports auto-repeat as release and press in quick succession.</summary>
    [Fact]
    public void An_X11_repeat_counts_once_and_a_second_press_again()
    {
        var keys = new KeyRepeatFilter();
        Assert.True(keys.Press(Key.F, 0));
        for (var t = 500; t < 1000; t += 40)
        {
            keys.Release(Key.F, t);
            Assert.False(keys.Press(Key.F, t + 1));
        }
        keys.Release(Key.F, 1000);
        Assert.True(keys.Press(Key.F, 1120));
    }

    [Fact]
    public void Keys_are_told_apart_and_a_lost_release_is_forgotten()
    {
        var keys = new KeyRepeatFilter();
        Assert.True(keys.Press(Key.F, 0));
        Assert.True(keys.Press(Key.Space, 5));
        keys.Clear(); // the window lost the keyboard while F was down
        Assert.True(keys.Press(Key.F, 1000));
    }
}
