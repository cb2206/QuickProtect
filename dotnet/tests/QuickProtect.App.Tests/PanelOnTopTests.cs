using System.Runtime.InteropServices;
using Avalonia;
using QuickProtect.App.Platform;
using QuickProtect.App.Views;
using Xunit;
using Xunit.Abstractions;

namespace QuickProtect.App.Tests;

/// <summary>"Always on top": when the panel stays in front, and when it counts as out of sight.</summary>
public class PanelOnTopTests(ITestOutputHelper output)
{
    [Theory]
    // overlay, keep open, always on top, wall monitor
    [InlineData(false, true, true, false, true)]
    [InlineData(false, true, false, false, false)] // an ordinary window
    [InlineData(false, true, false, true, true)]   // a wall monitor stays in front
    [InlineData(false, false, true, false, false)] // a popover closes by itself
    [InlineData(false, false, false, true, false)]
    [InlineData(true, true, true, false, false)]   // Hyprland's overlay floats by its window type
    [InlineData(true, true, true, true, false)]
    public void Only_a_kept_open_panel_stays_on_top_and_only_if_wanted(
        bool overlay, bool keepOpen, bool alwaysOnTop, bool wallMonitor, bool expected)
        => Assert.Equal(expected, MainWindow.StaysOnTop(overlay, keepOpen, alwaysOnTop, wallMonitor));

    [Theory]
    // overlay, minimized, on another desktop, ordinary window, covered
    [InlineData(false, false, false, true, true, true)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, false, false, false, true, false)] // on top: what lies there can't cover it
    [InlineData(false, true, false, true, false, true)]
    [InlineData(false, true, false, false, false, true)]  // on top, or a wall monitor
    [InlineData(false, false, true, true, false, true)]
    [InlineData(false, false, true, false, false, true)]  // on top, or a wall monitor
    [InlineData(true, true, true, false, true, false)]    // Hyprland's overlay
    public void A_panel_the_user_cannot_see_is_out_of_sight(
        bool overlay, bool minimized, bool onAnotherDesktop, bool ordinary, bool covered, bool expected)
        => Assert.Equal(expected, MainWindow.OutOfSight(overlay, minimized, onAnotherDesktop, ordinary, () => covered));

    [Fact]
    public void Without_a_way_to_see_what_covers_the_panel_the_focus_decides()
    {
        // The panel has the keyboard, or never got it after coming forward.
        Assert.False(MainWindow.WasLeft(null, 100_000));
        // The tray menu took the focus just now.
        Assert.False(MainWindow.WasLeft(100_000, 100_000));
        Assert.False(MainWindow.WasLeft(100_000, 102_000));
        // The user has been in another window for a while.
        Assert.True(MainWindow.WasLeft(100_000, 102_001));
    }

    private static readonly PixelRect[] TwoDisplays = [new(0, 0, 1920, 1080), new(1920, 0, 2560, 1440)];
    private static readonly PixelRect Panel = new(100, 100, 800, 600);

    private static bool Covered(PixelRect window, params PixelRect[] above) => WindowsCover.IsCovered(window, TwoDisplays, above);

    [Fact]
    public void A_panel_with_nothing_or_something_else_in_front_is_in_sight()
    {
        Assert.False(Covered(Panel));
        Assert.False(Covered(Panel, new PixelRect(1000, 100, 800, 600)));
        Assert.False(Covered(Panel, new PixelRect(900, 100, 100, 600))); // side by side
        Assert.False(Covered(Panel, new PixelRect(100, 100, 0, 0)));
    }

    [Fact]
    public void Any_strip_left_in_sight_counts()
    {
        Assert.True(Covered(Panel, Panel));
        Assert.True(Covered(Panel, new PixelRect(0, 0, 1920, 1080)));
        Assert.False(Covered(Panel, new PixelRect(101, 100, 800, 600)));
        Assert.False(Covered(Panel, new PixelRect(99, 100, 800, 600)));
        Assert.False(Covered(Panel, new PixelRect(100, 101, 800, 600)));
        Assert.False(Covered(Panel, new PixelRect(100, 99, 800, 600)));
        Assert.False(Covered(Panel, new PixelRect(300, 300, 50, 50))); // a hole in the middle
    }

    [Fact]
    public void Several_windows_cover_the_panel_together()
    {
        var left = new PixelRect(0, 0, 500, 1080);
        var right = new PixelRect(500, 0, 1420, 1080);
        Assert.False(Covered(Panel, left));
        Assert.False(Covered(Panel, right));
        Assert.True(Covered(Panel, left, right));
        Assert.True(Covered(Panel, right, left));
        // Overlapping ones, around a middle that a last one fills.
        Assert.False(Covered(Panel, new PixelRect(100, 100, 800, 250), new PixelRect(100, 450, 800, 250)));
        Assert.True(Covered(Panel, new PixelRect(100, 100, 800, 250), new PixelRect(100, 450, 800, 250),
            new PixelRect(50, 300, 900, 200)));
    }

    [Fact]
    public void Only_what_lies_on_a_display_can_be_in_sight()
    {
        // Half of it hangs over the left edge.
        var hanging = new PixelRect(-400, 100, 800, 600);
        Assert.True(Covered(hanging, new PixelRect(0, 0, 1920, 1080)));
        Assert.False(Covered(hanging, new PixelRect(0, 0, 300, 1080)));
        // Across two displays, one of them free.
        var across = new PixelRect(1500, 100, 800, 600);
        Assert.False(Covered(across, TwoDisplays[0]));
        Assert.True(Covered(across, TwoDisplays));
        // On no display at all: bringing it forward wouldn't show it.
        Assert.False(Covered(new PixelRect(-5000, 0, 800, 600), TwoDisplays));
    }

    /// <summary>
    /// The same with windows of Windows' own, and the step from "on top" and back
    /// that brings a covered panel in front of them. Runs on Windows only.
    /// </summary>
    [Fact]
    public void Real_windows_cover_the_panel_until_it_comes_forward()
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Skipped: needs Windows.");
            return;
        }
        var area = new PixelRect(200, 200, 300, 200);
        var panel = NewWindow(area);
        var other = NewWindow(new PixelRect(150, 150, 400, 300));
        try
        {
            bool IsCovered() => WindowsCover.IsCovered(panel, [new PixelRect(0, 0, 4000, 4000)]);

            ComeForward(panel);
            Assert.False(IsCovered());
            ComeForward(other);
            Assert.True(IsCovered());
            // What stays in front anyway doesn't count, nor what isn't shown.
            Place(other, Topmost);
            Assert.False(IsCovered());
            Place(other, NotTopmost);
            Assert.True(IsCovered());
            ShowWindow(other, Hide);
            Assert.False(IsCovered());
            ShowWindow(other, ShowNoActivate);
            ComeForward(other);
            Assert.True(IsCovered());

            ComeForward(panel);
            Assert.False(IsCovered());
        }
        finally
        {
            DestroyWindow(other);
            DestroyWindow(panel);
        }
    }

    /// <summary>
    /// A window on another virtual desktop is "cloaked", whether it is on top or
    /// not. Here the window is cloaked directly. Runs on Windows only.
    /// </summary>
    [Fact]
    public void A_cloaked_window_is_on_another_desktop_also_when_it_is_on_top()
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Skipped: needs Windows.");
            return;
        }
        var panel = NewWindow(new PixelRect(200, 200, 300, 200));
        try
        {
            Place(panel, Topmost);
            Assert.False(WindowsCover.IsOnAnotherDesktop(panel));
            var yes = 1;
            Assert.Equal(0, DwmSetWindowAttribute(panel, Cloak, ref yes, sizeof(int)));
            Assert.True(WindowsCover.IsOnAnotherDesktop(panel));
            var no = 0;
            Assert.Equal(0, DwmSetWindowAttribute(panel, Cloak, ref no, sizeof(int)));
            Assert.False(WindowsCover.IsOnAnotherDesktop(panel));
        }
        finally
        {
            DestroyWindow(panel);
        }
    }

    /// <summary>What <c>MainWindow.BringForward</c> does through <c>Topmost</c>.</summary>
    private static void ComeForward(IntPtr window)
    {
        Place(window, Topmost);
        Place(window, NotTopmost);
    }

    private static IntPtr NewWindow(PixelRect at)
    {
        var window = CreateWindowEx(NoActivate, "STATIC", "", Popup | Visible, at.X, at.Y, at.Width, at.Height,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, window);
        return window;
    }

    private static void Place(IntPtr window, IntPtr after)
        => Assert.True(SetWindowPos(window, after, 0, 0, 0, 0, NoMove | NoSize | NoActivation));

    private static readonly IntPtr Topmost = -1;
    private static readonly IntPtr NotTopmost = -2;
    private const uint NoActivate = 0x08000000;
    private const uint Popup = 0x80000000;
    private const uint Visible = 0x10000000;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoActivation = 0x0010;
    private const int Hide = 0;
    private const int Cloak = 13;
    private const int ShowNoActivate = 4;

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
}
