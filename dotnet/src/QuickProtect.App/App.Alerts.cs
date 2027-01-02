using Avalonia.Controls;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.App.Services;
using QuickProtect.Core.Services;

namespace QuickProtect.App;

// Detection alerts: what they need from the panel and the tray menu, and the
// clicks that arrive as a start of the app (Windows).
public partial class App
{
    public AlertController Alerts { get; private set; } = null!;

    /// <summary>Null without an alerting camera, and where the platform is asked directly (Windows, Hyprland).</summary>
    internal LinuxScreenLock? ScreenLock { get; private set; }

    private AlertLinkChannel? _alertLinks;

    private void SetupAlerts()
    {
        var live = new LiveAlertManager(Settings, camera => new LiveAlertWindow(camera, Hub, Settings));
        PinnedWindows.Opening += live.Close;
        Alerts = new AlertController(Settings, Hub, AlertNotifierFactory.Create(), live, new AlertController.Surroundings(
            IsInView: id => Settings.HighlightActivity && _mainWindow?.ShowsCamera(id) == true,
            HasWindow: PinnedWindows.HasWindow,
            OpenCamera: OpenCamera,
            OpenUrl: UrlOpener.Open,
            PlaySound: AlertSound.Play));
        WatchScreenLock();
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.AlertModeFor)) Dispatcher.UIThread.Post(WatchScreenLock);
        };
        if (!OperatingSystem.IsWindows()) return;
        _alertLinks = AlertLinkChannel.Listen(AlertLinkChannel.Name, text =>
        {
            if (Program.ParseAlertLink(text) is { } link) Dispatcher.UIThread.Post(() => OpenAlert(link));
        });
    }

    private void WatchScreenLock()
    {
        if (!OperatingSystem.IsLinux() || Hyprland.IsRunning) return;
        if (Settings.AlertingCameraIds.Count > 0) ScreenLock ??= new LinuxScreenLock();
        else
        {
            ScreenLock?.Dispose();
            ScreenLock = null;
        }
    }

    private void OpenAlert(AlertLink link)
    {
        if (Settings.HasCompletedOnboarding) Alerts.Open(link);
    }

    /// <summary>
    /// Brings the panel forward with this camera enlarged, also when the layout
    /// or a search hides it. The grid takes the request once it knows the camera.
    /// </summary>
    private void OpenCamera(string cameraId)
    {
        var window = EnsureMainWindow();
        // On another display it may be out of sight; the click was on this one.
        var comesOver = window.IsOnAnotherDisplay;
        if (comesOver) ReopenOnFocusedDisplay(window);
        // Before it shows, so the grid's streams don't start for nothing, and
        // after it was hidden, which drops such a request.
        window.ShowCamera(cameraId);
        if (comesOver) return;
        if (window.IsVisible)
        {
            window.BringForward();
            // Hyprland ignores a window that asks for the focus itself.
            if (Hyprland.IsRunning) Hyprland.FocusWindow(window.Title ?? "");
        }
        else OpenPanel();
    }

    private NativeMenuItem PauseAlertsItem()
    {
        // The catalog tells keys apart without regard to case, and Settings has "Pause alerts".
        var item = new NativeMenuItem(Localization.Loc.Get("Pause Alerts (menu)"))
        {
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = Settings.AlertsPaused
        };
        item.Click += (_, _) => Settings.AlertsPaused = !Settings.AlertsPaused;
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.AlertsPaused))
                Dispatcher.UIThread.Post(() => item.IsChecked = Settings.AlertsPaused);
        };
        return item;
    }

    private void CloseAlerts()
    {
        _alertLinks?.Dispose();
        Alerts.Dispose();
        ScreenLock?.Dispose();
    }
}
