using QuickProtect.Core.Models;

namespace QuickProtect.Core.Services;

/// <summary>What a detection on a camera does while nobody is looking at its tile.</summary>
public enum AlertMode { Off, Notification, LiveVideo }

public static class AlertModes
{
    /// <summary>The stored name, the same as in the macOS app's preferences.</summary>
    public static string RawValue(this AlertMode mode) => mode switch
    {
        AlertMode.Notification => "notification",
        AlertMode.LiveVideo => "liveVideo",
        _ => "off"
    };

    /// <summary>A choice made by a newer version counts as off, not as a notification.</summary>
    public static AlertMode FromRawValue(string? raw) => raw switch
    {
        "notification" => AlertMode.Notification,
        "liveVideo" => AlertMode.LiveVideo,
        _ => AlertMode.Off
    };
}

// Detection alerts: per camera whether and for what. Global like pins, not part
// of a layout profile. Keys and values are those of the macOS app.
public sealed partial class AppSettings
{
    private static class AlertKeys
    {
        public const string Modes = "unifi.alertModes";
        public const string Kinds = "unifi.alertKinds";
        public const string Paused = "unifi.alertsPaused";
        public const string Sound = "unifi.alertSound";
        public const string Corner = "unifi.alertCorner";
        public const string WindowWidth = "unifi.alertWindowWidth";
        public const string RungCameras = "unifi.rungCameras";
    }

    private void LoadAlerts()
    {
        _alertsPaused = _prefs.GetBool(AlertKeys.Paused) ?? false;
        _alertSound = _prefs.GetBool(AlertKeys.Sound) ?? true;
        _alertCorner = AlertCorners.FromRawValue(_prefs.GetString(AlertKeys.Corner)) ?? AlertCorner.BottomRight;
    }

    private bool _alertsPaused;
    /// <summary>Silences every camera's alerts without changing the choices.</summary>
    public bool AlertsPaused
    {
        get => _alertsPaused;
        set
        {
            if (_alertsPaused == value) return;
            _alertsPaused = value;
            _prefs.SetBool(AlertKeys.Paused, value);
            Raise();
        }
    }

    private bool _alertSound;
    /// <summary>Whether an alert plays a sound. Default on.</summary>
    public bool AlertSound
    {
        get => _alertSound;
        set { _alertSound = value; _prefs.SetBool(AlertKeys.Sound, value); Raise(); }
    }

    private AlertCorner _alertCorner;
    /// <summary>Where the live windows of alerts open.</summary>
    public AlertCorner AlertCorner
    {
        get => _alertCorner;
        set { _alertCorner = value; _prefs.SetString(AlertKeys.Corner, value.RawValue()); Raise(); }
    }

    /// <summary>How wide the user made the live windows of alerts.</summary>
    public double AlertWindowWidth
    {
        get => _prefs.GetDouble(AlertKeys.WindowWidth) ?? 400;
        set => _prefs.SetDouble(AlertKeys.WindowWidth, value);
    }

    public AlertMode AlertModeFor(string id) => AlertModes.FromRawValue(GetStringMap(AlertKeys.Modes).GetValueOrDefault(id));

    public void SetAlertMode(AlertMode mode, IEnumerable<string> ids)
    {
        var modes = GetStringMap(AlertKeys.Modes);
        // Off is the default, so the stored cameras are exactly those that alert.
        foreach (var id in ids)
            if (mode == AlertMode.Off) modes.Remove(id); else modes[id] = mode.RawValue();
        _prefs.SetJson(AlertKeys.Modes, modes);
        Raise(nameof(AlertModeFor));
    }

    /// <summary>Cameras whose alerts are on, whether or not they are paused.</summary>
    public IReadOnlySet<string> AlertingCameraIds
        => GetStringMap(AlertKeys.Modes).Where(m => AlertModes.FromRawValue(m.Value) != AlertMode.Off).Select(m => m.Key).ToHashSet();

    /// <summary>Whether any camera alerts this way.</summary>
    public bool UsesAlertMode(AlertMode mode) => GetStringMap(AlertKeys.Modes).ContainsValue(mode.RawValue());

    /// <summary>For cameras that are gone with their site.</summary>
    public void ForgetAlerts(IReadOnlySet<string> ids)
    {
        var modes = GetStringMap(AlertKeys.Modes);
        var kinds = AlertKindMap();
        var rung = RungCameras();
        if (ids.Count(modes.Remove) > 0) _prefs.SetJson(AlertKeys.Modes, modes);
        if (ids.Count(kinds.Remove) > 0) _prefs.SetJson(AlertKeys.Kinds, kinds);
        if (rung.RemoveAll(ids.Contains) > 0) _prefs.SetJson(AlertKeys.RungCameras, rung);
        if (ids.Count > 0) Raise(nameof(AlertModeFor));
    }

    private Dictionary<string, List<string>> AlertKindMap()
        => _prefs.GetJson<Dictionary<string, List<string>>>(AlertKeys.Kinds) ?? new();

    private static readonly ActivityKind[] Objects =
        { ActivityKind.Person, ActivityKind.Vehicle, ActivityKind.Animal, ActivityKind.Package };
    private static readonly ActivityKind[] UsualObjects = { ActivityKind.Person, ActivityKind.Package };

    /// <summary>
    /// The detections <paramref name="camera"/> alerts for. Kept while its alerts
    /// are off, so turning them back on restores the choice. Until the user
    /// chooses: what usually matters, else whatever objects the camera tells
    /// apart, else motion. Always with rings, which a doorbell may not offer
    /// before its first.
    /// </summary>
    public IReadOnlySet<ActivityKind> AlertKindsFor(Camera camera)
    {
        if (AlertKindMap().TryGetValue(camera.Id, out var raw))
            return raw.Select(ActivityKinds.FromRawValue).OfType<ActivityKind>().ToHashSet();
        var objects = camera.SupportedActivity().Intersect(Objects).ToHashSet();
        var chosen = objects.Intersect(UsualObjects).ToHashSet();
        if (chosen.Count == 0) chosen = objects.Count > 0 ? objects : new() { ActivityKind.Motion };
        chosen.Add(ActivityKind.Ring);
        return chosen;
    }

    public void SetAlertKinds(IEnumerable<ActivityKind> kinds, string id)
    {
        var map = AlertKindMap();
        map[id] = kinds.Distinct().Order().Select(k => k.RawValue()).ToList();
        _prefs.SetJson(AlertKeys.Kinds, map);
        Raise(nameof(AlertKindsFor));
    }

    // MARK: Doorbells

    private List<string> RungCameras() => _prefs.GetJson<List<string>>(AlertKeys.RungCameras) ?? new();

    /// <summary>
    /// Cameras that have rung: the controller doesn't say which are doorbells
    /// (see <see cref="Camera.SupportedActivity"/>).
    /// </summary>
    public bool HasRung(string id) => RungCameras().Contains(id);

    public void NoteRing(string id)
    {
        var rung = RungCameras();
        if (rung.Contains(id)) return;
        rung.Add(id);
        _prefs.SetJson(AlertKeys.RungCameras, rung);
        Raise(nameof(HasRung));
    }
}
