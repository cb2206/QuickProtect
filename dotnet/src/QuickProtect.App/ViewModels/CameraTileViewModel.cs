using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using QuickProtect.App.Video;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.ViewModels;

/// <summary>
/// One camera tile: owns its <see cref="VideoStreamClient"/>, requests an
/// on-demand RTSP stream from the controller, and plays it through the FFmpeg
/// engine. Tracks the quality it actually got so the allocation can be released
/// on stop.
/// </summary>
public sealed partial class CameraTileViewModel : ObservableObject, IDisposable
{
    private readonly ProtectHub _service;
    private readonly AppSettings _settings;

    public Camera Camera { get; private set; }

    /// <summary>
    /// The shared stream client (owned by the coordinator), or null when the
    /// video engine is unavailable or the tile hasn't started yet. Observable so
    /// the bound <see cref="VideoSurface"/> follows PiP swaps.
    /// </summary>
    [ObservableProperty] private VideoStreamClient? _client;
    private VideoStreamCoordinator.Handle? _handle;
    private Action<VideoState>? _stateHandler;
    private Action<int, int>? _sizeHandler;
    private Action<bool>? _audioHandler;

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCenterSpinner))]
    private bool _isLoading;
    /// <summary>
    /// A controller snapshot stands in for the stream until its first frame
    /// (the grid dims it and shows a small corner spinner instead of the bar).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCenterSpinner))]
    [NotifyPropertyChangedFor(nameof(ShowsStill))]
    [NotifyPropertyChangedFor(nameof(ShowsStillSpinner))]
    private bool _showsPlaceholder;
    public bool ShowsCenterSpinner => IsLoading && !ShowsPlaceholder;
    /// <summary>
    /// The stream is gone and its last picture is still on screen, which must
    /// not pass for live video.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStill))]
    [NotifyPropertyChangedFor(nameof(ShowsStillSpinner))]
    private bool _isStale;
    /// <summary>The stream played or was to play, and is gone; one that only begins isn't lost.</summary>
    [ObservableProperty] private bool _isStreamLost;
    /// <summary>What is on screen isn't live: the view dims it.</summary>
    public bool ShowsStill => ShowsPlaceholder || IsStale;
    /// <summary>A reason on screen says more than a spinner.</summary>
    public bool ShowsStillSpinner => ShowsStill && StreamFailure == null;
    private CancellationTokenSource? _placeholderCts;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridPipVisible))]
    private bool _isPlaying;
    [ObservableProperty] private bool _isFocused;
    [ObservableProperty] private bool _isMuted;
    /// <summary>True when the stream carries an audio track (shows the mute UI).</summary>
    [ObservableProperty] private bool _hasAudio;
    [ObservableProperty] private bool _fillMode;
    // Where the grid layout puts the tile, in the scrolled content (see Place).
    [ObservableProperty] private double _tileX;
    [ObservableProperty] private double _tileY;
    [ObservableProperty] private double _tileWidth;
    [ObservableProperty] private double _tileHeight;
    /// <summary>A tile where the badges at their normal size would cover the picture.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameFontSize))]
    private bool _isTiny;
    /// <summary>The tile is large enough for a slightly larger name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameFontSize))]
    private bool _isProminent;
    public double NameFontSize => IsProminent ? 12 : IsTiny ? 9 : 11;

    /// <summary>Why the camera is highlighted right now, if it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActivity))]
    [NotifyPropertyChangedFor(nameof(IsRinging))]
    [NotifyPropertyChangedFor(nameof(IsMotionOnly))]
    [NotifyPropertyChangedFor(nameof(ActivityLabel))]
    [NotifyPropertyChangedFor(nameof(ActivityIcon))]
    private ActivityKind? _activity;
    public bool HasActivity => Activity != null;
    public bool IsRinging => Activity == ActivityKind.Ring;
    public bool IsMotionOnly => Activity == ActivityKind.Motion;

    public string? ActivityLabel => Activity is { } kind ? LabelFor(kind) : null;

    /// <summary>What a camera reports, as alerts say it too.</summary>
    public static string LabelFor(ActivityKind kind) => kind switch
    {
        ActivityKind.Ring => Localization.Loc.Get("Doorbell ring"),
        ActivityKind.Person => Localization.Loc.Get("Person detected"),
        ActivityKind.Vehicle => Localization.Loc.Get("Vehicle detected"),
        ActivityKind.Animal => Localization.Loc.Get("Animal detected"),
        ActivityKind.Package => Localization.Loc.Get("Package detected"),
        ActivityKind.Sound => Localization.Loc.Get("Sound detected"),
        _ => Localization.Loc.Get("Motion detected")
    };

    public Avalonia.Media.Geometry? ActivityIcon => Activity is { } kind ? IconFor(kind) : null;

    public static Avalonia.Media.Geometry? IconFor(ActivityKind kind) => Views.Icons.Find(kind switch
    {
        ActivityKind.Ring => "Icon.Bell",
        ActivityKind.Person => "Icon.Person",
        ActivityKind.Vehicle => "Icon.Vehicle",
        ActivityKind.Animal => "Icon.Animal",
        ActivityKind.Package => "Icon.Package",
        ActivityKind.Sound => "Icon.Sound",
        _ => "Icon.Motion"
    });
    /// <summary>True when the video engine couldn't initialize (tile shows a notice).</summary>
    [ObservableProperty] private bool _videoUnavailable;
    /// <summary>Localized reason the stream is not playing (from the engine), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStillSpinner))]
    private string? _streamFailure;
    /// <summary>False when filtered out by the header search box.</summary>
    [ObservableProperty] private bool _matchesSearch = true;

    // MARK: - Grid-tile secondary-lens PiP (macOS showsGridPip; per-camera opt-in)

    /// <summary>
    /// Child tile streaming the secondary lens (e.g. doorbell package camera) as
    /// a small overlay on this grid tile. Null unless the camera has a second
    /// lens and the per-camera grid-PiP setting is on. Display-only — swapping
    /// lenses lives in the focus view.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridPipVisible))]
    private CameraTileViewModel? _gridPip;

    /// <summary>Shown once the main tile is live, so the PiP never floats over a
    /// spinner or an offline notice (macOS gates on appearsLive the same way).</summary>
    public bool GridPipVisible => GridPip != null && IsPlaying;

    // Compact PiP sizing: ~30% of the tile width, 4:3 (the package lens is
    // 1600×1200) — the macOS grid-PiP math.
    [ObservableProperty] private double _gridPipWidth = 56;
    [ObservableProperty] private double _gridPipHeight = 42;

    /// <summary>
    /// Start or stop the grid PiP to match the camera and the per-camera setting.
    /// Called on stream start, on camera refresh, and when the setting changes.
    /// Only real grid tiles get one — never the focus/pinned/PiP tiles themselves.
    /// </summary>
    public void RefreshGridPip()
    {
        var lens = Camera.Secondary;
        var wants = lens != null && !_pinned && _fixedQuality == null && !IsFocused
            && Camera.IsOnline && FfmpegEngine.IsAvailable
            && _settings.ShowsSecondaryLensPipInGrid(Camera.Id);
        if (wants)
        {
            if (GridPip != null) return;
            var pip = new CameraTileViewModel(Camera, _service, _settings, fixedQuality: lens!.Quality);
            GridPip = pip;
            _ = pip.StartAsync();
        }
        else if (GridPip is { } pip)
        {
            // Unbind before disposing so the VideoSurface detaches first.
            GridPip = null;
            pip.Dispose();
        }
    }

    // Digital zoom viewport (bound by VideoSurface; Core math in DigitalZoom).
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private double _zoomCenterX = 0.5;
    [ObservableProperty] private double _zoomCenterY = 0.5;
    [ObservableProperty] private string? _digitalZoomLabel;

    private readonly DigitalZoom _digitalZoom = new();
    private readonly bool _pinned;
    private readonly bool _alert;
    private string? _fixedQuality;

    /// <param name="pinned">
    /// When true the tile drives a pinned floating window: it uses the pinned
    /// server-side allocation lifecycle and always streams at high quality.
    /// </param>
    /// <param name="fixedQuality">
    /// When set (e.g. "package"), the tile streams exactly this quality instead of
    /// resolving from settings — used for the secondary-lens picture-in-picture.
    /// </param>
    /// <param name="alert">
    /// A pinned tile in an alert's live window: small, and wanted quickly.
    /// </param>
    public CameraTileViewModel(Camera camera, ProtectHub service, AppSettings settings,
                               bool pinned = false, string? fixedQuality = null, bool alert = false)
    {
        _service = service;
        _settings = settings;
        _pinned = pinned;
        _alert = alert;
        _fixedQuality = fixedQuality;
        Camera = camera;
        _name = camera.Name;
        _isOnline = camera.IsOnline;
        // Pinned windows always start muted with a window-local toggle (macOS
        // behavior); everywhere else mute mirrors the global speaker preference.
        _isMuted = pinned || !settings.SpeakerEnabled;
        _fillMode = settings.CameraFillMode(camera.Id) ?? false;

        _videoUnavailable = !FfmpegEngine.IsAvailable;
    }

    // MARK: - Place in the grid (MainViewModel lays the tiles out)

    /// <summary>Puts the tile where the layout wants it.</summary>
    public void Place(GridRect frame)
    {
        TileX = frame.X;
        TileY = frame.Y;
        TileWidth = frame.Width;
        TileHeight = frame.Height;
        IsTiny = frame.Height is > 0 and < 110;
        IsProminent = frame.Width >= 700;
        GridPipWidth = Math.Max(56, frame.Width * 0.30);
        GridPipHeight = GridPipWidth * 0.75;
    }

    /// <summary>
    /// The grid isn't on screen (a camera is enlarged): a picture shape learned
    /// now must not move the tiles behind it.
    /// </summary>
    public bool GridHidden { get; set; }

    /// <summary>The quality <see cref="StreamQuality.Auto"/> means at the tile's current size.</summary>
    public StreamQuality GridQuality { get; private set; } = StreamQuality.Low;

    // Grid switches wait until the size has settled, and take turns: each one is
    // a session on the console, which limits requests to 10 a second.
    internal static TimeSpan SwitchDelay { get; set; } = TimeSpan.FromMilliseconds(800);
    internal static TimeSpan SwitchInterval { get; set; } = TimeSpan.FromMilliseconds(250);
    private CancellationTokenSource? _switchCts;

    /// <summary>Follows the tile's size to another quality, after the tiles before it had their turn.</summary>
    public void SetGridQuality(StreamQuality quality, int order)
    {
        if (quality == GridQuality) return;
        GridQuality = quality;
        ScheduleQualitySwitch(order);
    }

    /// <summary>
    /// Re-resolves a running stream's quality, <paramref name="order"/> turns
    /// from now. What it switches to is decided then, so a size that changed
    /// back meanwhile costs nothing. A tile that isn't streaming needs no
    /// switch: it starts at the right quality.
    /// </summary>
    public void ScheduleQualitySwitch(int order)
    {
        CancelQualitySwitch();
        if (_handle == null) return;
        var cts = new CancellationTokenSource();
        _switchCts = cts;
        _ = SwitchLaterAsync(SwitchDelay + SwitchInterval * order, cts.Token);
    }

    private async Task SwitchLaterAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // rescheduled or stopped
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!token.IsCancellationRequested && _handle != null) _ = StartAsync();
        });
    }

    private void CancelQualitySwitch()
    {
        _switchCts?.Cancel();
        _switchCts = null;
    }

    private void SubscribeClient(VideoStreamClient client)
    {
        _stateHandler = state => Dispatcher.UIThread.Post(() =>
        {
            // Queued before Stop() or a swap: the tile shows another client now.
            if (ReferenceEquals(Client, client)) ShowState(client, state);
        });
        // Learn the real frame size for aspect-dependent UI (pinned windows,
        // grid tile aspect) — macOS caches decoder dimensions the same way.
        _sizeHandler = (w, h) => Dispatcher.UIThread.Post(() =>
        {
            // The secondary lens has a shape of its own.
            if (_fixedQuality != null) return;
            if ((IsFocused || GridHidden) && _settings.CachedAspectRatio(Camera.Id) != null) return;
            _settings.CacheVideoDimensions((uint)w, (uint)h, Camera.Id);
        });
        _audioHandler = has => Dispatcher.UIThread.Post(() => HasAudio = has);
        client.StateChanged += _stateHandler;
        client.VideoSizeKnown += _sizeHandler;
        client.HasAudioChanged += _audioHandler;
        HasAudio = client.HasAudio;
    }

    private void ShowState(VideoStreamClient client, VideoState state)
    {
        // A stream that only begins says nothing yet about the picture from
        // last time (see WatchStartAsync).
        IsStale = client.HasFrame && (state == VideoState.Failed
            || (state == VideoState.Connecting && (IsPlaying || IsStale)));
        IsStreamLost = state == VideoState.Failed || (state == VideoState.Connecting
            && (IsPlaying || IsStreamLost || client.IsRetrying));
        IsPlaying = state == VideoState.Playing;
        if (state is VideoState.Playing or VideoState.Failed) IsLoading = false;
        if (state == VideoState.Playing) ShowsPlaceholder = false;
        StreamFailure = state == VideoState.Failed && client.LastError is { } reason
            ? Localization.Loc.Get(reason) : null;
    }

    private void UnsubscribeClient(VideoStreamClient client)
    {
        if (_stateHandler != null) client.StateChanged -= _stateHandler;
        if (_sizeHandler != null) client.VideoSizeKnown -= _sizeHandler;
        if (_audioHandler != null) client.HasAudioChanged -= _audioHandler;
        _stateHandler = null;
        _sizeHandler = null;
        _audioHandler = null;
    }

    // MARK: - Audio (rendered by the engine's platform sink; macOS parity:
    // only the focused stream and pinned windows are audio-active).

    public void ToggleMute()
    {
        IsMuted = !IsMuted;
        // A pinned window's mute is window-local; focus mute is the global
        // speaker preference (macOS toggleMute vs. PinnedCameraWindow).
        if (!_pinned) _settings.SpeakerEnabled = !IsMuted;
        Client?.SetMuted(IsMuted);
    }

    /// <summary>Route audio to this tile's client iff it is the focused or pinned view.</summary>
    private void ApplyAudioRouting()
    {
        if (Client is not { } client) return;
        client.SetMuted(IsMuted);
        client.SetAudioActive(IsFocused || _pinned);
    }

    /// <summary>Toggle fit (letterbox) vs. fill (crop); rendered by VideoSurface.</summary>
    public void ToggleFill()
    {
        FillMode = !FillMode;
        _settings.SetCameraFillMode(FillMode, Camera.Id);
    }

    public void UpdateFrom(Camera camera)
    {
        Camera = camera;
        Name = camera.Name;
        IsOnline = camera.IsOnline;
        // Capability flags: PTZ enrichment lands after the initial fetch.
        OnPropertyChanged(nameof(IsPtz));
        OnPropertyChanged(nameof(CanZoom));
        OnPropertyChanged(nameof(SiteBadge));
        OnPropertyChanged(nameof(HasSiteBadge));
        OnPropertyChanged(nameof(DisplayTitle));
        RefreshGridPip(); // secondary lens or online state may have changed
    }

    public bool IsPtz => Camera.IsPtz;
    public bool CanZoom => Camera.CanZoom;

    /// <summary>The camera's site label on its tile; null while only one site exists.</summary>
    public string? SiteBadge => _service.SiteBadge(Camera) is { } badge
        ? (badge.Length > 0 ? badge : Localization.Loc.Get("New Site"))
        : null;

    public bool HasSiteBadge => SiteBadge != null;

    /// <summary>"Front Door · Cabin" in the focus header and pinned windows while several sites exist.</summary>
    public string DisplayTitle => SiteBadge is { } site ? $"{Name} · {site}" : Name;

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DisplayTitle));

    public void SetFocused(bool focused) => IsFocused = focused;

    // MARK: - PTZ (direction → axis mapping lives in Core's PtzMapping)

    // Directions currently driven (keyboard or pointer), so the on-screen d-pad
    // and zoom pill light the matching button — macOS DpadButton's lit state.
    private readonly HashSet<PtzDirection> _ptzActive = new();
    public bool PtzUpActive => _ptzActive.Contains(PtzDirection.Up);
    public bool PtzDownActive => _ptzActive.Contains(PtzDirection.Down);
    public bool PtzLeftActive => _ptzActive.Contains(PtzDirection.Left);
    public bool PtzRightActive => _ptzActive.Contains(PtzDirection.Right);
    public bool PtzZoomInActive => _ptzActive.Contains(PtzDirection.ZoomIn);
    public bool PtzZoomOutActive => _ptzActive.Contains(PtzDirection.ZoomOut);

    private void RaisePtzActive()
    {
        OnPropertyChanged(nameof(PtzUpActive));
        OnPropertyChanged(nameof(PtzDownActive));
        OnPropertyChanged(nameof(PtzLeftActive));
        OnPropertyChanged(nameof(PtzRightActive));
        OnPropertyChanged(nameof(PtzZoomInActive));
        OnPropertyChanged(nameof(PtzZoomOutActive));
    }

    public void PtzPress(PtzDirection d)
    {
        if (_ptzActive.Add(d)) RaisePtzActive();
        Send(PtzMapping.Press(d));
    }

    public void PtzRelease(PtzDirection d)
    {
        if (_ptzActive.Remove(d)) RaisePtzActive();
        Send(PtzMapping.Release(d));
    }

    private void Send(PtzMapping.Axes a)
    {
        if (IsPtz || CanZoom) _service.PtzSetAxes(Camera.Id, a.Pan, a.Tilt, a.Zoom);
    }

    /// <summary>Stop motion on focus exit — only for cameras that can move at all
    /// (a stop for a fixed camera would just trigger a pointless classic login).</summary>
    public void PtzStopAll()
    {
        if (_ptzActive.Count > 0) { _ptzActive.Clear(); RaisePtzActive(); }
        if (IsPtz || CanZoom) _service.PtzStopAll(Camera.Id);
    }

    // MARK: - Digital zoom (crop-window math in Core's DigitalZoom)

    public bool IsDigitallyZoomed => _digitalZoom.IsZoomed;

    public void DigitalZoomIn() { _digitalZoom.ZoomIn(); ApplyDigitalZoom(); }
    public void DigitalZoomOut() { _digitalZoom.ZoomOut(); ApplyDigitalZoom(); }
    public void DigitalZoomReset() { _digitalZoom.Reset(); ApplyDigitalZoom(); }
    public void DigitalZoomBy(double factor) { _digitalZoom.SetZoom(_digitalZoom.Zoom * factor); ApplyDigitalZoom(); }

    /// <summary>Pan the zoomed view by a fraction of the visible window.</summary>
    public void DigitalPan(double dx, double dy) { _digitalZoom.Pan(dx, dy); ApplyDigitalZoom(); }

    private void ApplyDigitalZoom()
    {
        Zoom = _digitalZoom.Zoom;
        ZoomCenterX = _digitalZoom.CenterX;
        ZoomCenterY = _digitalZoom.CenterY;
        DigitalZoomLabel = _digitalZoom.IsZoomed ? $"{_digitalZoom.Zoom:0.#}×" : null;
    }

    // MARK: - Stream lifecycle (shared clients via the coordinator)

    /// <summary>
    /// The coordinator tiles acquire their shared clients from: the app's.
    /// Tests without a running <see cref="App"/> substitute one whose clients
    /// never reach FFmpeg.
    /// </summary>
    internal static Func<VideoStreamCoordinator> Streams { get; set; } = static () => App.Instance.Streams;

    /// <summary>The tile holds a stream, playing or not.</summary>
    public bool IsStarted => _handle != null;

    /// <summary>Resolve the effective quality for the current view state and start playback.</summary>
    public Task StartAsync()
    {
        // A camera that has just detected something is online, whatever the last list said.
        if (!FfmpegEngine.IsAvailable || !(Camera.IsOnline || _alert)) return Task.CompletedTask;

        var quality = _fixedQuality
            ?? _settings.EffectiveStreamQuality(Camera.Id)
                .Resolve(focused: IsFocused || (_pinned && !_alert), grid: _alert ? StreamQuality.Medium : GridQuality)
                .ApiValue();

        RefreshGridPip();
        CancelQualitySwitch(); // this start already asks for the current one

        if (_handle is { } existing)
        {
            existing.SetDesiredQuality(quality);
            ApplyAudioRouting();
            return Task.CompletedTask;
        }

        var handle = Streams().Acquire(Camera, quality, lens: _fixedQuality, pinned: _pinned);
        _handle = handle;
        SubscribeClient(handle.Client);
        Client = handle.Client;
        ApplyAudioRouting();
        if (!handle.Client.HasFrame) IsLoading = true;
        ShowState(handle.Client, handle.Client.State); // another view may be showing it already
        if (_alert)
        {
            // The last picture of an earlier alert must not pass for this one.
            IsStale = handle.Client.HasFrame && handle.Client.State != VideoState.Playing;
            ApplyStill();
        }
        // Package lens: bridge the stream's keyframe wait (2 fps → the first
        // IDR can be many seconds out) with a controller snapshot, drawn by
        // VideoSurface until the first decoded frame replaces it.
        if (_fixedQuality != null && !handle.Client.HasFrame)
            _ = FetchPlaceholderAsync(handle.Client);
        if (handle.Client.State != VideoState.Playing) WatchStart(handle.Client);
        return Task.CompletedTask;
    }

    /// <summary>One-shot snapshot fetch for the secondary-lens PiP. Re-fetched on
    /// each focus open so a reopened PiP doesn't briefly show a stale scene.</summary>
    private async Task FetchPlaceholderAsync(VideoStreamClient client)
    {
        var jpeg = await _service.FetchPackageSnapshotAsync(Camera).ConfigureAwait(false);
        if (jpeg != null && !client.HasFrame) client.SetPlaceholder(jpeg);
    }

    private byte[]? _still;

    /// <summary>An alert's picture, to look at until the video starts.</summary>
    public void ShowStill(byte[] jpeg)
    {
        _still = jpeg;
        ApplyStill();
    }

    private void ApplyStill()
    {
        if (_still is { } still && Client is { } client && client.SetPlaceholder(still))
            ShowsPlaceholder = client.State != VideoState.Playing;
    }

    /// <summary>
    /// How long a starting tile may stay without live video before it asks the
    /// controller for a snapshot. Streams that start at a keyframe paint within
    /// ~250 ms and never ask; those that joined just past one (a whole GOP to
    /// wait) do — keeping the extra requests out of the panel-open burst the
    /// controller's 10 req/s limiter already sees. Same value as macOS.
    /// </summary>
    internal static readonly TimeSpan PlaceholderDelay = TimeSpan.FromMilliseconds(400);

    private void WatchStart(VideoStreamClient client)
    {
        _placeholderCts?.Cancel();
        var cts = new CancellationTokenSource();
        _placeholderCts = cts;
        _ = WatchStartAsync(client, cts.Token);
    }

    /// <summary>
    /// A stream still dark shortly after starting: an earlier session's last
    /// frame, possibly hours old, is marked as such. The main lens is probably
    /// waiting on a keyframe the controller won't send for up to a GOP, so it
    /// shows a fresh snapshot meanwhile.
    /// </summary>
    private async Task WatchStartAsync(VideoStreamClient client, CancellationToken token)
    {
        try
        {
            await Task.Delay(PlaceholderDelay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // tile stopped or restarted meanwhile
        }
        if (client.State == VideoState.Playing) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(Client, client)) return;
            IsStale = client.HasFrame && client.State != VideoState.Playing;
        });
        if (_fixedQuality != null || _pinned) return;
        if (_service.IsHeld(Camera)) return; // its console isn't there yet
        var jpeg = await _service.FetchCameraSnapshotAsync(Camera).ConfigureAwait(false);
        if (jpeg == null || token.IsCancellationRequested) return;
        if (!client.SetPlaceholder(jpeg)) return; // live video arrived first
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(Client, client)) return;
            ShowsPlaceholder = client.State != VideoState.Playing;
        });
    }

    /// <summary>
    /// PiP swap: the two tiles trade stream handles and clients (both streams
    /// keep running, so the swap is instant with no reconnect) — like tapping
    /// the PiP on macOS.
    /// </summary>
    public void SwapPlaybackWith(CameraTileViewModel other)
    {
        if (Client is not { } mine || other.Client is not { } theirs) return;
        UnsubscribeClient(mine);
        other.UnsubscribeClient(theirs);
        (_handle, other._handle) = (other._handle, _handle);
        (_fixedQuality, other._fixedQuality) = (other._fixedQuality, _fixedQuality);
        (Client, other.Client) = (theirs, mine);
        SubscribeClient(theirs);
        other.SubscribeClient(mine);
        // Audio follows the focused tile onto its new client.
        ApplyAudioRouting();
        other.ApplyAudioRouting();
    }

    /// <summary>Release this tile's claim on the stream (the shared client stops
    /// and frees its allocation only when no other view is using it).</summary>
    public void Stop()
    {
        CancelQualitySwitch();
        if (GridPip is { } pip)
        {
            // Drop the PiP's claim too; StartAsync recreates it on reopen.
            GridPip = null;
            pip.Dispose();
        }
        if (Client is { } c)
        {
            // Release audio, but only if this tile routed it: the shared client
            // may keep running for other views (e.g. the grid tile after focus
            // exits), and a stopping grid tile must not silence a focused one.
            if (IsFocused || _pinned) c.SetAudioActive(false);
            UnsubscribeClient(c);
            // Unbind the surface too: the shared client may be stopped (or keep
            // running for another view), and either way its last frame is not
            // this tile's picture any more. StartAsync binds the live client again.
            Client = null;
        }
        _handle?.Dispose();
        _handle = null;
        _placeholderCts?.Cancel();
        _placeholderCts = null;
        IsPlaying = false;
        IsLoading = false;
        ShowsPlaceholder = false;
        IsStale = false;
        IsStreamLost = false;
        StreamFailure = null;
    }

    public void Dispose() => Stop();
}
