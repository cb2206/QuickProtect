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
