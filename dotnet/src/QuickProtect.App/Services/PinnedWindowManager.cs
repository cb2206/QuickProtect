using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using QuickProtect.App.ViewModels;
using QuickProtect.App.Views;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Services;

/// <summary>
/// Owns the always-on-top pinned camera windows. Each pinned window streams
/// independently of the popover (its own player + pinned server allocation), so
/// it keeps running while the panel is closed. Persisted pins are restored when
/// the camera list loads. Port of the macOS <c>PinnedWindowManager</c>.
/// </summary>
public sealed class PinnedWindowManager
{
    private readonly ProtectHub _service;
    private readonly AppSettings _settings;
    private readonly Dictionary<string, (PinnedCameraWindow window, CameraTileViewModel tile)> _open = new();

    // Frame persistence is debounced: a drag fires PositionChanged per pixel,
    // and each write rewrites the whole preferences file on the UI thread.
    private readonly HashSet<PinnedCameraWindow> _dirtyFrames = new();
    private readonly DispatcherTimer _persistTimer;

    public PinnedWindowManager(ProtectHub service, AppSettings settings)
    {
        _service = service;
        _settings = settings;
        _persistTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _persistTimer.Tick += (_, _) =>
        {
            _persistTimer.Stop();
            foreach (var window in _dirtyFrames) PersistFrameNow(window);
            _dirtyFrames.Clear();
        };
        // Restore persisted pins once the camera list is available.
        _service.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProtectHub.Cameras))
                Dispatcher.UIThread.Post(RestoreFromSettings);
        };
        // A removed site's windows have no console left to stream from.
        _service.SiteRemoved += (_, siteId) => Dispatcher.UIThread.Post(() => UnpinAll(siteId));
    }

    /// <summary>A camera's window is about to open; an alert's window for it makes way.</summary>
    public event Action<string>? Opening;

    /// <summary>The camera is on screen in a window of its own.</summary>
    public bool HasWindow(string cameraId) => _open.ContainsKey(cameraId);

    public bool IsPinned(string cameraId) => _open.ContainsKey(cameraId) || _settings.IsPinned(cameraId);

    /// <summary>Pin a camera: persist it and open its floating window if not already open.</summary>
    public void Pin(Camera camera)
    {
        if (_open.ContainsKey(camera.Id)) return;
        // Brings back the frame the window had when the camera was last unpinned.
        if (!_settings.IsPinned(camera.Id)) _settings.SetPinned(camera.Id);
        if (_settings.PinnedCameras().FirstOrDefault(p => p.CameraId == camera.Id) is { } state)
            OpenWindow(camera, state);
    }

    public void Unpin(string cameraId)
    {
        // A move still waiting to be saved is part of the frame to come back to.
        if (_open.TryGetValue(cameraId, out var entry) && _dirtyFrames.Remove(entry.window)) PersistFrameNow(entry.window);
        _settings.RemovePinned(cameraId);
        CloseWindow(cameraId);
    }

    /// <summary>Reconcile open windows against persisted pins and the live camera list.</summary>
    public void RestoreFromSettings()
    {
        foreach (var state in _settings.PinnedCameras())
        {
            if (_open.ContainsKey(state.CameraId)) continue;
            var camera = _service.Cameras.FirstOrDefault(c => c.Id == state.CameraId);
            if (camera == null) continue;
            OpenWindow(camera, state);
        }
    }

    private void OpenWindow(Camera camera, AppSettings.PinnedCameraState state)
    {
        Opening?.Invoke(camera.Id);
        var tile = new CameraTileViewModel(camera, _service, _settings, pinned: true);

        // Size from the saved frame, else default to the cached aspect ratio.
        var ar = _settings.CachedAspectRatio(camera.Id) ?? PinnedWindowGeometry.FallbackAspect;
        var size = state is { W: { } w, H: { } h }
            ? new PinnedWindowGeometry.Size(w, h)
            : PinnedWindowGeometry.DefaultSize(ar);

        var window = new PinnedCameraWindow(camera.Id)
        {
            // The camera's name, not "QuickProtect": tiling WMs match window
            // rules on title, and pins must not get the panel's centering rule.
            Title = camera.Name,
            DataContext = tile,
            Width = size.Width,
            Height = size.Height,
            AspectRatio = ar
        };
        if (state is { X: { } x, Y: { } y })
            window.Position = OnScreen(new PixelPoint((int)x, (int)y), size, WorkAreas(window));
        // Hyprland: float instead of tile, and follow the user across
        // workspaces like the macOS pins do across Spaces.
        if (Platform.Hyprland.IsRunning)
        {
            Platform.Hyprland.FloatWindow(window);
            var (place, restores) = (window.Position, state is { X: not null, Y: not null });
            window.Opened += (_, _) => SettleOnHyprland(window, camera.Name, restores ? place : null);
        }

        window.CloseRequested += Unpin;
        window.FrameChanged += PersistFrame;
        window.Closed += (_, _) =>
        {
            if (_open.ContainsKey(camera.Id)) CloseWindow(camera.Id);
        };

        _open[camera.Id] = (window, tile);
        // Start streaming only after the window (and its video surface) exists,
        // so the surface is subscribed before the first frame lands.
        window.Opened += (_, _) => Dispatcher.UIThread.Post(() => _ = tile.StartAsync(),
            DispatcherPriority.Background);
        window.Show();
    }

    /// <summary>
    /// Hyprland maps a new window on the display that has the focus, whatever
    /// position it asks for. So once it is mapped, which takes a moment: to its own
    /// display and place, and only then on every workspace. On a display at another
    /// scaling the move changes its size, a little later, so that is set again too.
    /// Hyprland tells our windows apart by title only: one that shares its camera's
    /// name with another stays where it was opened, rather than moving that one.
    /// </summary>
    private void SettleOnHyprland(Window window, string title, PixelPoint? place)
    {
        var (width, height) = (window.Width, window.Height);
        var (attempts, looks) = (0, 0);
        DispatcherTimer.Run(() =>
        {
            if (!window.IsVisible) return false;
            if (looks == 0)
            {
                if (Platform.Hyprland.OwnWindow(title) == null) return ++attempts < 40;
                var moves = place is { } p && _open.Values.Count(o => o.window.Title == title) == 1
                            && window.Screens.All.FirstOrDefault(s => s.Bounds.ContainsExclusive(p))?.DisplayName is { } display
                            && !Platform.Hyprland.IsOnMonitor(title, display)
                            && Platform.Hyprland.MoveToMonitor(title, display);
                if (moves) window.Position = place!.Value;
                Platform.Hyprland.PinWindow(title);
                if (!moves) return false;
            }
            else if (Math.Abs(window.Width - width) > 1 || Math.Abs(window.Height - height) > 1)
            {
                (window.Width, window.Height) = (width, height);
                window.Position = place!.Value;
            }
            return ++looks < 20;
        }, TimeSpan.FromMilliseconds(25));
    }

    /// <summary>
    /// The displays' free areas, the primary one first. Works before the window is
    /// shown. On Hyprland without the left edge, where a window would be drawn at
    /// the scale of the display beside it.
    /// </summary>
    private static List<(PixelRect Area, double Scaling)> WorkAreas(Window window)
    {
        var monitors = Platform.Hyprland.IsRunning ? Platform.Hyprland.Monitors() : [];
        return window.Screens.All.OrderByDescending(s => s.IsPrimary).Select(s => (
            monitors.FirstOrDefault(m => m.Name == s.DisplayName) is { } monitor
                ? MainWindow.ClearOfNeighbour(s.WorkingArea, Platform.Hyprland.PixelsPerLogical(s.Bounds, monitor))
                : s.WorkingArea,
            s.Scaling)).ToList();
    }

    /// <summary>
    /// A saved position with the whole window on a display: the one that shows the
    /// largest part of it, or the first (primary) one if its own is gone. A window
    /// larger than the display keeps its top left corner, and with it its header, in
    /// sight. Port of the macOS <c>PinnedCameraController.clamp</c>.
    /// </summary>
    /// <param name="saved">In screen pixels, unlike <paramref name="size"/>, which each
    /// display's scaling turns into pixels.</param>
    internal static PixelPoint OnScreen(PixelPoint saved, PinnedWindowGeometry.Size size,
        IReadOnlyList<(PixelRect Area, double Scaling)> displays)
    {
        if (displays.Count == 0) return saved;
        PixelSize On(double scaling) => new((int)Math.Round(size.Width * scaling), (int)Math.Round(size.Height * scaling));
        // The part, not the pixels: at 200 % the same window has four times as many,
        // and would be drawn to that display from the one it lies on.
        var (area, scaling) = displays.MaxBy(d =>
        {
            var window = On(d.Scaling);
            var shared = d.Area.Intersect(new PixelRect(saved, window));
            return (double)shared.Width * shared.Height / ((double)window.Width * window.Height);
        });
        var pixels = On(scaling);
        return new PixelPoint(
            Math.Clamp(saved.X, area.X, Math.Max(area.X, area.Right - pixels.Width)),
            Math.Clamp(saved.Y, area.Y, Math.Max(area.Y, area.Bottom - pixels.Height)));
    }

    private void PersistFrame(PinnedCameraWindow window)
    {
        _dirtyFrames.Add(window);
        _persistTimer.Stop();
        _persistTimer.Start();
    }

    private void PersistFrameNow(PinnedCameraWindow window)
    {
        if (!_settings.IsPinned(window.CameraId)) return; // don't resurrect an unpinned entry
        _settings.SetPinned(window.CameraId,
            (window.Position.X, window.Position.Y, window.Width, window.Height));
    }

    /// <summary>
    /// Tears the window down. Persistence is untouched here — callers that mean
    /// "unpin" remove the entry themselves; every other close (app exit, the
    /// user closing the window) keeps the pin so it reopens next launch.
    /// </summary>
    private void CloseWindow(string cameraId)
    {
        if (!_open.Remove(cameraId, out var entry)) return;
        entry.tile.Stop();          // releases the pinned server allocation
        entry.window.CloseRequested -= Unpin;
        entry.window.FrameChanged -= PersistFrame;
        // Flush a pending frame write so the last position survives the close.
        if (_dirtyFrames.Remove(entry.window)) PersistFrameNow(entry.window);
        // Close before disposing the tile so the surface unsubscribes from a
        // still-live client.
        entry.window.Close();
        entry.tile.Dispose();
    }

    private IEnumerable<string> OpenFor(string siteId)
        => _open.Where(kv => kv.Value.tile.Camera.SiteId == siteId).Select(kv => kv.Key).ToList();

    private void UnpinAll(string siteId)
    {
        foreach (var id in OpenFor(siteId)) Unpin(id);
    }

    /// <summary>
    /// The site's address or API key is changing: stop its windows' streams so
    /// nothing keeps talking to the old controller.
    /// </summary>
    public void SuspendForConnectionChange(string siteId)
    {
        foreach (var id in OpenFor(siteId)) _open[id].tile.Stop();
    }

    /// <summary>The site's camera list was fetched again: reconnect its windows.</summary>
    public void ResumeAfterConnectionChange(string siteId)
    {
        foreach (var id in OpenFor(siteId)) _ = _open[id].tile.StartAsync();
    }

    /// <summary>Tear down all pinned windows (app exit). Persistence is kept.</summary>
    public void CloseAll()
    {
        foreach (var id in _open.Keys.ToList()) CloseWindow(id);
    }
}
