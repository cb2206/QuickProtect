using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.App.Services;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Views;

// The panel as a wall monitor (see WallMonitorController): fullscreen on a
// given display. Fullscreen always goes to the display the window is on, so it
// has to get there first, and a window manager may take its time with either.
public partial class MainWindow
{
    private WallMonitorController.Display? _wallDisplay;
    private DispatcherTimer? _wallTimer;
    private bool _wallTakesKeyboard;

    /// <summary>The display the wall monitor was sent to; null when the panel isn't one.</summary>
    public PixelRect? WallMonitorBounds => Vm is { IsWallMonitor: true } ? _wallDisplay?.Bounds : null;

    /// <summary>Fills <paramref name="display"/> with the grid. The panel must be showing.</summary>
    /// <param name="takeKeyboard">The user just picked the display. Filling it again
    /// later, after a display change, leaves the keyboard where it is.</param>
    public void FillDisplay(WallMonitorController.Display display, bool takeKeyboard = false)
    {
        // Still on its way there: what the user asked for stands.
        _wallTakesKeyboard = takeKeyboard || (_wallTakesKeyboard && _wallTimer is { IsEnabled: true });
        _wallDisplay = display;
        var attempts = 0;
        var next = 0;
        _wallTimer?.Stop();
        _wallTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _wallTimer.Tick += (_, _) =>
        {
            if (!IsVisible || Vm is not { IsWallMonitor: true })
            {
                _wallTimer.Stop();
                return;
            }
            if (IsFilling(display))
            {
                _wallTimer.Stop();
                // Moving it there left the keyboard behind.
                if (IsOverlay && _wallTakesKeyboard) Hyprland.FocusWindow(Title ?? "");
                return;
            }
            if (++attempts > 20)
            {
                _wallTimer.Stop();
                Log.Line($"[WallMonitor] the window manager didn't put the panel on {display.Name}");
                return;
            }
            // A request takes effect asynchronously: give it a few ticks.
            if (attempts >= next && StepTowards(display)) next = attempts + 4;
        };
        if (StepTowards(display)) next = 4;
        _wallTimer.Start();
    }

    /// <summary>
    /// The window manager ended the wall monitor's fullscreen (its own shortcut):
    /// there is no window to go back to, so the mode ends. Looked at a moment
    /// later, because losing its display can do the same and must only suspend it.
    /// </summary>
    private void CheckWallMonitorFullscreen()
    {
        if (!IsVisible || Vm is not { IsWallMonitor: true } || _wallTimer is { IsEnabled: true }) return;
        DispatcherTimer.RunOnce(() =>
        {
            if (!IsVisible || Vm is not { IsWallMonitor: true } || _wallTimer is { IsEnabled: true }) return;
            if (WindowState == WindowState.FullScreen) return;
            if (App.Instance.WallMonitor.Displays().FirstOrDefault(d => d.Id == _wallDisplay?.Id) is not { } display) return;
            // Gone and back before anyone noticed: fill it again.
            if (App.Instance.WallMonitor.DisplaysJustChanged) FillDisplay(display);
            else Hide();
        }, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Which display the window is on. Hyprland's own answer counts there: when
    /// a display returns, the window can belong to it with a stale X11 position.
    /// </summary>
    private bool IsOn(WallMonitorController.Display display)
    {
        if (!IsOverlay) return Screens.ScreenFromWindow(this)?.Bounds == display.Bounds;
        return Hyprland.OwnWindow(Title ?? "") is { } client
               && Hyprland.Monitors().Any(m => m.Name == display.Id && m.Id == client.MonitorId);
    }

    /// <summary>
    /// What Hyprland says counts there: it drops a fullscreen request made
    /// before it has mapped the window, and the window never learns of it.
    /// </summary>
    private bool IsFilling(WallMonitorController.Display display)
        => WindowState == WindowState.FullScreen && IsOn(display)
           && (!IsOverlay || Hyprland.OwnWindow(Title ?? "") is { Fullscreen: true });

    /// <summary>The next request on the way there; false when there was nothing to wait for.</summary>
    private bool StepTowards(WallMonitorController.Display display)
    {
        if (IsOverlay)
        {
            if (Hyprland.OwnWindow(Title ?? "") is not { } client) return false; // not mapped yet
            if (WindowState == WindowState.FullScreen && !client.Fullscreen)
            {
                WindowState = WindowState.Normal; // to be able to ask again
                return false;
            }
        }
        if (IsOn(display))
        {
            EnterFullscreen();
            return true;
        }
        // A fullscreen window can't be moved.
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        if (IsOverlay) return Hyprland.MoveToMonitor(Title ?? "", display.Id);
        var bounds = display.Bounds;
        Position = new PixelPoint(
            bounds.X + Math.Max(0, (bounds.Width - (int)(Width * RenderScaling)) / 2),
            bounds.Y + Math.Max(0, (bounds.Height - (int)(Height * RenderScaling)) / 2));
        return true;
    }
}
