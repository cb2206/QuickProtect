using QuickProtect.App.Platform;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>
/// The parsing behind <see cref="Hyprland"/>'s overlay mode: the IPC replies
/// (<c>j/monitors</c>, <c>j/clients</c>) and event-socket lines it acts on.
/// Pure string handling, so it runs on every CI leg without a compositor.
/// </summary>
public class HyprlandTests
{
    [Fact]
    public void EventLineSplitsIntoNameAndData()
    {
        Assert.True(Hyprland.TryParseEvent("workspacev2>>3,3", out var name, out var data));
        Assert.Equal("workspacev2", name);
        Assert.Equal("3,3", data);
    }

    /// <summary>Titles may themselves contain "&gt;&gt;"; only the first one separates.</summary>
    [Fact]
    public void EventDataKeepsLaterSeparators()
    {
        Assert.True(Hyprland.TryParseEvent("activewindow>>foot,a >> b", out var name, out var data));
        Assert.Equal("activewindow", name);
        Assert.Equal("foot,a >> b", data);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData(">>no-name")]
    public void MalformedEventLinesAreRejected(string line)
    {
        Assert.False(Hyprland.TryParseEvent(line, out _, out _));
    }

    [Fact]
    public void FocusedMonitorIsPickedWithItsReservedStrip()
    {
        const string json = """
            [
              {"name":"HDMI-A-1","width":2560,"height":1440,"scale":1.0,"reserved":[0,0,0,0],"focused":false},
              {"name":"eDP-1","width":3024,"height":1964,"scale":2.0,"reserved":[0,32,0,0],"focused":true}
            ]
            """;
        var monitor = Hyprland.ParseFocusedMonitor(json);
        Assert.Equal(new Hyprland.Monitor("eDP-1", 3024, 1964, 2.0, 0, 32, 0, 0, Focused: true), monitor);
    }

    [Fact]
    public void NoFocusedMonitorGivesNull()
    {
        Assert.Null(Hyprland.ParseFocusedMonitor("""[{"name":"eDP-1","width":1,"height":1,"scale":1,"focused":false}]"""));
    }

    /// <summary>
    /// Pinned camera windows are found by this process's pid and their title,
    /// never another app's window that happens to share the camera's name.
    /// </summary>
    [Fact]
    public void ClientMatchesOnPidAndTitle()
    {
        const string json = """
            [
              {"address":"0xaaa","pid":10,"title":"Front Door","pinned":false},
              {"address":"0xbbb","pid":42,"title":"QuickProtect","pinned":false},
              {"address":"0xccc","pid":42,"title":"Front Door","pinned":true}
            ]
            """;
        Assert.Equal(new Hyprland.Client("0xccc", true), Hyprland.FindClient(json, 42, "Front Door"));
        Assert.Null(Hyprland.FindClient(json, 42, "Garage"));
    }

    /// <summary>What the wall monitor goes by: which monitor is which, and which workspace it shows.</summary>
    [Fact]
    public void MonitorsCarryTheirIdAndWorkspace()
    {
        const string json = """
            [
              {"id":1,"name":"DP-1","width":2560,"height":1440,"scale":1.0,"focused":true,"activeWorkspace":{"id":4,"name":"4"}},
              {"id":2,"name":"HDMI-A-1","width":1920,"height":1080,"scale":1.0,"focused":false,"activeWorkspace":{"id":7,"name":"7"}}
            ]
            """;
        Assert.Equal(new[] { ("DP-1", 1, 4), ("HDMI-A-1", 2, 7) },
            Hyprland.ParseMonitors(json).Select(m => (m.Name, m.Id, m.Workspace)));
    }

    /// <summary>X11 has the display as it stands, Hyprland as it was before the turn.</summary>
    [Theory]
    [InlineData(0, 1920, 1080)]
    [InlineData(1, 1080, 1920)]
    [InlineData(2, 1920, 1080)]
    [InlineData(7, 1080, 1920)]
    public void ScaleOfATurnedMonitorIsRight(int transform, int x11Width, int x11Height)
    {
        var json = $$"""[{"name":"DP-1","width":1920,"height":1080,"scale":1.25,"transform":{{transform}}}]""";
        Assert.Equal(1.25, Hyprland.PixelsPerLogical(new Avalonia.PixelRect(0, 0, x11Width, x11Height), Hyprland.ParseMonitors(json)[0]), 6);
    }

    /// <summary>1 is maximized, which is not what the wall monitor asked for.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void ClientKnowsItsMonitorAndWhetherItIsFullscreen(int state, bool fullscreen)
    {
        var json = $$"""[{"address":"0xa","pid":42,"title":"QuickProtect","pinned":false,"fullscreen":{{state}},"monitor":3}]""";
        Assert.Equal(new Hyprland.Client("0xa", false, fullscreen, 3), Hyprland.FindClient(json, 42, "QuickProtect"));
    }

    /// <summary>
    /// What counts as "the user sees it". As Hyprland 0.57 reports it, where
    /// "visible" is true on a hidden workspace too.
    /// </summary>
    [Theory]
    [InlineData("3", false, "", true)]
    [InlineData("4", false, "", false)] // a workspace nobody looks at
    [InlineData("4", true, "", true)] // pinned: on every workspace
    [InlineData("special:qp", false, "", false)]
    [InlineData("special:qp", false, "special:qp", true)] // pulled up
    public void AWindowIsSeenOnTheWorkspaceShown(string workspace, bool pinned, string special, bool seen)
        => Assert.Equal(seen, IsInSight(Window(42, "QuickProtect", workspace, pinned), special));

    [Fact]
    public void AWindowIsNotSeenWhenCoveredHiddenOrOnADisplayThatIsOff()
    {
        var own = Window(42, "QuickProtect", "3", pinned: true);
        Assert.False(IsInSight(own, on: false));
        Assert.False(IsInSight(own.Replace("\"hidden\":false", "\"hidden\":true")));
        Assert.False(IsInSight(Window(42, "Front Door", "3")));
        Assert.False(IsInSight(Window(7, "QuickProtect", "3")));
        // A video somebody watches fullscreen, and a merely maximized window.
        Assert.False(IsInSight(own + "," + Window(7, "Film", "3", fullscreen: 2)));
        Assert.True(IsInSight(own + "," + Window(7, "Editor", "3", fullscreen: 1)));
        Assert.True(IsInSight(own + "," + Window(7, "Film", "4", fullscreen: 2)));
        Assert.True(IsInSight(own + "," + Window(7, "Film", "3", fullscreen: 2, monitor: 1)));
        Assert.True(IsInSight(Window(42, "QuickProtect", "3", fullscreen: 2)));
        // As releases before 0.42 say it.
        string Old(int mode) => Window(7, "Film", "3").Replace("\"fullscreen\":0", $"\"fullscreen\":true,\"fullscreenMode\":{mode}");
        Assert.False(IsInSight(own + "," + Old(0)));
        Assert.True(IsInSight(own + "," + Old(1)));
    }

    private static string Window(int pid, string title, string workspace, bool pinned = false, int fullscreen = 0, int monitor = 0)
        => $$"""{"address":"0xa","pid":{{pid}},"title":"{{title}}","visible":true,"hidden":false,"pinned":{{(pinned ? "true" : "false")}},"fullscreen":{{fullscreen}},"monitor":{{monitor}},"workspace":{"name":"{{workspace}}"} }""";

    private static bool IsInSight(string windows, string special = "", bool on = true)
        => Hyprland.IsInSight($"[{windows}]", $$"""
            [{"id":1,"name":"HDMI-A-1","dpmsStatus":true,"activeWorkspace":{"name":"9"},"specialWorkspace":{"name":""} },
             {"id":0,"name":"eDP-1","dpmsStatus":{{(on ? "true" : "false")}},"activeWorkspace":{"name":"3"},"specialWorkspace":{"name":"{{special}}"} }]
            """, 42, "QuickProtect");

    /// <summary>A bool now, an int in older versions.</summary>
    [Theory]
    [InlineData("""{"option": "xwayland:force_zero_scaling", "bool": true, "set": true }""", true)]
    [InlineData("""{"option": "xwayland:force_zero_scaling", "bool": false, "set": false }""", false)]
    [InlineData("""{"option": "xwayland:force_zero_scaling", "int": 1, "set": true }""", true)]
    [InlineData("""{"option": "xwayland:force_zero_scaling", "int": 0, "set": false }""", false)]
    public void ReadsAnOnOffOption(string json, bool on)
    {
        Assert.Equal(on, Hyprland.ParseSwitch(json));
    }
}
