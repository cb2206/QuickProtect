using System.ComponentModel;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Services;

/// <summary>
/// Detection alerts: which event feeds run for them, the notification, and where
/// clicking it leads. Which detections become an alert is
/// <see cref="AlertCoordinator"/>'s to say. Port of the macOS
/// <c>AppDelegate+Alerts</c>. Everything here runs on the UI thread.
/// </summary>
public sealed class AlertController : IDisposable
{
    /// <summary>What the alerts need from the windows around them.</summary>
    /// <param name="IsInView">Somebody can see this camera's highlighted tile right now.</param>
    /// <param name="OpenCamera">Brings up the panel with this camera enlarged.</param>
    public sealed record Surroundings(Func<string, bool> IsInView, Action<string> OpenCamera, Action<string> OpenUrl);

    private readonly AppSettings _settings;
    private readonly ProtectHub _hub;
    private readonly IPowerSignal _power;
    private readonly Surroundings _app;
    private readonly AlertCoordinator _coordinator;
    private bool _disposed;

    public AlertController(AppSettings settings, ProtectHub hub, IAlertNotifier notifier, IPowerSignal power, Surroundings app)
    {
        _settings = settings;
        _hub = hub;
        Notifier = notifier;
        _power = power;
        _app = app;
        _coordinator = new AlertCoordinator(settings, new AlertCoordinator.Surroundings(
            Camera: FindCamera,
            RefreshCameras: () => _hub.FetchCamerasAsync(),
            IsInView: app.IsInView,
            Present: Present));
        _hub.Detected += OnDetected;
        _settings.PropertyChanged += OnSettingChanged;
        _power.Suspending += _hub.SuspendActivity;
        // The feeds keep trying by themselves until the network is back.
        _power.Resumed += _hub.ResumeActivity;
        notifier.Clicked += OnClicked;
        ApplyWatch();
        // Asked at once, so Settings can say what's wrong before the first alert.
        // Not without need: on Windows this registers the app for notifications.
        if (settings.UsesAlertMode(AlertMode.Notification)) _ = notifier.RefreshAccessAsync();
    }

    public IAlertNotifier Notifier { get; }

    /// <summary>The notification being prepared, so tests can await it.</summary>
    internal Task LastNotification { get; private set; } = Task.CompletedTask;

    private Camera? FindCamera(string id) => _hub.Cameras.FirstOrDefault(c => c.Id == id);

    private void OnDetected(CameraDetection detection) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) _coordinator.Handle(detection);
    });

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AppSettings.AlertsPaused) or nameof(AppSettings.AlertModeFor))) return;
        ApplyWatch();
        if (e.PropertyName == nameof(AppSettings.AlertModeFor) && _settings.UsesAlertMode(AlertMode.Notification))
            _ = Notifier.RefreshAccessAsync();
    }

    /// <summary>The feeds run for alerts also while the panel is closed, but not while alerts are paused.</summary>
    private void ApplyWatch()
        => _hub.WatchForAlerts(_settings.AlertsPaused ? new HashSet<string>() : _settings.AlertingCameraIds);

    private void Present(CameraAlert alert, AlertMode mode)
    {
        if (mode == AlertMode.Notification) LastNotification = NotifyAsync(alert);
    }

    private async Task NotifyAsync(CameraAlert alert)
    {
        var image = await _hub.FetchAlertImageAsync(alert.Camera);
        // Paused or switched off while the image was on its way.
        if (_disposed || _settings.AlertsPaused || _settings.AlertModeFor(alert.Camera.Id) != AlertMode.Notification) return;
        await Notifier.PostAsync(new AlertNotice(alert.EventId, alert.Camera.Id,
            $"{CameraTileViewModel.LabelFor(alert.Kind)} · {alert.Camera.Name}",
            _hub.SiteBadge(alert.Camera) is { Length: > 0 } site ? site : null,
            alert.StartedAt, _settings.AlertSound, image));
    }

    // MARK: - Clicking an alert

    private void OnClicked(AlertLink link) => Dispatcher.UIThread.Post(() => Open(link));

    public void Open(AlertLink link)
    {
        if (_disposed) return;
        if (link.OpensRecording) _ = OpenRecordingAsync(link);
        else _app.OpenCamera(link.CameraId);
    }

    internal async Task OpenRecordingAsync(AlertLink link)
    {
        // A click can start the app, before it knows any camera.
        if (FindCamera(link.CameraId) == null) await _hub.FetchCamerasAsync();
        if (FindCamera(link.CameraId) is not { } camera || _hub.SiteFor(camera) is not { } site
            || _settings.ProtectUrl(ProtectWebPage.Timeline(camera.Id, link.StartedAt), site) is not { } url)
        {
            Log.Line("[Alerts] no recording to open: the camera isn't known");
            return;
        }
        _app.OpenUrl(url);
    }

    public void Dispose()
    {
        _disposed = true;
        _hub.Detected -= OnDetected;
        _settings.PropertyChanged -= OnSettingChanged;
        _power.Suspending -= _hub.SuspendActivity;
        _power.Resumed -= _hub.ResumeActivity;
        Notifier.Clicked -= OnClicked;
        Notifier.Dispose();
    }
}
