using Avalonia.Controls;
using QuickProtect.App.Platform;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Views;

// "Always on top": a kept-open panel stays in front of other apps' windows, or
// with the switch off is an ordinary window they can cover. The tray icon and
// the hotkey then bring a covered panel forward instead of closing it unseen.
public partial class MainWindow
{
    /// <summary>
    /// The Hyprland overlay floats through its window type instead, and a popover
    /// goes away by itself. The switch is about the panel: a wall monitor has its
    /// display to itself and stays in front there, as it does without the switch.
    /// </summary>
    internal static bool StaysOnTop(bool overlay, bool keepOpen, bool alwaysOnTop, bool wallMonitor)
        => !overlay && keepOpen && (alwaysOnTop || wallMonitor);

    private void ApplyOnTop()
    {
        Topmost = StaysOnTop(IsOverlay, KeepsOpen, AppSettings.Shared.PanelAlwaysOnTop, Vm is { IsWallMonitor: true });
        // Last, so Settings stays above the panel while the switch is flipped.
        App.Instance.KeepSettingsAbovePanel();
    }

    /// <summary>A long-lived window that others can cover.</summary>
    private bool IsOrdinaryWindow => !IsOverlay && KeepsOpen && !Topmost;

    /// <summary>When the focus went from the panel to another window; null while the panel
    /// has it, and until the panel has had it since it last came forward.</summary>
    private long? _focusLeftAt;

    private void WatchFocus()
    {
        Activated += (_, _) => _focusLeftAt = null;
        Deactivated += (_, _) => _focusLeftAt = Environment.TickCount64;
    }

    /// <summary>
    /// The panel is open, but the user can't see it: the tray icon and the hotkey
    /// then bring it forward.
    /// </summary>
    public bool IsOutOfSight
        => OutOfSight(IsOverlay, WindowState == WindowState.Minimized, IsOnAnotherDesktop, IsOrdinaryWindow, () => IsCovered);

    /// <summary>
    /// Nothing covers a panel that is on top, but it can be minimized, or stay behind
    /// on another virtual desktop. The Hyprland overlay closes with its workspace.
    /// </summary>
    internal static bool OutOfSight(bool overlay, bool minimized, bool onAnotherDesktop, bool ordinary, Func<bool> covered)
        => !overlay && (minimized || onAnotherDesktop || (ordinary && covered()));

    private bool IsOnAnotherDesktop
        => OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle && WindowsCover.IsOnAnotherDesktop(handle.Handle);

    /// <summary>
    /// On Linux an app can't tell what covers it (through XWayland it doesn't even
    /// see the Wayland windows), so there the focus decides.
    /// </summary>
    private bool IsCovered
        => OperatingSystem.IsWindows()
            ? TryGetPlatformHandle() is { } handle
              && WindowsCover.IsCovered(handle.Handle, Screens.All.Select(s => s.WorkingArea))
            : WasLeft(_focusLeftAt, Environment.TickCount64);

    /// <summary>
    /// The user has gone on to another window, which may cover the panel. Not if
    /// that was just now: opening the tray menu takes the focus too, and choosing
    /// "Open QuickProtect" there has to be able to close the panel. Nor if the panel
    /// never got the focus after coming forward (<paramref name="focusLeftAt"/> is
    /// null): asking once more wouldn't help.
    /// </summary>
    internal static bool WasLeft(long? focusLeftAt, long nowMs) => focusLeftAt is { } at && nowMs - at > FocusGraceMs;

    private const long FocusGraceMs = 2000;

    /// <summary>In front of the other windows, with the keyboard.</summary>
    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (IsOrdinaryWindow)
        {
            // Activating alone can be refused, and then leaves the panel where it
            // is. Coming back from "on top" puts it in front of all ordinary windows.
            Topmost = true;
            Topmost = false;
        }
        _focusLeftAt = null;
        Activate();
    }
}
