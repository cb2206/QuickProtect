using QuickProtect.Core.Models;

namespace QuickProtect.Core.Services;

/// <summary>One detection the user is to be told about.</summary>
/// <param name="Kind">The most urgent of the detection types the user chose for the camera.</param>
public sealed record CameraAlert(string EventId, Camera Camera, ActivityKind Kind, DateTime StartedAt);

/// <summary>
/// Decides which detections become an alert. One per detection: whatever follows
/// about the same event stays quiet, whether it was shown, paused away or
/// already in view. Port of the macOS <c>AlertCoordinator</c>. Not thread-safe:
/// the app calls it on the UI thread, where a search for a camera also resumes.
/// </summary>
public sealed class AlertCoordinator
{
    /// <summary>What the coordinator asks the app.</summary>
    /// <param name="Camera">The camera for an event's device id; null while its site hasn't delivered a list.</param>
    /// <param name="RefreshCameras">Asks the sites for their cameras then.</param>
    /// <param name="IsInView">Somebody can see this camera's highlighted tile right now.</param>
    public sealed record Surroundings(
        Func<string, Camera?> Camera,
        Func<Task> RefreshCameras,
        Func<string, bool> IsInView,
        Action<CameraAlert, AlertMode> Present);

    private static readonly TimeSpan LookupInterval = TimeSpan.FromSeconds(30);

    private readonly AppSettings _settings;
    private readonly Surroundings _app;
    private readonly Func<DateTime> _now;
    private readonly RecentIds _settled = new(512);
    /// <summary>The latest search for a camera no site has listed yet, per camera id.</summary>
    private readonly Dictionary<string, (Task Task, DateTime StartedAt)> _lookups = new();

    public AlertCoordinator(AppSettings settings, Surroundings app, Func<DateTime>? now = null)
    {
        _settings = settings;
        _app = app;
        _now = now ?? (static () => DateTime.UtcNow);
    }

    public void Handle(CameraDetection detection)
    {
        if (detection.Kinds.Contains(ActivityKind.Ring)) _settings.NoteRing(detection.CameraId);
        // Begun before the feed ran: the app wasn't running, or nothing needed the feed yet.
        if (detection.PredatesFeed) _settled.Add(detection.EventId);
        var mode = _settings.AlertModeFor(detection.CameraId);
        if (mode == AlertMode.Off || _settled.Contains(detection.EventId)) return;
        // The feed can be up before the camera list is: at login, or after the
        // console was unreachable when the panel last opened.
        if (_app.Camera(detection.CameraId) is { } camera) Decide(detection, camera, mode);
        else _ = HandleOnceListedAsync(detection);
    }

    private async Task HandleOnceListedAsync(CameraDetection detection)
    {
        try
        {
            await LookUp(detection.CameraId);
            if (_app.Camera(detection.CameraId) != null) Handle(detection);
        }
        catch (Exception ex)
        {
            Log.Line($"[Alerts] no camera for an event: {ex.Message}");
        }
    }

    private void Decide(CameraDetection detection, Camera camera, AlertMode mode)
    {
        // Not settled without a match: a later update may name a chosen type.
        var matches = detection.Kinds.Intersect(_settings.AlertKindsFor(camera)).ToList();
        if (matches.Count == 0) return;
        var kind = matches.Min();
        _settled.Add(detection.EventId);

        var inView = _app.IsInView(camera.Id);
        Log.Line($"[Alerts] {kind.RawValue()} on {camera.Name}: "
            + (_settings.AlertsPaused ? "paused" : inView ? "tile in view" : mode.RawValue()));
        if (_settings.AlertsPaused || inView) return;
        _app.Present(new CameraAlert(detection.EventId, camera, kind, detection.StartedAt ?? _now()), mode);
    }

    /// <summary>
    /// Asks the sites for their cameras, at most every <see cref="LookupInterval"/>:
    /// a site whose list fails can still send a stream of events.
    /// </summary>
    private Task LookUp(string cameraId)
    {
        var now = _now();
        if (_lookups.TryGetValue(cameraId, out var last) && now - last.StartedAt < LookupInterval) return last.Task;
        var task = _app.RefreshCameras();
        _lookups[cameraId] = (task, now);
        return task;
    }
}
