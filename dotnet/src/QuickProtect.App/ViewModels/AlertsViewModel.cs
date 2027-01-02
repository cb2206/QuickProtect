using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuickProtect.App.Localization;
using QuickProtect.App.Platform;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.ViewModels;

/// <summary>
/// Settings > Alerts: which cameras alert, for which detections, and how. Port
/// of the macOS <c>SettingsView+AlertsTab</c>.
/// </summary>
public sealed partial class AlertsViewModel : ObservableObject
{
    private readonly ProtectHub _hub;
    private readonly AppSettings _settings;
    private readonly IAlertNotifier? _notifier;

    public AlertsViewModel(ProtectHub hub, AppSettings settings, IAlertNotifier? notifier)
    {
        _hub = hub;
        _settings = settings;
        _notifier = notifier;
        _hub.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProtectHub.Cameras)) Dispatcher.UIThread.Post(Rebuild);
        };
        _settings.LayoutProfileChanged += (_, _) => Dispatcher.UIThread.Post(Rebuild);
        _settings.PropertyChanged += OnSettingChanged;
        if (_notifier != null) _notifier.AccessChanged += () => Dispatcher.UIThread.Post(RefreshNotice);
        Rebuild();
    }

    public ObservableCollection<AlertSiteViewModel> Sites { get; } = new();

    [ObservableProperty] private bool _hasCameras;

    public bool IsPaused
    {
        get => _settings.AlertsPaused;
        set => _settings.AlertsPaused = value;
    }

    public bool PlaysSound
    {
        get => _settings.AlertSound;
        set => _settings.AlertSound = value;
    }

    public string SoundHint { get; } = Loc.Get(OperatingSystem.IsWindows()
        ? "Uses the sounds of Windows."
        : "Uses your desktop's notification sound, or a short chime if it has none.");

    // In the order of AlertMode.
    public static IReadOnlyList<string> ModeNames => [Loc.Get("Off"), Loc.Get("Notification"), Loc.Get("Live video")];

    private static readonly AlertCorner[] Corners =
        [AlertCorner.TopLeft, AlertCorner.TopRight, AlertCorner.BottomLeft, AlertCorner.BottomRight];
    public IReadOnlyList<string> CornerNames { get; } =
        [Loc.Get("Top left"), Loc.Get("Top right"), Loc.Get("Bottom left"), Loc.Get("Bottom right")];

    public bool UsesLiveVideo => _settings.UsesAlertMode(AlertMode.LiveVideo);

    public int CornerIndex
    {
        get => Array.IndexOf(Corners, _settings.AlertCorner);
        set
        {
            if (value >= 0 && value < Corners.Length) _settings.AlertCorner = Corners[value];
        }
    }

    /// <summary>-1 while the cameras differ. Counts those of a site that is down, too.</summary>
    public int CommonModeIndex
    {
        get
        {
            var modes = _settings.AlertingCameraIds.Concat(Rows.Select(r => r.Camera.Id))
                .Select(_settings.AlertModeFor).Distinct().ToList();
            return modes.Count == 1 ? (int)modes[0] : -1;
        }
        set
        {
            if (value < 0 || value == CommonModeIndex) return;
            var mode = (AlertMode)value;
            // Off means off: also for cameras whose site doesn't answer right now.
            var listed = Rows.Select(r => r.Camera.Id);
            _settings.SetAlertMode(mode, mode == AlertMode.Off ? listed.Concat(_settings.AlertingCameraIds) : listed);
        }
    }

    private IEnumerable<AlertCameraViewModel> Rows => Sites.SelectMany(s => s.Cameras);

    // MARK: - When notifications can't appear

    /// <summary>Why no notification can appear, while cameras are set to send some; null when they can.</summary>
    public string? Notice => !_settings.UsesAlertMode(AlertMode.Notification) ? null : _notifier?.Access switch
    {
        NotificationAccess.TurnedOff => Loc.Get("Notifications are turned off for QuickProtect, so none can appear."),
        NotificationAccess.Unavailable => Loc.Get("Nothing on this computer shows notifications right now, so none can appear. Live video works without them."),
        _ => null
    };

    public bool HasNotice => Notice != null;

    private bool LeadsToSystemSettings => _notifier is { HasSystemSettings: true, Access: NotificationAccess.TurnedOff };

    public string NoticeButton => Loc.Get(LeadsToSystemSettings ? "Open Windows Settings" : "Retry");

    [RelayCommand]
    private void ResolveNotice()
    {
        if (LeadsToSystemSettings) _notifier!.OpenSystemSettings();
        else RefreshAccess();
    }

    /// <summary>The section was opened, or the user is back from the system's settings.</summary>
    public void RefreshAccess()
    {
        if (_notifier != null && _settings.UsesAlertMode(AlertMode.Notification)) _ = _notifier.RefreshAccessAsync();
    }

    private void RefreshNotice()
    {
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(NoticeButton));
    }

    // MARK: - Following the settings

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.AlertsPaused): Post(nameof(IsPaused)); break;
            case nameof(AppSettings.AlertSound): Post(nameof(PlaysSound)); break;
            case nameof(AppSettings.AlertCorner): Post(nameof(CornerIndex)); break;
            case nameof(AppSettings.AlertModeFor) or nameof(AppSettings.AlertKindsFor) or nameof(AppSettings.HasRung):
                Dispatcher.UIThread.Post(RefreshRows);
                break;
            // Names and number of sites are on the cards.
            case nameof(AppSettings.Sites): Dispatcher.UIThread.Post(Rebuild); break;
        }
    }

    private void Post(string property) => Dispatcher.UIThread.Post(() => OnPropertyChanged(property));

    private void RefreshRows()
    {
        foreach (var row in Rows) row.Refresh();
        OnPropertyChanged(nameof(CommonModeIndex));
        OnPropertyChanged(nameof(UsesLiveVideo));
        RefreshNotice();
    }

    private void Rebuild()
    {
        Sites.Clear();
        var cameras = _settings.OrderedCameras(_hub.Cameras).Select(c => new AlertCameraViewModel(c, _settings)).ToList();
        if (!_settings.HasMultipleSites)
        {
            if (cameras.Count > 0) Sites.Add(new AlertSiteViewModel(Loc.Get("Cameras"), cameras));
        }
        else
        {
            foreach (var site in _hub.Sites)
            {
                var own = cameras.Where(c => _hub.SiteFor(c.Camera)?.Id == site.Id).ToList();
                if (own.Count > 0) Sites.Add(new AlertSiteViewModel(site.DisplayName.Length > 0 ? site.DisplayName : Loc.Get("New Site"), own));
            }
        }
        HasCameras = Sites.Count > 0;
        RefreshRows();
    }
}

/// <summary>One card of cameras: all of them, or a site's.</summary>
public sealed record AlertSiteViewModel(string Title, IReadOnlyList<AlertCameraViewModel> Cameras);

/// <summary>One camera: whether it alerts and, while it does, for which detections.</summary>
public sealed partial class AlertCameraViewModel : ObservableObject
{
    private readonly AppSettings _settings;

    public AlertCameraViewModel(Camera camera, AppSettings settings)
    {
        Camera = camera;
        _settings = settings;
        Refresh();
    }

    public Camera Camera { get; }
    public string Name => Camera.Name;
    public static IReadOnlyList<string> ModeNames => AlertsViewModel.ModeNames;

    /// <summary>The detections the camera offers.</summary>
    public ObservableCollection<AlertKindViewModel> Kinds { get; } = new();

    public int ModeIndex
    {
        get => (int)_settings.AlertModeFor(Camera.Id);
        set
        {
            if (value >= 0 && value != ModeIndex) _settings.SetAlertMode((AlertMode)value, [Camera.Id]);
        }
    }

    public bool IsOn => _settings.AlertModeFor(Camera.Id) != AlertMode.Off;

    /// <summary>On, but none of the detections it can report is chosen.</summary>
    public bool NeverAlerts => IsOn && !Kinds.Any(k => k.IsChosen);

    public void Refresh()
    {
        var offered = Camera.SupportedActivity(_settings.HasRung(Camera.Id));
        // A doorbell that has rung for the first time offers one more.
        if (!Kinds.Select(k => k.Kind).SequenceEqual(offered))
        {
            Kinds.Clear();
            foreach (var kind in offered) Kinds.Add(new AlertKindViewModel(kind, this));
        }
        foreach (var kind in Kinds) kind.Refresh();
        OnPropertyChanged(nameof(ModeIndex));
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(NeverAlerts));
    }

    internal bool Chooses(ActivityKind kind) => _settings.AlertKindsFor(Camera).Contains(kind);

    internal void Choose(ActivityKind kind, bool on)
    {
        var chosen = _settings.AlertKindsFor(Camera).ToHashSet();
        if (on ? chosen.Add(kind) : chosen.Remove(kind)) _settings.SetAlertKinds(chosen, Camera.Id);
    }
}

public sealed class AlertKindViewModel(ActivityKind kind, AlertCameraViewModel camera) : ObservableObject
{
    public ActivityKind Kind => kind;

    /// <summary>The bare name, for choosing; an alert says "Person detected".</summary>
    public string Name { get; } = Loc.Get(NameKey(kind));
    public Avalonia.Media.Geometry? Icon => CameraTileViewModel.IconFor(kind);

    public bool IsChosen
    {
        get => camera.Chooses(kind);
        set => camera.Choose(kind, value);
    }

    public void Refresh() => OnPropertyChanged(nameof(IsChosen));

    internal static string NameKey(ActivityKind kind) => kind switch
    {
        ActivityKind.Ring => "Ring",
        ActivityKind.Person => "Person",
        ActivityKind.Vehicle => "Vehicle",
        ActivityKind.Animal => "Animal",
        ActivityKind.Package => "Package",
        ActivityKind.Sound => "Sound",
        _ => "Motion"
    };
}
