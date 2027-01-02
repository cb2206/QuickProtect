using Avalonia.Controls;
using QuickProtect.App.Platform;

namespace QuickProtect.App.Views;

// What detection alerts ask the panel: whether the user sees a camera there
// already, and to enlarge the one whose alert was clicked.
public partial class MainWindow
{
    /// <summary>
    /// Nobody needs an alert for a camera whose highlighted tile is in plain
    /// sight: on a panel nothing covers, and not hidden inside it.
    /// </summary>
    public bool ShowsCamera(string cameraId)
        => Vm is { } vm && IsVisible && WindowState != WindowState.Minimized
           && vm.ShowsTile(cameraId, GridScroll.Offset.Y) && IsInPlainSight();

    private bool IsInPlainSight()
    {
        if (WindowsSession.IsLocked || App.Instance.ScreenLock?.IsLocked == true) return false;
        if (IsOverlay) return Hyprland.IsInSight(Title ?? "");
        if (Topmost) return true;
        // Fullscreen no longer closes by itself, so another window may have come over it.
        if (WindowState == WindowState.FullScreen) return IsActive;
        // A popover closes as soon as the user goes elsewhere.
        return !KeepsOpen;
    }

    public void ShowCamera(string cameraId) => Vm?.ShowCamera(cameraId);
}
