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
    private PinnedWindowGeometry.Size _sized;
    /// <summary>The last drag was one of its edges.</summary>
    private bool _resizedByHand;

    public LiveAlertWindow(Camera camera, ProtectHub hub, AppSettings settings)
    {
        _tile = new CameraTileViewModel(camera, hub, settings, pinned: true, alert: true);
        _window = new PinnedCameraWindow(camera.Id) { DataContext = _tile, ShowActivated = false };
        _window.FrameChanged += _ => FrameChanged?.Invoke();
        _window.DragBegun += isResize =>
        {
            _resizedByHand = isResize;
            DragBegun?.Invoke();
        };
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
            Settles?.Invoke();
            _ = _tile.StartAsync();
            if (Hyprland.IsRunning) _ = SettleOnHyprlandAsync();
        }, DispatcherPriority.Background);
    }

    public event Action? FrameChanged;
    public event Action? Settles;
    public event Action? DragBegun;
    public event Action? ScreensChanged;
    public event Action? Closed;
    public event Action? PanelRequested;

    public PixelPoint Position => _window.Position;
    public PinnedWindowGeometry.Size Size => new(_window.Width, _window.Height);
    public bool IsUnderPointer => _window.IsPointerOver;
    public bool IsSizeChosen => _resizedByHand || _window.Screens.All.Select(s => s.Scaling).Distinct().Count() <= 1;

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
        // Window managers leave the focus alone for it, and a tiling one floats
        // it. Not on KDE, which floats it anyway: it hides such windows while
        // another app has the focus.
        if (OperatingSystem.IsLinux() && !IsKde) Hyprland.FloatWindow(_window);
        _window.Show();
    }

    private static bool IsKde => (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
        .Split(':').Contains("KDE", StringComparer.OrdinalIgnoreCase);

    public void Place(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio)
    {
        _window.AspectRatio = aspectRatio;
        _sized = size;
        _window.Width = size.Width;
        _window.Height = size.Height;
        _window.Position = _placed = position;
    }

    /// <summary>
    /// Hyprland opens it on the focused display, which can be another one by now,
    /// and only takes a position for the display a window is on. Then it is
    /// pinned, to be there on every workspace.
    /// </summary>
    private async Task SettleOnHyprlandAsync()
    {
        var title = _window.Title ?? "";
        // Hyprland only lists the window once it is mapped, a moment after it
        // opened. It is asked in the background: each question can take a while.
        for (var attempt = 0; attempt < 40 && !_closed; attempt++)
        {
            // The right edge of a display is where the next one begins.
            var display = _window.Screens.All.FirstOrDefault(s => s.Bounds.ContainsExclusive(_placed))?.DisplayName;
            var (isMapped, isMoved) = await Task.Run(() => Hyprland.OwnWindow(title) == null
                ? (false, false)
                : (true, display != null && !Hyprland.IsOnMonitor(title, display) && Hyprland.MoveToMonitor(title, display)));
            if (_closed) return;
            if (!isMapped)
            {
                await Task.Delay(50);
                continue;
            }
            if (isMoved)
            {
                Settles?.Invoke();
                SendPosition();
            }
            await Task.Run(() => Hyprland.PinWindow(title));
            if (isMoved) await KeepSizeAsync();
            return;
        }
    }

    /// <summary>
    /// Moved to a display at another scaling, the window gets another size, a
    /// little later. That is nobody's choice, unless it is being dragged by now.
    /// </summary>
    private async Task KeepSizeAsync()
    {
        var isDragged = false;
        void OnDrag(bool isResize) => isDragged = true;
        _window.DragBegun += OnDrag;
        for (var look = 0; look < 20 && !_closed && !isDragged; look++)
        {
            if (Math.Abs(_window.Width - _sized.Width) > 1 || Math.Abs(_window.Height - _sized.Height) > 1)
            {
                (_window.Width, _window.Height) = (_sized.Width, _sized.Height);
                SendPosition();
            }
            await Task.Delay(25);
        }
        _window.DragBegun -= OnDrag;
    }

    private void SendPosition()
    {
        var position = _placed;
        _window.Position = new PixelPoint(position.X, position.Y + 1); // the same one again wouldn't be sent
        _window.Position = position;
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
