using Avalonia;
using Avalonia.Threading;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Services;

/// <summary>The part of a display that windows may use, in screen pixels, and its pixels per DIP.</summary>
public readonly record struct FreeArea(PixelRect Bounds, double Scaling);

/// <summary>What the manager needs of an alert's window; tests stand in for it.</summary>
public interface ILiveAlertWindow
{
    PixelPoint Position { get; }
    PinnedWindowGeometry.Size Size { get; }
    bool IsUnderPointer { get; }
    /// <summary>
    /// Whether another size now can be the user's doing. Between displays at
    /// different scalings a window gets one by being moved, so there only
    /// dragging its edges counts.
    /// </summary>
    bool IsSizeChosen { get; }

    /// <summary>Where new windows go. Known before this one is shown.</summary>
    FreeArea FindArea();

    void SetCaption(string caption);
    /// <summary>A picture to look at until the video starts.</summary>
    void SetStill(byte[] jpeg);
    void Show(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio);
    void Place(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio);
    /// <summary>Ends the stream as well. Without <see cref="Closed"/>.</summary>
    void Close();

    /// <summary>It has another place or size now, whoever did that.</summary>
    event Action? FrameChanged;
    /// <summary>It appears just now, or moves itself: changes of the frame aren't the user's for a moment.</summary>
    event Action? Settles;
    /// <summary>The user has begun to drag it or one of its edges.</summary>
    event Action? DragBegun;
    event Action? ScreensChanged;
    /// <summary>Closed by its button or the window manager.</summary>
    event Action? Closed;
    /// <summary>The user wants to see the camera in the panel.</summary>
    event Action? PanelRequested;
}

/// <summary>
/// The live windows of alerts: one per camera, stacked in a screen corner. They
/// close by themselves (<see cref="LiveAlertTiming"/>), later under the pointer.
/// Only their width is remembered: a window the user moves stays there until it
/// closes. Port of the macOS <c>LiveAlertManager</c>. Everything here runs on
/// the UI thread.
/// </summary>
public sealed class LiveAlertManager : IDisposable
{
    /// <summary>More would only cover the screen and load the console.</summary>
    public const int MaximumWindows = 4;

    /// <summary>
    /// A frame change this soon after the app's own is the window manager
    /// carrying it out, in its own time and sometimes in its own way; a later
    /// one is the user's doing. So is every one after the user has begun to drag
    /// the window; but a window manager's own way of moving windows (a key and
    /// the mouse, say) doesn't tell, and there only the time does.
    /// </summary>
    internal static readonly TimeSpan Settling = TimeSpan.FromSeconds(1);

    private sealed class Entry(Camera camera, ILiveAlertWindow window)
    {
        public Camera Camera { get; } = camera;
        public ILiveAlertWindow Window { get; } = window;
        public LiveAlertTiming Timing { get; } = new();
        /// <summary>False once the user has moved or resized the window.</summary>
        public bool IsStacked { get; set; } = true;
        public bool IsShown { get; set; }
        // What the app asked for last.
        public PixelPoint Position { get; set; }
        public PinnedWindowGeometry.Size Size { get; set; }
        public double AspectRatio { get; set; }
        // Where the window manager put it then, which can be somewhere else.
        public PixelPoint SettledPosition { get; set; }
        public double SettledWidth { get; set; }
        public DateTime AskedAt { get; set; }
        public bool IsDragged { get; set; }
        public DateTime BegunAt { get; private set; }

        public void Begin(string eventId, DateTime now, bool isMoment)
        {
            BegunAt = now;
            Timing.Begin(eventId, now, isMoment);
        }
    }

    private readonly AppSettings _settings;
    private readonly Func<Camera, ILiveAlertWindow> _newWindow;
    private readonly Func<DateTime> _now;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>Oldest first: that one sits in the corner.</summary>
    private readonly List<Entry> _entries = new();

    /// <summary>
    /// An alert can come after its detection has ended, when the camera list
    /// was still missing.
    /// </summary>
    private readonly RecentIds _ended = new(64);

    /// <summary>
    /// Stays the same while windows are open: Hyprland's focused display changes
    /// with every move of the pointer to another one, and they must not jump after it.
    /// </summary>
    private FreeArea? _area;

    /// <summary>Not stored at once: a drag reports every pixel, and each write rewrites the settings file.</summary>
    private double? _widthToSave;

    private bool _willRestack;

    /// <summary>The sites with a window; replaced as a whole, as other threads read it.</summary>
    private volatile IReadOnlySet<string> _sites = new HashSet<string>();

    public LiveAlertManager(AppSettings settings, Func<Camera, ILiveAlertWindow> newWindow, Func<DateTime>? now = null)
    {
        _settings = settings;
        _newWindow = newWindow;
        // Only ever compared with itself, and setting the computer's clock must not keep a window open.
        _now = now ?? (static () => DateTime.UnixEpoch + TimeSpan.FromMilliseconds(Environment.TickCount64));
        _clock.Tick += (_, _) => CloseExpired();
    }

    /// <summary>The window's button: show this camera in the panel.</summary>
    public event Action<string>? PanelRequested;

    /// <summary>Whether a camera of that site has a window. Any thread.</summary>
    public bool HasWindowFrom(string siteId) => _sites.Contains(siteId);

    public IReadOnlyList<string> OpenCameras => _entries.Select(e => e.Camera.Id).ToList();

    /// <summary>How long after the latest detection began the camera's window closes, as things stand (tests).</summary>
    internal TimeSpan? StaysFor(string cameraId) => Find(cameraId) is { } entry ? entry.Timing.ClosesAt - entry.BegunAt : null;

    private Entry? Find(string cameraId) => _entries.FirstOrDefault(e => e.Camera.Id == cameraId);

    // MARK: - Opening

    /// <summary>
    /// Opens a window for the alert, or keeps the camera's window open for it.
    /// True when a window opened.
    /// </summary>
    /// <param name="siteName">As in a notification: null with one site.</param>
    public bool Show(CameraAlert alert, string? siteName = null)
    {
        var caption = string.Join(" · ", new[] { CameraTileViewModel.LabelFor(alert.Kind), alert.Camera.Name, siteName }
            .Where(part => !string.IsNullOrEmpty(part)));
        var isMoment = alert.Kind == ActivityKind.Ring || _ended.Contains(alert.EventId);
        if (Find(alert.Camera.Id) is { } open)
        {
            open.Begin(alert.EventId, _now(), isMoment);
            open.Window.SetCaption(caption);
            return false;
        }
        if (_entries.Count >= MaximumWindows)
            Close((_entries.FirstOrDefault(e => !e.Window.IsUnderPointer) ?? _entries[0]).Camera.Id);

        var window = _newWindow(alert.Camera);
        _area ??= window.FindArea();
        var entry = new Entry(alert.Camera, window);
        Fit(entry, _widthToSave ?? _settings.AlertWindowWidth);
        entry.Begin(alert.EventId, _now(), isMoment);
        window.SetCaption(caption);
        window.FrameChanged += () => OnFrameChanged(entry);
        window.Settles += () => entry.AskedAt = _now();
        window.DragBegun += () => entry.IsDragged = true;
        window.ScreensChanged += OnScreensChanged;
        window.Closed += () => Close(entry.Camera.Id);
        window.PanelRequested += () =>
        {
            Close(entry.Camera.Id);
            PanelRequested?.Invoke(entry.Camera.Id);
        };
        _entries.Add(entry);
        NoteSites();
        Arrange();
        _clock.Start();
        return true;
    }

    public void SetStill(string cameraId, byte[] jpeg) => Find(cameraId)?.Window.SetStill(jpeg);

    /// <summary>Every message about a camera event, for how long the window stays.</summary>
    public void Hear(CameraDetection detection)
    {
        if (detection.Phase != DetectionPhase.Ended) return;
        _ended.Add(detection.EventId);
        Find(detection.CameraId)?.Timing.End(detection.EventId, _now());
    }

    // MARK: - Closing

    public void Close(string cameraId)
    {
        if (Find(cameraId) is not { } entry) return;
        _entries.Remove(entry);
        NoteSites();
        SaveWidth();
        entry.Window.Close();
        if (_entries.Count > 0)
        {
            Arrange();
            return;
        }
        _clock.Stop();
        _area = null;
    }

    private void NoteSites() => _sites = _entries.Select(e => e.Camera.SiteId).ToHashSet();

    public void CloseAll() => CloseAll(static _ => true);

    public void CloseSite(string siteId) => CloseAll(camera => camera.SiteId == siteId);

    public void CloseAll(Func<Camera, bool> matches)
    {
        foreach (var camera in _entries.Select(e => e.Camera).Where(matches).ToList()) Close(camera.Id);
    }

    internal void CloseExpired()
    {
        SaveWidth();
        var now = _now();
        foreach (var entry in _entries.ToList())
        {
            var hold = entry.Window.IsUnderPointer ? LiveAlertTiming.PointerHold : TimeSpan.Zero;
            if (entry.Timing.ClosesAt + hold <= now) Close(entry.Camera.Id);
        }
    }

    public void Dispose()
    {
        CloseAll();
        _clock.Stop();
    }

    // MARK: - Placing

    /// <summary>The camera's shape at that width, within the display.</summary>
    private void Fit(Entry entry, double width)
    {
        if (_area is not { } area) return;
        entry.AspectRatio = _settings.CachedAspectRatio(entry.Camera.Id) ?? PinnedWindowGeometry.FallbackAspect;
        entry.Size = PinnedWindowGeometry.AlertSize(entry.AspectRatio, width,
            new PinnedWindowGeometry.Size(area.Bounds.Width / area.Scaling - 2 * AlertCorners.Margin,
                area.Bounds.Height / area.Scaling - 2 * AlertCorners.Margin));
    }

    /// <summary>Puts the windows the user hasn't moved into the corner.</summary>
    public void Arrange()
    {
        if (_area is not { } area) return;
        var stacked = _entries.Where(e => e.IsStacked).ToList();
        // In DIPs from the area's own corner: sizes are in DIPs, places in pixels.
        var frames = _settings.AlertCorner.Frames(stacked.Select(e => e.Size),
            new AlertFrame(0, 0, area.Bounds.Width / area.Scaling, area.Bounds.Height / area.Scaling));
        foreach (var (entry, frame) in stacked.Zip(frames))
        {
            var position = new PixelPoint(area.Bounds.X + (int)Math.Round(frame.X * area.Scaling),
                area.Bounds.Y + (int)Math.Round(frame.Y * area.Scaling));
            Ask(entry, position);
        }
    }

    private void Ask(Entry entry, PixelPoint position, bool evenIfUnchanged = false)
    {
        if (entry.IsShown && !evenIfUnchanged && position == entry.Position) return;
        entry.Position = entry.SettledPosition = position;
        entry.SettledWidth = entry.Size.Width;
        entry.AskedAt = _now();
        entry.IsDragged = false;
        if (entry.IsShown)
        {
            entry.Window.Place(position, entry.Size, entry.AspectRatio);
            return;
        }
        entry.IsShown = true;
        entry.Window.Show(position, entry.Size, entry.AspectRatio);
    }

    private void OnFrameChanged(Entry entry)
    {
        if (!_entries.Contains(entry)) return;
        var (position, size) = (entry.Window.Position, entry.Window.Size);
        if (!entry.IsDragged && _now() - entry.AskedAt < Settling)
        {
            (entry.SettledPosition, entry.SettledWidth) = (position, size.Width);
            return;
        }
        var isResized = entry.Window.IsSizeChosen && Math.Abs(size.Width - entry.SettledWidth) > 1;
        if (!isResized && Math.Abs(position.X - entry.SettledPosition.X) <= 2
            && Math.Abs(position.Y - entry.SettledPosition.Y) <= 2) return;
        entry.Position = entry.SettledPosition = position;
        entry.SettledWidth = size.Width;
        if (isResized)
        {
            entry.Size = size;
            _widthToSave = size.Width;
        }
        if (!entry.IsStacked) return;
        entry.IsStacked = false;
        Arrange();
    }

    /// <summary>The first picture told a camera's real shape.</summary>
    public void FitToVideo()
    {
        foreach (var entry in _entries.ToList())
        {
            var before = entry.Size;
            Fit(entry, before.Width);
            if (entry.Size != before) Ask(entry, entry.Position, evenIfUnchanged: true);
        }
        Arrange();
    }

    /// <summary>A display was added, removed or resized. Every window says so, and once is enough.</summary>
    private void OnScreensChanged()
    {
        if (_willRestack) return;
        _willRestack = true;
        Dispatcher.UIThread.Post(Restack);
    }

    private void Restack()
    {
        _willRestack = false;
        if (_entries.Count == 0) return;
        _area = _entries[0].Window.FindArea();
        // The system has moved windows itself; those the user placed may be gone, too.
        foreach (var open in _entries)
        {
            open.IsStacked = true;
            Fit(open, _widthToSave ?? _settings.AlertWindowWidth);
            Ask(open, open.Position, evenIfUnchanged: true);
        }
        Arrange();
    }

    private void SaveWidth()
    {
        if (_widthToSave is not { } width) return;
        _widthToSave = null;
        _settings.AlertWindowWidth = width;
    }
}
