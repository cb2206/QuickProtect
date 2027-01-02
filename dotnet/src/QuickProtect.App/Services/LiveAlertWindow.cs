using Avalonia;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.App.ViewModels;
using QuickProtect.App.Views;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Services;

/// <summary>
/// An alert's floating window on screen: a <see cref="PinnedCameraWindow"/> that
/// opens without taking the keyboard focus, with a stream of its own.
/// </summary>
internal sealed class LiveAlertWindow : ILiveAlertWindow
{
    private readonly PinnedCameraWindow _window;
    private readonly CameraTileViewModel _tile;
    private bool _closed;
    /// <summary>Where the app put it last.</summary>
    private PixelPoint _placed;

    public LiveAlertWindow(Camera camera, ProtectHub hub, AppSettings settings)
    {
        _tile = new CameraTileViewModel(camera, hub, settings, pinned: true, alert: true);
        _window = new PinnedCameraWindow(camera.Id) { DataContext = _tile, ShowActivated = false };
        _window.FrameChanged += _ => FrameChanged?.Invoke();
        _window.CloseRequested += _ => Closed?.Invoke();
        _window.PanelRequested += () => PanelRequested?.Invoke();
        _window.Closed += (_, _) =>
        {
            if (!_closed) Closed?.Invoke();
        };
        _window.Screens.Changed += OnScreensChanged;
        // Only once its video surface exists, so that hears of the first frame.
        _window.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _ = _tile.StartAsync();
            if (Hyprland.IsRunning) SettleOnHyprland();
        }, DispatcherPriority.Background);
    }

    public event Action? FrameChanged;
    public event Action? ScreensChanged;
    public event Action? Closed;
    public event Action? PanelRequested;

    public PixelPoint Position => _window.Position;
    public PinnedWindowGeometry.Size Size => new(_window.Width, _window.Height);
    public bool IsUnderPointer => _window.IsPointerOver;

    /// <summary>Hyprland's focused display, where it opens new windows; elsewhere the primary one.</summary>
    public FreeArea FindArea()
    {
        var monitor = Hyprland.IsRunning ? Hyprland.FocusedMonitor() : null;
        var screen = _window.Screens.All.FirstOrDefault(s => monitor != null && s.DisplayName == monitor.Name)
                     ?? _window.Screens.Primary ?? _window.Screens.All.FirstOrDefault();
        if (screen == null) return new FreeArea(new PixelRect(0, 0, 1280, 800), 1);
        return new FreeArea(monitor != null ? MainWindow.OverlayArea(screen, monitor) : screen.WorkingArea, screen.Scaling);
    }

    public void SetCaption(string caption) => _window.ShowAsAlert(caption);

    public void SetStill(byte[] jpeg) => _tile.ShowStill(jpeg);

    public void Show(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio)
    {
        Place(position, size, aspectRatio);
        // Window managers leave the focus alone for it, and a tiling one floats it.
        if (OperatingSystem.IsLinux()) Hyprland.FloatWindow(_window);
        _window.Show();
    }

    public void Place(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio)
    {
        _window.AspectRatio = aspectRatio;
        _window.Width = size.Width;
        _window.Height = size.Height;
        _window.Position = _placed = position;
    }

    /// <summary>
    /// Hyprland opens it on the focused display, which can be another one by now,
    /// and only takes a position for the display a window is on. Then it is
    /// pinned, to be there on every workspace.
    /// </summary>
    private void SettleOnHyprland()
    {
        var title = _window.Title ?? "";
        var position = _placed;
        var display = _window.Screens.All.FirstOrDefault(s => MainWindow.IsPlacedOn(s.Bounds, position))?.DisplayName;
        if (display != null && !Hyprland.IsOnMonitor(title, display) && Hyprland.MoveToMonitor(title, display))
        {
            _window.Position = new PixelPoint(position.X, position.Y + 1); // the same one again wouldn't be sent
            _window.Position = position;
        }
        Hyprland.PinWindow(title);
    }

    private void OnScreensChanged(object? sender, EventArgs e) => ScreensChanged?.Invoke();

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _window.Screens.Changed -= OnScreensChanged;
        _tile.Stop(); // gives the console's stream back
        _window.Close();
        _tile.Dispose();
    }
}
