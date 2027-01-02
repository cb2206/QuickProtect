using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.ViewModels;

/// <summary>
/// Backs the camera-grid panel: keeps the tile collection in sync with
/// <see cref="ProtectService.Cameras"/>, honoring the active layout profile's
/// visibility and ordering. Equivalent to the macOS PopoverContentView/CameraGridView state.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ProtectHub _service;
    private readonly AppSettings _settings;

    public ObservableCollection<CameraTileViewModel> Tiles { get; } = new();

    /// <summary>
    /// The same tiles in no particular order: the view places them by their
    /// frames, and moving an entry would rebuild its video surface.
    /// </summary>
    public ObservableCollection<CameraTileViewModel> TileViews { get; } = new();

    [ObservableProperty] private bool _isLoading;

    /// <summary>The service's error, translated (the service reports catalog keys or raw exception text).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowErrorBanner))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(HasTrouble))]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowGrid))]
    private bool _hasCameras;

    /// <summary>
    /// The controller's certificate changed. Every request fails until the user
    /// decides, so the certificate card replaces the error banner, the empty
    /// state and the (dead) grid.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCertificateChange))]
    [NotifyPropertyChangedFor(nameof(ShowErrorBanner))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowGrid))]
    [NotifyPropertyChangedFor(nameof(HasTrouble))]
    private CertificateChange? _certificateChange;

    public bool HasCertificateChange => CertificateChange != null;
    public bool ShowErrorBanner => !string.IsNullOrEmpty(ErrorMessage) && !HasCertificateChange;
    /// <summary>Not below an error: nobody knows then whether there are cameras.</summary>
    public bool ShowEmptyState => !HasCameras && !HasCertificateChange && !ShowErrorBanner;
    public bool ShowGrid => HasCameras && !HasCertificateChange;

    /// <summary>Header search box; filters visible tiles by camera name.</summary>
    [ObservableProperty] private string _searchQuery = "";

    /// <summary>
    /// Online, visible cameras whose stream plays or is only starting (header
    /// status pill). A lost one doesn't count until its picture is back.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreamCountLabel))]
    private int _streamCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrouble))]
    private bool _hasLostStreams;

    /// <summary>A stream or a console is away: the status pill isn't green then.</summary>
    public bool HasTrouble => HasLostStreams || ShowErrorBanner || HasCertificateChange;

    private void CountStreams()
    {
        var online = Tiles.Where(t => t.IsOnline).ToList();
        var lost = online.Count(t => t.IsStreamLost);
        StreamCount = online.Count - lost;
        HasLostStreams = lost > 0;
    }

    private void OnTileChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CameraTileViewModel.IsStreamLost)) CountStreams();
    }

    /// <summary>Localized "N streams" pill text (reuses the macOS catalog key).</summary>
    public string StreamCountLabel
        => Localization.Loc.Get("%lld streams").Replace("%lld", StreamCount.ToString());

    /// <summary>
    /// "· 4.2 Mbps" after the stream count: the download rate of all streams,
    /// refreshed once a second while the panel is shown; empty until the second
    /// sample (macOS: the same readout in the header pill).
    /// </summary>
    [ObservableProperty] private string _bitrateLabel = "";

    private readonly BitrateMeter _bitrateMeter = new();
    private readonly System.Diagnostics.Stopwatch _bitrateClock = System.Diagnostics.Stopwatch.StartNew();
    private DispatcherTimer? _bitrateTimer;

    /// <summary>Starts the header's bitrate readout (panel shown).</summary>
    public void StartBitrateUpdates()
    {
        _bitrateMeter.Reset();
        BitrateLabel = "";
        SampleBitrate();
        _bitrateTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => SampleBitrate());
        _bitrateTimer.Start();
    }

    /// <summary>Stops the readout (panel hidden): nobody sees it.</summary>
    public void StopBitrateUpdates() => _bitrateTimer?.Stop();

    /// <summary>One readout update (the timer's tick; tests call it directly, as no platform timer runs there).</summary>
    internal void SampleBitrate()
    {
        var bps = _bitrateMeter.Sample(StreamTraffic.TotalBytes, _bitrateClock.Elapsed);
        if (bps is { } rate)
            BitrateLabel = "· " + BitrateMeter.Format(rate, System.Globalization.CultureInfo.CurrentUICulture);
    }

    // In-panel layout-profile switcher (mirrors the macOS popover header menu).
    public ObservableCollection<string> ProfileNames { get; } = new();
    [ObservableProperty] private int _selectedProfileIndex;
    private IReadOnlyList<AppSettings.LayoutProfile> _profiles = Array.Empty<AppSettings.LayoutProfile>();
    private bool _suppressProfileSwitch;

    /// <summary>
    /// The camera shown enlarged in focus mode, or null for the grid. Focus uses
    /// a dedicated tile view model; its stream handle adopts the grid tile's
    /// client through the coordinator, so entry is instant and the quality
    /// upgrade happens in place.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFocusMode))]
    [NotifyPropertyChangedFor(nameof(IsGridMode))]
    [NotifyPropertyChangedFor(nameof(GridOnScreen))]
    private CameraTileViewModel? _focusTile;

    public bool IsFocusMode => FocusTile != null;
    public bool IsGridMode => FocusTile == null;

    /// <summary>The grid stays on screen behind a camera that is still growing out of it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridOnScreen))]
    private bool _gridLingers;
    public bool GridOnScreen => IsGridMode || GridLingers;

    /// <summary>Whether the focus view shows the on-screen PTZ pad and shortcut hints.</summary>
    public bool ShowFocusControls => _settings.ShowFocusOverlayControls;

    /// <summary>
    /// Fullscreen HUD: the focus chrome (top bar + controls) auto-hides after a
    /// few idle seconds in fullscreen and reappears on input (≈ the macOS
    /// AuroraFullscreenHUD). Always true outside fullscreen.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ControlsVisible))]
    private bool _chromeVisible = true;

    /// <summary>Bottom control bar: honors both the HUD state and the Settings toggle.</summary>
    public bool ControlsVisible => ChromeVisible && ShowFocusControls;

    /// <summary>Secondary-lens PiP (e.g. doorbell package camera) shown in focus, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSecondary))]
    private CameraTileViewModel? _secondaryTile;

    public bool HasSecondary => SecondaryTile != null;

    /// <summary>Transient status line (e.g. "Saved snapshot"), auto-clears.</summary>
    [ObservableProperty] private string? _statusToast;
    private int _toastToken;

    public async void ShowToast(string message)
    {
        StatusToast = message;
        var token = ++_toastToken;
        await Task.Delay(2500);
        if (token == _toastToken) StatusToast = null;
    }

    // MARK: - Grid layout

    /// <summary>Space the view has for tiles, and how many screen pixels one unit covers.</summary>
    private GridSize _viewport;
    private double _scale = 1;
    private readonly GridQualityBoard _qualityBoard = new();

    /// <summary>How the active profile arranges its cameras.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LayoutIcon))]
    private GridMode _gridMode;

    public Avalonia.Media.Geometry? LayoutIcon => Views.Icons.Find(LayoutIconKey(GridMode));

    /// <summary>Height of the scrolled content.</summary>
    [ObservableProperty] private double _gridContentHeight;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridScrollBar))]
    private bool _gridScrolls;
    public Avalonia.Controls.Primitives.ScrollBarVisibility GridScrollBar => GridScrolls
        ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;

    /// <summary>Cameras, layout or picture shapes changed: the panel may need another shape.</summary>
    public event EventHandler? GridShapeChanged;

    // MARK: - Fullscreen (the window keeps these up to date)

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderVisible))]
    [NotifyPropertyChangedFor(nameof(FullscreenToolTip))]
    private bool _isFullscreen;

    /// <summary>The fullscreen grid shows its header only while the pointer moves.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderVisible))]
    private bool _fullscreenHeaderVisible;

    public bool HeaderVisible => !IsFullscreen || FullscreenHeaderVisible;

    /// <summary>
    /// Fullscreen was entered from the grid, so leaving a camera goes back to
    /// the fullscreen grid instead of the window.
    /// </summary>
    public bool FullscreenStartedFromGrid { get; set; }

    /// <summary>The panel fills a display as a wall monitor until it is ended.</summary>
    [ObservableProperty] private bool _isWallMonitor;

    public string FullscreenToolTip
        => Localization.Loc.Get(IsFullscreen ? "Exit fullscreen (F)" : "Show all cameras fullscreen (F)");

    partial void OnIsFullscreenChanged(bool value)
    {
        FullscreenHeaderVisible = false;
        // The search box is out of sight there; a filter would just be missing cameras.
        if (value) SearchQuery = "";
    }

    // MARK: - Panel visibility

    private bool _panelHidden;

    /// <summary>The panel appeared: streams start, and the event feeds with them.</summary>
    public void PanelShown()
    {
        _panelHidden = false;
        StartAll();
        StartBitrateUpdates();
        UpdateActivityWatch();
        // A console that can't be reached is asked again while someone looks.
        _service.IsPanelOpen = true;
    }

    public void PanelHidden()
    {
        _panelHidden = true;
        _cameraToShow = null;
        _service.IsPanelOpen = false;
        StopBitrateUpdates();
        UpdateActivityWatch();
    }

    /// <summary>Highlights need the event feeds only while a grid is on screen.</summary>
    private void UpdateActivityWatch() => _service.WatchActivity(!_panelHidden && _settings.HighlightActivity);

    private void ApplyActivity()
    {
        foreach (var tile in Tiles) tile.Activity = ActivityOf(tile);
    }

    private ActivityKind? ActivityOf(CameraTileViewModel tile)
        => _settings.HighlightActivity && _service.Activity.TryGetValue(tile.Camera.Id, out var kind) ? kind : null;

    public MainViewModel(ProtectHub service, AppSettings settings)
    {
        _service = service;
        _settings = settings;
        // Nominal size until the view reports its real viewport (first layout pass).
        var size = settings.PanelSize() ?? (760, 520);
        _viewport = new GridSize(size.Width, size.Height);
        _service.PropertyChanged += OnServiceChanged;
        _settings.PropertyChanged += OnSettingsChanged;
        ErrorMessage = IssuesText();
        CertificateChange = _service.BlockingCertificateChange;
        RebuildProfiles();
        RebuildTiles();
    }

    /// <summary>The view's space for tiles changed.</summary>
    public void SetGridViewport(double width, double height, double scale)
    {
        if (width <= 0 || height <= 0) return;
        var viewport = new GridSize(width, height);
        if (viewport == _viewport && scale.Equals(_scale)) return;
        _viewport = viewport;
        _scale = scale;
        LayoutTiles();
    }

    /// <summary>
    /// Gives every tile its place, and with it the quality its size calls for.
    /// Tiles the search filters out take no room.
    /// </summary>
    private void LayoutTiles()
    {
        GridMode = _settings.GridModeFor(Tiles.Select(t => t.Camera));
        var shown = Tiles.Where(t => t.MatchesSearch).ToList();
        var layout = _settings.GridLayoutFor(shown.Select(t => t.Camera).ToList(), _viewport, GridMode);
        foreach (var tile in Tiles)
            tile.Place(tile.MatchesSearch ? layout.Frames.GetValueOrDefault(tile.Camera.Id) : default);
        GridContentHeight = layout.ContentSize.Height;
        GridScrolls = layout.Scrolls;
        // Resizing the panel isn't another arrangement: nothing glides then.
        var arrangement = (GridMode, _settings.FeaturedCameraId(), string.Join("|", shown.Select(t => t.Camera.Id)));
        var rearranged = _arrangement.Cameras.Length > 0 && arrangement != _arrangement;
        _arrangement = arrangement;
        TilesPlaced?.Invoke(rearranged);

        // Frozen while a camera is focused: nobody sees the others, and they
        // return to the size they had.
        if (IsFocusMode || layout.Frames.Count == 0) return;
        _qualityBoard.Update(layout.Frames, _scale);
        for (var i = 0; i < shown.Count; i++)
            shown[i].SetGridQuality(_qualityBoard.QualityFor(shown[i].Camera.Id), i);
    }

    private (GridMode Mode, string? Featured, string Cameras) _arrangement = (GridMode.Fit, null, "");

    /// <summary>The tiles have (new) places; true when they are arranged differently and should glide there.</summary>
    public event Action<bool>? TilesPlaced;

    private void OnGridChanged()
    {
        LayoutTiles();
        GridShapeChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// <paramref name="requested"/>, the size the user gave the panel, without
    /// the empty bars the grid would leave in it. <paramref name="chromeHeight"/>
    /// is everything above the grid.
    /// </summary>
    public GridSize ShapedPanelSize(GridSize requested, double chromeHeight, GridSize minimum)
    {
        if (!_settings.ShapePanelToGrid || !ShowGrid) return requested;
        // All of the profile's cameras: the panel doesn't jump while searching.
        var cameras = Tiles.Select(t => t.Camera).ToList();
        var mode = _settings.GridModeFor(cameras);
        if (mode == GridMode.Custom) return requested;
        return PanelShape.SettledSize(requested, size => PanelShape.ShapedSize(size, chromeHeight,
            _settings.GridLayoutFor(cameras, new GridSize(size.Width, size.Height - chromeHeight), mode), minimum));
    }

    // Order and icons of the layout menu.
    public static IReadOnlyList<GridMode> GridModes { get; } = [GridMode.Fit, GridMode.Featured, GridMode.Custom];

    public static string LayoutName(GridMode mode) => mode switch
    {
        GridMode.Featured => Localization.Loc.Get("One Large Camera"),
        GridMode.Custom => Localization.Loc.Get("Custom Sizes"),
        _ => Localization.Loc.Get("Fit All Cameras")
    };

    public static string LayoutIconKey(GridMode mode) => mode switch
    {
        GridMode.Featured => "Icon.LayoutFeatured",
        GridMode.Custom => "Icon.LayoutCustom",
        _ => "Icon.Grid"
    };

    public void SetGridMode(GridMode mode) => _settings.SetGridMode(mode);

    /// <summary>The large camera of the "One Large Camera" layout; null in the others.</summary>
    public string? LargeCameraId
    {
        get
        {
            if (GridMode != GridMode.Featured) return null;
            var saved = _settings.FeaturedCameraId();
            return Tiles.Any(t => t.Camera.Id == saved) ? saved : Tiles.FirstOrDefault()?.Camera.Id;
        }
    }

    public void ShowAsLargeCamera(CameraTileViewModel tile) => _settings.SetFeaturedCamera(tile.Camera.Id);

    private void RebuildProfiles()
    {
        _profiles = _settings.Profiles();
        _suppressProfileSwitch = true;
        ProfileNames.Clear();
        foreach (var p in _profiles) ProfileNames.Add(p.Name);
        var idx = _profiles.ToList().FindIndex(p => p.Id == _settings.ActiveProfileId);
        SelectedProfileIndex = idx < 0 ? 0 : idx;
        _suppressProfileSwitch = false;
    }

    partial void OnSelectedProfileIndexChanged(int value)
    {
        if (_suppressProfileSwitch || value < 0 || value >= _profiles.Count) return;
        // Tiles and the profile list refresh via OnSettingsChanged.
        _settings.SwitchProfile(_profiles[value].Id);
    }

    partial void OnSearchQueryChanged(string value)
    {
        var q = value.Trim();
        foreach (var tile in Tiles)
            tile.MatchesSearch = q.Length == 0
                || tile.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (tile.SiteBadge?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
        LayoutTiles();
    }

    private static string? Localize(string? message) => message is null ? null : Localization.Loc.Get(message);

    /// <summary>
    /// The error banner: with one site its message as before; with several, one
    /// "Site: message" line per site that currently contributes no cameras —
    /// the other sites' tiles keep streaming below it.
    /// </summary>
    private string? IssuesText()
    {
        var issues = _service.SiteIssues;
        if (issues.Count == 0) return null;
        if (_service.Sites.Count == 1) return Localize(issues[0].Message);
        return string.Join("\n", issues.Select(i =>
            $"{(i.SiteName.Length > 0 ? i.SiteName : Localization.Loc.Get("New Site"))}: {Localize(i.Message)}"));
    }

    private void OnServiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(ProtectHub.Cameras): RebuildTiles(); break;
                case nameof(ProtectHub.Activity): ApplyActivity(); break;
                case nameof(ProtectHub.IsLoading): IsLoading = _service.IsLoading; break;
                case nameof(ProtectHub.SiteIssues): ErrorMessage = IssuesText(); break;
                case nameof(ProtectHub.BlockingCertificateChange): CertificateChange = _service.BlockingCertificateChange; break;
                case nameof(ProtectHub.PtzErrorMessage):
                    // PTZ problems are per-camera feedback, never the grid's error card.
                    if (_service.PtzErrorMessage is { } ptzError)
                    {
                        ShowToast(Localization.Loc.Get(ptzError));
                        _service.ClearPtzError();
                    }
                    break;
            }
        });
    }

    /// <summary>
    /// Profile list or active profile changed — possibly from the settings
    /// dialog, which edits the same <see cref="AppSettings"/> — so the view
    /// dropdown and grid follow along.
    /// </summary>
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.ShowFocusOverlayControls))
        {
            // Settings toggle must reach an already-open focus view.
            Dispatcher.UIThread.Post(() =>
            {
                OnPropertyChanged(nameof(ShowFocusControls));
                OnPropertyChanged(nameof(ControlsVisible));
            });
            return;
        }
        if (e.PropertyName is nameof(AppSettings.ShowsSecondaryLensPip)
            or nameof(AppSettings.ShowsSecondaryLensPipInGrid))
        {
            Dispatcher.UIThread.Post(ApplySecondaryLensSettings);
            return;
        }
        switch (e.PropertyName)
        {
            case nameof(AppSettings.Profiles) or nameof(AppSettings.ActiveProfileId):
                Dispatcher.UIThread.Post(() =>
                {
                    RebuildProfiles();
                    RebuildTiles();
                });
                break;
            // Which cameras, and in which order.
            case nameof(AppSettings.IsHidden) or nameof(AppSettings.CameraOrder):
                Dispatcher.UIThread.Post(RebuildTiles);
                break;
            // Only where they go and how large they are.
            case nameof(AppSettings.GridModeFor) or nameof(AppSettings.SizeFor)
                or nameof(AppSettings.CachedAspectRatio) or nameof(AppSettings.ShapePanelToGrid):
                Dispatcher.UIThread.Post(OnGridChanged);
                break;
            case nameof(AppSettings.DefaultStreamQuality):
                Dispatcher.UIThread.Post(() =>
                {
                    for (var i = 0; i < Tiles.Count; i++) Tiles[i].ScheduleQualitySwitch(i);
                });
                break;
            case nameof(AppSettings.HighlightActivity):
                Dispatcher.UIThread.Post(() =>
                {
                    UpdateActivityWatch();
                    ApplyActivity();
                });
                break;
        }
    }

    /// <summary>
    /// A per-camera PiP toggle changed in Settings: start/stop the grid PiPs and,
    /// if a camera is focused, add or remove its focus PiP in place (macOS reacts
    /// live the same way).
    /// </summary>
    private void ApplySecondaryLensSettings()
    {
        foreach (var tile in Tiles) tile.RefreshGridPip();

        if (FocusTile is not { } ft) return;
        var lens = ft.Camera.Secondary;
        var wants = lens != null && _settings.ShowsSecondaryLensPip(ft.Camera.Id);
        if (wants && SecondaryTile == null)
        {
            var pip = new CameraTileViewModel(ft.Camera, _service, _settings, fixedQuality: lens!.Quality);
            SecondaryTile = pip;
            _ = pip.StartAsync();
        }
        else if (!wants && SecondaryTile is { } pip)
        {
            SecondaryTile = null;
            pip.Dispose();
        }
    }

    private void RebuildTiles()
    {
        var visible = _settings.OrderedCameras(_settings.VisibleCameras(_service.Cameras));
        var byId = Tiles.ToDictionary(t => t.Camera.Id);

        // Stop+drop tiles whose camera disappeared. Remove from the collection
        // first so the surface unsubscribes from a still-live client.
        foreach (var tile in Tiles.ToList())
            if (!visible.Any(c => c.Id == tile.Camera.Id))
            {
                Tiles.Remove(tile);
                TileViews.Remove(tile);
                tile.Dispose();
            }

        // Add/refresh in profile order.
        var toStart = new List<CameraTileViewModel>();
        for (var i = 0; i < visible.Count; i++)
        {
            var cam = visible[i];
            if (byId.TryGetValue(cam.Id, out var existing))
            {
                // Back online: it had no stream to come back to.
                if (!existing.IsOnline && cam.IsOnline && !existing.IsStarted && !IsFocusMode) toStart.Add(existing);
                existing.UpdateFrom(cam);
                var currentIndex = Tiles.IndexOf(existing);
                if (currentIndex != i && i < Tiles.Count) Tiles.Move(currentIndex, i);
            }
            else
            {
                var tile = new CameraTileViewModel(cam, _service, _settings) { GridHidden = IsFocusMode };
                tile.Activity = ActivityOf(tile);
                tile.PropertyChanged += OnTileChanged;
                Tiles.Insert(Math.Min(i, Tiles.Count), tile);
                TileViews.Add(tile);
                toStart.Add(tile);
            }
        }
        HasCameras = Tiles.Count > 0;
        CountStreams();
        OnSearchQueryChanged(SearchQuery); // re-apply filter to any new tiles, and lay all of them out
        // Only now do the new ones know their size, and with it their quality.
        // A hidden panel starts its streams when it opens.
        if (!_panelHidden) StartInTurns(toStart);
        GridShapeChanged?.Invoke(this, EventArgs.Empty);

        // The focus tile isn't in Tiles — refresh it too so the PTZ overlay
        // appears once capability enrichment lands mid-focus. A focused camera
        // that left the list (removed, or another controller configured) ends focus.
        if (FocusTile is { } ft)
        {
            if (_service.Cameras.FirstOrDefault(c => c.Id == ft.Camera.Id) is { } focused)
                ft.UpdateFrom(focused);
            else
                ExitFocus();
        }
        ShowRequestedCamera();
    }

    [RelayCommand]
    private async Task Refresh() => await _service.FetchCamerasAsync(forced: true);

    // MARK: - Tile context-menu actions (macOS grid-tile menu parity)

    /// <summary>Cameras hidden in the active profile (for the "Add Camera" submenu).</summary>
    public IReadOnlyList<Camera> HiddenCameras()
        => _service.Cameras.Where(c => _settings.IsHidden(c.Id)).ToList();

    /// <summary>
    /// Hidden cameras grouped by site for the "Add Camera" submenu: one group
    /// without a name while only one site exists, otherwise one per site.
    /// </summary>
    public IReadOnlyList<(string? SiteName, IReadOnlyList<Camera> Cameras)> HiddenCamerasBySite()
    {
        var hidden = HiddenCameras();
        if (!_settings.HasMultipleSites) return new[] { ((string?)null, hidden) };
        return _service.Sites
            .Select(site => (Name: (string?)(site.DisplayName.Length > 0 ? site.DisplayName : Localization.Loc.Get("New Site")),
                             Cameras: (IReadOnlyList<Camera>)hidden.Where(c => _service.SiteFor(c)?.Id == site.Id).ToList()))
            .Where(g => g.Cameras.Count > 0)
            .Select(g => (g.Name, g.Cameras))
            .ToList();
    }

    public void HideCamera(CameraTileViewModel tile)
    {
        _settings.SetHidden(true, tile.Camera.Id);
        RebuildTiles();
    }

    public void UnhideCamera(string cameraId)
    {
        _settings.SetHidden(false, cameraId);
        RebuildTiles();
    }

    public void SetTileSize(CameraTileViewModel tile, AppSettings.CameraSize? size)
        => _settings.SetSize(size, tile.Camera.Id);

    public AppSettings.CameraSize? SizeFor(CameraTileViewModel tile) => _settings.SizeFor(tile.Camera.Id);

    public void SetTileQuality(CameraTileViewModel tile, StreamQuality? quality)
    {
        _settings.SetStreamQuality(quality, tile.Camera.Id);
        _ = tile.StartAsync(); // re-resolve the desired quality in place
    }

    public StreamQuality? QualityFor(CameraTileViewModel tile) => _settings.StreamQualityFor(tile.Camera.Id);
    public StreamQuality DefaultQuality => _settings.DefaultStreamQuality;

    /// <summary>Open the camera's timeline in the Protect web UI (macOS "Open in Protect").</summary>
    /// <returns>False when the camera's console isn't known (any more).</returns>
    public bool OpenInProtect(CameraTileViewModel tile)
    {
        // The console this camera belongs to.
        if (_service.SiteFor(tile.Camera) is not { } site
            || _settings.ProtectUrl(ProtectWebPage.Timeline(tile.Camera.Id), site) is not { } url) return false;
        Platform.UrlOpener.Open(url);
        return true;
    }

    /// <summary>"Save Current View as New Profile…" (header profile menu parity).</summary>
    public void SaveCurrentViewAsProfile(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return;
        _settings.CreateProfile(trimmed);
    }

    /// <summary>
    /// Drag-reorder: move a visible tile to a new grid position and persist the
    /// profile order. Hidden cameras keep their slots — only the visible subset
    /// is rearranged within the full profile ordering.
    /// </summary>
    public void MoveTile(CameraTileViewModel tile, CameraTileViewModel target)
    {
        var from = Tiles.IndexOf(tile);
        var to = Tiles.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;

        // Dragging onto (or away) the large tile trades places with it.
        if (LargeCameraId is { } large && (target.Camera.Id == large || tile.Camera.Id == large))
        {
            _settings.SetFeaturedCamera(target.Camera.Id == large ? tile.Camera.Id : target.Camera.Id);
            return;
        }
        Tiles.Move(from, to);

        var full = _settings.OrderedCameras(_service.Cameras).Select(c => c.Id).ToList();
        var visible = Tiles.Select(t => t.Camera.Id).ToList();
        var queue = new Queue<string>(visible);
        for (var i = 0; i < full.Count; i++)
            if (visible.Contains(full[i]))
                full[i] = queue.Dequeue();
        _settings.SetCameraOrder(full);
    }

    /// <summary>
    /// Enter focus mode for <paramref name="camera"/>: stop the grid streams to
    /// free resources, then start a dedicated high-quality stream for the focused
    /// camera. Mirrors the macOS grid→focus transition.
    /// </summary>
    public void Focus(Camera camera)
    {
        if (IsFocusMode) return;
        // Grid streams keep running (shared clients): the focus tile adopts the
        // camera's live stream instantly and upgrades its quality in place, and
        // returning to the grid is immediate — the macOS behavior.
        foreach (var tile in Tiles) tile.GridHidden = true;
        var ft = new CameraTileViewModel(camera, _service, _settings);
        ft.SetFocused(true);
        FocusTile = ft;
        _ = ft.StartAsync();

        // Secondary-lens picture-in-picture (e.g. doorbell package camera).
        if (camera.Secondary is { } sec && _settings.ShowsSecondaryLensPip(camera.Id))
        {
            var pip = new CameraTileViewModel(camera, _service, _settings, fixedQuality: sec.Quality);
            SecondaryTile = pip;
            _ = pip.StartAsync();
        }
    }

    // MARK: - Detection alerts

    /// <summary>A clicked alert's camera that no site has listed yet, and until when it is waited for.</summary>
    private (string CameraId, DateTime Until)? _cameraToShow;
    private static readonly TimeSpan ShowRequestLifetime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Enlarges this camera, also one the layout or a search hides. A click can
    /// come before the cameras are known, or start the app; then it happens as
    /// soon as they are.
    /// </summary>
    public void ShowCamera(string cameraId)
    {
        _cameraToShow = (cameraId, DateTime.UtcNow + ShowRequestLifetime);
        ShowRequestedCamera();
    }

    private void ShowRequestedCamera()
    {
        if (_cameraToShow is not { } request) return;
        if (DateTime.UtcNow > request.Until)
        {
            _cameraToShow = null;
            return;
        }
        if (_service.Cameras.FirstOrDefault(c => c.Id == request.CameraId) is not { } camera) return;
        _cameraToShow = null;
        if (FocusTile?.Camera.Id == camera.Id) return;
        ExitFocus();
        Focus(camera);
    }

    /// <summary>
    /// Whether the panel shows this camera: enlarged, or with at least half of
    /// its tile in the part of the grid that <paramref name="scrolledBy"/> leaves in sight.
    /// </summary>
    public bool ShowsTile(string cameraId, double scrolledBy)
    {
        // After sleep its tile waits for the console, and shows no highlight either.
        if (!ShowGrid || _service.Cameras.FirstOrDefault(c => c.Id == cameraId) is not { } camera || _service.IsHeld(camera)) return false;
        if (FocusTile is { } focused) return focused.Camera.Id == cameraId;
        if (Tiles.FirstOrDefault(t => t.Camera.Id == cameraId) is not { MatchesSearch: true } tile
            || tile.TileWidth <= 0 || tile.TileHeight <= 0) return false;
        var width = Math.Min(tile.TileX + tile.TileWidth, _viewport.Width) - Math.Max(tile.TileX, 0);
        var height = Math.Min(tile.TileY + tile.TileHeight, scrolledBy + _viewport.Height) - Math.Max(tile.TileY, scrolledBy);
        return width > 0 && height > 0 && width * height >= tile.TileWidth * tile.TileHeight / 2;
    }

    /// <summary>
    /// Swap which lens is enlarged (main ⇄ secondary), like tapping the PiP on
    /// macOS. The two tiles simply trade places — both streams keep running, so
    /// the swap is instant and avoids re-allocating server-side streams (whose
    /// async release would race the re-creation).
    /// </summary>
    public void SwapSecondary()
    {
        if (FocusTile is not { } main || SecondaryTile is not { } pip) return;
        main.SwapPlaybackWith(pip);
    }

    /// <summary>Leave focus mode, stop PTZ motion, and restart the grid.</summary>
    public void ExitFocus()
    {
        if (FocusTile is not { } ft) return;
        var pip = SecondaryTile;
        ft.PtzStopAll();
        SecondaryTile = null;
        FocusTile = null;
        // Opened with a camera enlarged, the panel hasn't started the grid yet.
        // This camera's tile takes its stream over before the enlarged one lets go.
        if (!_panelHidden && Tiles.FirstOrDefault(t => t.Camera.Id == ft.Camera.Id) is { IsStarted: false } same)
            _ = same.StartAsync();
        pip?.Dispose();
        ft.Dispose(); // releases the high-quality desire → shared stream settles back down
        foreach (var tile in Tiles) tile.GridHidden = false;
        // The panel may have changed meanwhile; tiles that need another quality take turns.
        OnGridChanged();
        if (!_panelHidden) StartInTurns(Tiles.Where(t => !t.IsStarted).ToList());
    }

    /// <summary>
    /// Quiesce the hidden panel for the keep-alive grace: PTZ motion and audio
    /// stop immediately (macOS destroys the view tree at close), but the tile
    /// stream claims survive so the deferred teardown — or a quick reopen —
    /// finds them intact. Covers the secondary-lens PiP stream too.
    /// </summary>
    public void QuiesceForHide()
    {
        FocusTile?.PtzStopAll();
        FocusTile?.Client?.SetAudioActive(false);
        SecondaryTile?.Client?.SetAudioActive(false);
    }

    /// <summary>Stop all tiles and release their server-side allocations (panel hidden).</summary>
    public void StopAll()
    {
        FocusTile?.PtzStopAll();
        FocusTile?.Stop();
        SecondaryTile?.Stop();
        foreach (var tile in Tiles) tile.Stop();
        _service.CleanupStreams();
    }

    /// <summary>
    /// Start streams top-left → bottom-right in a cascade, like macOS:
    /// the grid lights up progressively instead of contending all at once.
    /// </summary>
    public void StartAll()
    {
        if (IsFocusMode) { _ = FocusTile!.StartAsync(); if (SecondaryTile is { } s) _ = s.StartAsync(); return; }
        StartInTurns(Tiles.ToList());
    }

    /// <summary>Each start may be a request, and the console takes only 10 a second.</summary>
    private const int StartIntervalMs = 110;

    private void StartInTurns(IReadOnlyList<CameraTileViewModel> tiles)
    {
        for (var i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            if (i == 0) { _ = tile.StartAsync(); continue; }
            _ = Task.Delay(i * StartIntervalMs).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
            {
                // Hidden, or removed from the grid, in the meantime.
                if (!_panelHidden && Tiles.Contains(tile)) _ = tile.StartAsync();
            }));
        }
    }

    public void Dispose()
    {
        _bitrateTimer?.Stop();
        _service.PropertyChanged -= OnServiceChanged;
        _settings.PropertyChanged -= OnSettingsChanged;
        var pip = SecondaryTile;
        var ft = FocusTile;
        var tiles = Tiles.ToList();
        // Unbind everything first, then dispose (surfaces unsubscribe on detach).
        SecondaryTile = null;
        FocusTile = null;
        Tiles.Clear();
        TileViews.Clear();
        pip?.Dispose();
        ft?.Dispose();
        foreach (var tile in tiles) tile.Dispose();
    }
}
