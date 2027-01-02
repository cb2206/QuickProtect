using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QuickProtect.App.Platform;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;

namespace QuickProtect.App.Views;

public partial class MainWindow : Window
{
    // Keys currently held, so the OS key-repeat doesn't re-fire PtzPress.
    private readonly HashSet<Key> _heldKeys = new();

    public MainWindow()
    {
        InitializeComponent();
        Icon = ApertureIcon.CreateForWindow();
        // Hyprland: a floating overlay instead of a focus-dismissed popover
        // (see Platform/Hyprland.cs for why focus loss can't be trusted there).
        if (IsOverlay) Hyprland.FloatWindow(this);
        // "Keep the panel open": no focus-loss dismissal, on top if wanted, ✕ in
        // the header. Applies at once when the setting changes.
        ApplyKeepOpen();
        WatchFocus();
        InitializeShape();
        PositionChanged += (_, _) =>
        {
            CorrectPosition();
            ShapeOnNewDisplay();
            ScheduleGeometrySave();
        };
        SizeChanged += (_, _) => ScheduleGeometrySave();
        QuickProtect.Core.Services.AppSettings.Shared.PropertyChanged += OnSettingChanged;
        Closed += (_, _) => QuickProtect.Core.Services.AppSettings.Shared.PropertyChanged -= OnSettingChanged;
        // Tile drag-reorder needs tunnel handlers: the footer Button swallows
        // bubbled pointer events before they reach the tile.
        AddHandler(PointerPressedEvent, Tile_DragPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, Tile_DragMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, Tile_DragReleased, RoutingStrategies.Tunnel);
        // After the tile's own: tunnelling, Avalonia calls the last one added first.
        AddHandler(PointerPressedEvent, DropSecondClick, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, DropSecondClick, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, DropSecondClick, RoutingStrategies.Tunnel);
        // Focus-mode hotkeys run in the tunnel phase: a control that kept keyboard
        // focus from grid mode (e.g. the search TextBox, which eats arrow keys for
        // caret movement) must never swallow PTZ/shortcut keys.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (Vm is { IsFocusMode: true }) HandleGlobalKeyDown(e);
            else if (HandleGridKeyDown(e)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => _shortcutKeys.Clear();
        // The search field gives the keyboard back when the cameras are clicked.
        GridScroll.AddHandler(PointerPressedEvent, (_, _) => GridRoot.Focus(), RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (Vm is { IsFocusMode: true }) HandleGlobalKeyUp(e); },
            RoutingStrategies.Tunnel);
        // Entering focus mode pulls keyboard focus onto the focus view, so typed
        // shortcuts don't land in the (hidden) grid-header search box.
        DataContextChanged += (_, _) =>
        {
            if (Vm is not { } vm) return;
            vm.GridShapeChanged += (_, _) => ScheduleShape(ShapeDelay);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsWallMonitor)) ApplyOnTop();
                if (e.PropertyName != nameof(MainViewModel.IsFocusMode)) return;
                AnimateFocus(vm);
                if (vm.IsFocusMode)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => FocusRoot.Focus());
                }
                else
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => GridRoot.Focus());
                    // Focus can also end from the view model (the focused camera
                    // left the list); a camera's own fullscreen ends with it.
                    if (!vm.FullscreenStartedFromGrid && !vm.IsWallMonitor) LeaveFullscreen();
                }
                // Another HUD, or none; it starts out shown.
                ShowHud(stopTimer: WindowState != WindowState.FullScreen);
            };
        };
        // Popover behavior: clicking anywhere else dismisses the panel, like the
        // macOS tray popover. Focus moving to one of our own windows or popups
        // (dropdowns, Settings) doesn't count as "outside". --no-dismiss keeps
        // the panel up for automated UI testing; so does "Keep the panel open",
        // checked per event because it can change while the panel is up.
        if (IsOverlay)
        {
            // Switching workspace leaves the overlay behind, out of sight with
            // its streams still running; treat it as the dismissal a click
            // outside is elsewhere.
            _hyprlandEvents = Hyprland.Subscribe((name, _) =>
            {
                if (name == "workspacev2") Avalonia.Threading.Dispatcher.UIThread.Post(AutoHide);
            });
            Closed += (_, _) => _hyprlandEvents?.Dispose();
        }
        else if (!Program.LaunchArgs.Contains("--no-dismiss"))
        {
            Deactivated += (_, _) =>
            {
                if (!KeepsOpen && !ForegroundBelongsToThisProcess()) AutoHide();
            };
            // Deactivated alone misses every click outside made while the panel
            // isn't the active window: after Settings or a pinned window took
            // focus, or when Windows refused to activate the panel at all. So on
            // Windows, any foreground change to another process dismisses it.
            if (OperatingSystem.IsWindows()) WatchForeground();
        }
    }

    /// <summary>Hyprland overlay mode; fixed for the process's lifetime.</summary>
    private static bool IsOverlay => Hyprland.IsRunning;

    /// <summary>
    /// The panel stays up until closed explicitly: Hyprland's overlay mode, or
    /// the "Keep the panel open" setting (macOS <c>keepPanelOpen</c>).
    /// </summary>
    private static bool KeepsOpen => IsOverlay || QuickProtect.Core.Services.AppSettings.Shared.KeepPanelOpen;

    private void OnSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickProtect.Core.Services.AppSettings.ActiveProfileId))
            Avalonia.Threading.Dispatcher.UIThread.Post(OnProfileSwitched);
        if (e.PropertyName == nameof(QuickProtect.Core.Services.AppSettings.PanelAlwaysOnTop))
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyOnTop);
        if (e.PropertyName != nameof(QuickProtect.Core.Services.AppSettings.KeepPanelOpen)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ApplyKeepOpen();
            // Turned on while open: remember the current spot as the panel's own.
            if (KeepsOpen && IsVisible && WindowState == WindowState.Normal)
                QuickProtect.Core.Services.AppSettings.Shared.SetPanelPosition(Position.X, Position.Y);
        });
    }

    private void ApplyKeepOpen()
    {
        CloseButton.IsVisible = KeepsOpen;
        ApplyOnTop();
    }

    private IDisposable? _hyprlandEvents;

    /// <summary>The next time it shows, the panel leaves the keyboard where it is.</summary>
    public bool OpensQuietly { get; set; }

    private void AutoHide()
    {
        // Fullscreen stays, the wall monitor above all: on Hyprland it keeps its
        // workspace, and is there again when the user comes back to it.
        if (!IsVisible || WindowState == WindowState.FullScreen || Vm is { IsWallMonitor: true }) return;
        LastAutoHide = DateTime.UtcNow;
        Hide();
    }

    // Kept in a field: the native hook calls it for the app's lifetime.
    private WinEventDelegate? _foregroundChanged;

    private void WatchForeground()
    {
        _foregroundChanged = (_, _, hwnd, _, _, _, _) =>
        {
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (!KeepsOpen && pid != Environment.ProcessId) AutoHide();
        };
        // Out-of-context: delivered through this (UI) thread's message loop.
        var hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
            _foregroundChanged, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
        if (hook != IntPtr.Zero) Closed += (_, _) => UnhookWinEvent(hook);
    }

    private const uint EventSystemForeground = 0x0003;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint eventThread, uint eventTime);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
        WinEventDelegate callback, uint processId, uint threadId, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    /// <summary>
    /// When the outside-click that dismissed the panel was the tray icon itself,
    /// the subsequent tray-click toggle must not instantly reopen it. The tray
    /// handler checks this timestamp.
    /// </summary>
    public DateTime LastAutoHide { get; private set; } = DateTime.MinValue;

    private MainViewModel? Vm => DataContext as MainViewModel;

    private long? _openedAt;
    private bool _droppedPress;

    /// <summary>So recently that a click can still be the second one of a double-click on the icon that opened the panel.</summary>
    public bool JustOpened => IsVisible && IsSecondClick(_openedAt, Environment.TickCount64,
        Application.Current?.PlatformSettings?.GetDoubleTapTime(PointerType.Mouse) ?? TimeSpan.FromMilliseconds(500));

    internal static bool IsSecondClick(long? openedAt, long now, TimeSpan doubleClickTime)
        => openedAt is { } opened && now - opened < doubleClickTime.TotalMilliseconds;

    /// <summary>
    /// The second click of a double-click on the icon isn't meant for the panel, where
    /// it would enlarge a camera. Hyprland even moves the pointer into the middle of
    /// a window that gets the focus.
    /// </summary>
    private void DropSecondClick(object? sender, PointerEventArgs e)
    {
        if (e is PointerPressedEventArgs) _droppedPress = JustOpened;
        // Let go where the window didn't hear of it.
        else if (e is not PointerReleasedEventArgs && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) _droppedPress = false;
        if (_droppedPress) e.Handled = true;
        if (e is PointerReleasedEventArgs) _droppedPress = false;
    }

    /// <summary>True when the newly focused window is ours (popup, Settings, …).</summary>
    private static bool ForegroundBelongsToThisProcess()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        _ = GetWindowThreadProcessId(fg, out var pid);
        return pid == Environment.ProcessId;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    /// <summary>Anchor the panel to the tray corner of the primary screen.</summary>
    private void PositionNearTray()
    {
        if (WindowState == WindowState.FullScreen) return;
        if (NearTrayPosition(new GridSize(Width, Height)) is { } position) Position = position;
    }

    private PixelPoint? NearTrayPosition(GridSize size)
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return null;
        var wa = screen.WorkingArea;
        var w = (int)Math.Round(size.Width * screen.Scaling);
        var h = (int)Math.Round(size.Height * screen.Scaling);
        // Bottom-right, above the taskbar (Windows/Linux convention; the working
        // area already excludes the taskbar on whichever edge it docks).
        return new PixelPoint(wa.X + wa.Width - w - 12, wa.Y + wa.Height - h - 12);
    }

    /// <summary>
    /// Puts the overlay on the monitor Hyprland has focused, the one the user is
    /// at: where they left it there, else in the middle. The wall monitor finds
    /// its display by itself.
    /// </summary>
    private void PositionAsOverlay()
    {
        if (WindowState == WindowState.FullScreen) return;
        _place.Forget(); // where it is put now counts
        if (OverlayPosition(new GridSize(Width, Height)) is not { } place) return;
        if (place.Centered) _centeredAt = place.Position;
        _putAt = place.Position;
        Position = place.Position;
        // On a display with another scale that brought back the size from before.
        SetSize(_applied);
        // Not what Position says now: until X11 has answered, that is the old place.
        ExpectPosition(place.Position, place.Display);
    }

    /// <summary>Where the overlay was put, not by the user; null once it was arranged by hand.</summary>
    private PixelPoint? _putAt;

    /// <summary>
    /// The place saved for the focused monitor, or its middle, clear of the bar.
    /// XWayland's screens don't know about the bar's reserved strip, so it comes
    /// from Hyprland (in logical pixels) and is scaled into the screen's own.
    /// </summary>
    private (PixelPoint Position, bool Centered, string? Display)? OverlayPosition(GridSize panel)
    {
        var monitor = Hyprland.FocusedMonitor();
        if (OpeningScreen(monitor) is not { } screen) return null;
        // As long as that spot is still on the screen, which may have another resolution by now.
        var size = new PixelSize((int)Math.Round(panel.Width * screen.Scaling), (int)Math.Round(panel.Height * screen.Scaling));
        var bounds = ClearOfNeighbour(screen.Bounds, monitor != null ? Hyprland.PixelsPerLogical(screen.Bounds, monitor) : 1);
        return SavedPositionOn(screen) is { } saved && RestorablePositionOn(bounds, saved, size) is { } restored
            ? (_place.Put(saved, restored), false, screen.DisplayName)
            : (CenteredOn(screen, panel, monitor), true, screen.DisplayName);
    }

    private static PixelPoint? SavedPositionOn(Avalonia.Platform.Screen screen)
        => screen.DisplayName is { } display
           && QuickProtect.Core.Services.AppSettings.Shared.PanelPositionOn(display, BoundsOf(screen)) is { } saved
            ? new PixelPoint(saved.X, saved.Y) : null;

    private static GridRect BoundsOf(Avalonia.Platform.Screen screen)
        => new(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height);

    /// <summary>
    /// The overlay is open, but on another monitor than the one the user is at,
    /// and that one may not even be in sight (a virtual one for remote access).
    /// Fullscreen and the wall monitor are where the user wanted them.
    /// </summary>
    public bool IsOnAnotherDisplay
        => IsOverlay && IsVisible && WindowState == WindowState.Normal && Vm is not { IsWallMonitor: true }
           && Hyprland.MonitorOf(Title ?? "") is { Focused: false };

    private static PixelPoint CenteredOn(Avalonia.Platform.Screen screen, GridSize panel, Hyprland.Monitor? monitor = null)
    {
        var area = OverlayArea(screen, monitor);
        var w = (int)Math.Round(panel.Width * screen.Scaling);
        var h = (int)Math.Round(panel.Height * screen.Scaling);
        return new PixelPoint(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2);
    }

    /// <summary>
    /// Where another window goes before it opens on Hyprland: the middle of
    /// <paramref name="display"/>, or of the focused monitor. Hyprland would put it
    /// there too, but only after Avalonia has chosen the scale to draw it at: that
    /// of the display it was on before. Null when it already is on that display.
    /// </summary>
    internal static PixelPoint? MiddleOfDisplay(Window window, string? display = null)
    {
        if (Hyprland.Monitors().FirstOrDefault(m => display == null ? m.Focused : m.Name == display) is not { } monitor
            || window.Screens.All.FirstOrDefault(s => s.DisplayName == monitor.Name) is not { } screen
            || (window.Screens.ScreenFromPoint(window.Position)?.DisplayName == monitor.Name
                && Math.Abs(window.RenderScaling - screen.Scaling) < 0.01 && window.Position != default)) return null;
        var (area, middle) = (OverlayArea(screen, monitor), CenteredOn(screen, new GridSize(window.Width, window.Height), monitor));
        return new PixelPoint(Math.Max(area.X, middle.X), Math.Max(area.Y, middle.Y));
    }

    /// <summary>Hyprland's focused monitor; elsewhere the primary one.</summary>
    private Avalonia.Platform.Screen? OpeningScreen(Hyprland.Monitor? monitor)
        => Screens.All.FirstOrDefault(s => monitor != null && s.DisplayName == monitor.Name)
           ?? Screens.Primary ?? Screens.All.FirstOrDefault();

    /// <summary>
    /// Without the left edge: exactly there, a window counts for the X11 display before
    /// it as well, and Avalonia draws it at the smaller scale of the two. One of
    /// Hyprland's pixels, or its rounding would undo it.
    /// </summary>
    internal static PixelRect ClearOfNeighbour(PixelRect area, double pixelsPerLogical)
    {
        var edge = (int)Math.Ceiling(pixelsPerLogical);
        return new PixelRect(area.X + edge, area.Y, area.Width - edge, area.Height);
    }

    /// <summary>The part of <paramref name="screen"/> the bar leaves free, in the screen's pixels.</summary>
    internal static PixelRect OverlayArea(Avalonia.Platform.Screen screen, Hyprland.Monitor? monitor = null)
    {
        var area = screen.Bounds;
        monitor ??= Hyprland.Monitors().FirstOrDefault(m => m.Name == screen.DisplayName);
        if (monitor == null) return area;
        var k = Hyprland.PixelsPerLogical(area, monitor);
        if (monitor.ReservedLeft == 0) area = ClearOfNeighbour(area, k);
        return new PixelRect(
            area.X + (int)(monitor.ReservedLeft * k), area.Y + (int)(monitor.ReservedTop * k),
            area.Width - (int)((monitor.ReservedLeft + monitor.ReservedRight) * k),
            area.Height - (int)((monitor.ReservedTop + monitor.ReservedBottom) * k));
    }

    /// <summary>
    /// Asks Hyprland to focus the overlay once it has mapped the window, which
    /// happens asynchronously after Show — so poll briefly rather than once.
    /// </summary>
    private void FocusOnceMapped()
    {
        var attempts = 0;
        Avalonia.Threading.DispatcherTimer.Run(() =>
            IsVisible && !Hyprland.FocusWindow(Title ?? "") && ++attempts < 20,
            TimeSpan.FromMilliseconds(25));
    }

    /// <summary>Where the overlay belongs, while Hyprland is mapping it or taking it out of fullscreen.</summary>
    private PixelPoint? _placedAt;
    /// <summary>The display that place is on, when the overlay may have to get there first.</summary>
    private string? _placedOn;
    /// <summary>Asked for that place once more; only once, so as not to fight over it.</summary>
    private bool _corrected;
    private IDisposable? _placedTimeout;

    /// <summary>
    /// Hyprland doesn't keep a new X11 window's position when that is on
    /// another display than the focused one, and leaving fullscreen can bring
    /// the window back elsewhere. Later moves are converted with the scale of
    /// the display the window is on: once it is on the right one, ask again.
    /// </summary>
    private void ExpectPosition(PixelPoint position, string? display = null)
    {
        _placedAt = position;
        _placedOn = display;
        _corrected = false;
        _placedTimeout?.Dispose();
        _placedTimeout = Avalonia.Threading.DispatcherTimer.RunOnce(() => _placedAt = null, TimeSpan.FromSeconds(1));
    }

    private void CorrectPosition()
    {
        if (!IsMisplaced) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!IsMisplaced || _placedAt is not { } placed) return;
            // Before it is mapped this is the old place, or Hyprland's rounding: where it opens is still to come.
            var mapped = _placedOn == null || Hyprland.OwnWindow(Title ?? "") != null;
            _corrected = mapped;
            if (mapped && _placedOn is { } display && !BringToDisplay(display))
            {
                // Stays where Hyprland opened it, which is on a display at least.
                _putAt = Position;
                return;
            }
            Position = placed;
        });
    }

    private bool IsMisplaced => _placedAt is { } placed && !_corrected && !SamePlace(Position, placed)
        && !PanelIsMoving && WindowState == WindowState.Normal && Vm is not { IsWallMonitor: true };

    /// <summary>
    /// The focus moved on before Hyprland mapped the overlay (the pointer went
    /// back to the other display), or wasn't to be touched. False when the
    /// overlay can't be moved to that display.
    /// </summary>
    private bool BringToDisplay(string display)
    {
        var title = Title ?? "";
        if (Hyprland.IsOnMonitor(title, display)) return true;
        if (!Hyprland.MoveToMonitor(title, display) || !Hyprland.IsOnMonitor(title, display)) return false;
        // Hyprland keeps the logical size, which is another one in pixels there.
        _returningToNormal = true;
        ScheduleShape(ShapeDelay);
        if (!OpensQuietly) Hyprland.FocusWindow(title);
        return true;
    }

    /// <summary>
    /// Whether the overlay is where the user wants it. Not while it is still on
    /// its way to its place (<paramref name="expected"/>), nor where it was put
    /// (<paramref name="putAt"/>): centered because its display is gone, or
    /// pulled onto one that is too small for it, isn't where it was left.
    /// </summary>
    internal static bool IsUsersPosition(PixelPoint now, PixelPoint? expected, PixelPoint? putAt)
        => (expected is not { } e || SamePlace(now, e)) && (putAt is not { } p || !SamePlace(now, p));

    /// <summary>Converting to Hyprland's logical pixels and back can be off by a pixel or two.</summary>
    internal static bool SamePlace(PixelPoint a, PixelPoint b) => Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2;

    /// <summary>
    /// A saved panel position that still makes sense: the screen holding the
    /// panel's center, with the panel pulled fully onto it (a monitor may have
    /// shrunk or moved since). Null when the center lands on no screen at all —
    /// that monitor is gone: the Hyprland overlay then centers the panel, the
    /// kept-open panel falls back to the screen holding its saved corner.
    /// </summary>
    internal static PixelPoint? RestorablePosition(PixelPoint saved, PixelSize size, IEnumerable<PixelRect> screens)
    {
        var center = new PixelPoint(saved.X + size.Width / 2, saved.Y + size.Height / 2);
        foreach (var b in screens)
        {
            if (!b.Contains(center)) continue;
            return PulledOnto(b, saved, size);
        }
        return null;
    }

    /// <summary>
    /// The same for the overlay, whose places are kept per display: any part on
    /// that one is enough. Before the cameras are known the panel can be twice as
    /// tall as it was left, and its center past the edge.
    /// </summary>
    internal static PixelPoint? RestorablePositionOn(PixelRect display, PixelPoint saved, PixelSize size)
        => display.Intersects(new PixelRect(saved, size)) ? PulledOnto(display, saved, size) : null;

    private static PixelPoint PulledOnto(PixelRect area, PixelPoint corner, PixelSize size)
        => new(Math.Clamp(corner.X, area.X, Math.Max(area.X, area.Right - size.Width)),
               Math.Clamp(corner.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height)));

    /// <summary>A kept-open panel reopens where it was left, if that is still on a screen.</summary>
    private bool RestoreSavedPosition()
    {
        if (WindowState == WindowState.FullScreen) return true;
        if (QuickProtect.Core.Services.AppSettings.Shared.PanelPosition() is not { } saved) return false;
        var point = new PixelPoint(saved.X, saved.Y);
        // Each screen is tried with the panel sized in its own pixels (mixed-DPI
        // setups): the one holding the panel's center wins, and the panel is
        // kept within that screen's working area, clear of the taskbar.
        foreach (var screen in Screens.All)
        {
            var size = new PixelSize((int)Math.Round(Width * screen.Scaling), (int)Math.Round(Height * screen.Scaling));
            if (RestorablePosition(point, size, [screen.WorkingArea]) is { } restored)
            {
                Position = _place.Put(point, restored);
                return true;
            }
        }
        // Near the edge between screens of different scaling the center can
        // miss every screen; fall back to the one holding the saved corner.
        if (Screens.All.FirstOrDefault(s => s.WorkingArea.Contains(point)) is { } home)
        {
            var size = new PixelSize((int)Math.Round(Width * home.Scaling), (int)Math.Round(Height * home.Scaling));
            Position = _place.Put(point, PulledOnto(home.WorkingArea, point, size));
            return true;
        }
        return false;
    }

    /// <summary>Off Hyprland: a kept-open panel where it was left, a popover near the tray.</summary>
    private void PlaceAsWindow()
    {
        _place.Forget(); // where it is put now counts
        if (!KeepsOpen || !RestoreSavedPosition()) PositionNearTray();
    }

    private Avalonia.Threading.DispatcherTimer? _geometrySave;

    /// <summary>
    /// A kept-open panel is rarely hidden, so its spot and size are saved as
    /// they change (debounced), not only on hide — a logoff or crash keeps them.
    /// </summary>
    private void ScheduleGeometrySave()
    {
        if (!KeepsOpen || IsOverlay || !IsVisible || WindowState != WindowState.Normal) return;
        _geometrySave ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(500),
            Avalonia.Threading.DispatcherPriority.Background, (_, _) =>
            {
                _geometrySave?.Stop();
                if (!KeepsOpen || !IsVisible || WindowState != WindowState.Normal) return;
                SaveGeometry();
            });
        _geometrySave.Stop();
        _geometrySave.Start();
    }

    private void Header_Close(object? sender, RoutedEventArgs e) => Hide();

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState != WindowState.Normal) return;
        // The chrome header doubles as the drag handle for the borderless panel,
        // but only when the press isn't on an interactive control.
        if (e.Source is Control c && c.FindAncestorOfType<Button>() == null
            && c.FindAncestorOfType<ComboBox>() == null && c.FindAncestorOfType<TextBox>() == null)
        {
            FinishPanelMotion(moves: false);
            BeginMoveDrag(e);
        }
    }

    // Start/stop streams as the panel is shown/hidden so a closed panel never
    // keeps server-side allocations alive (mirrors the macOS open/close cleanup).
    // Teardown is deferred through the stream keep-alive grace (App.PanelClosed)
    // so a quick reopen re-attaches to the still-connected streams.
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
            OnWindowStateChanged(change.GetOldValue<WindowState>(), change.GetNewValue<WindowState>());
        if (change.Property == IsVisibleProperty && Vm is { } vm)
        {
            if (change.GetNewValue<bool>())
            {
                _focusLeftAt = null;
                App.Instance.PanelOpened();
                _openedAt = Environment.TickCount64;
                ShapeBeforeShowing();
                if (IsOverlay)
                {
                    PositionAsOverlay();
                    if (!OpensQuietly) FocusOnceMapped();
                }
                else PlaceAsWindow();
                vm.PanelShown();
                // Shortcuts work at once, and not as text in the search field.
                GridRoot.Focus();
            }
            else
            {
                vm.PanelHidden();
                SaveGeometry();
                StopPanelMotion();
                EndFocusMotion();
                EndDrag();
                _dragCancelled = false;
                // The panel opens as a window again.
                if (WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
                App.Instance.PanelClosed(vm);
            }
        }
    }

    // MARK: - Grid drag-to-reorder (pointer drag on a tile, threshold-gated so
    // plain clicks still focus the camera)

    private CameraTileViewModel? _dragTile;
    private Border? _dragVisual;
    private Point _dragStart;
    private bool _dragging;
    /// <summary>The tile whose place the pointer was over last; only reaching another one moves the camera.</summary>
    private CameraTileViewModel? _dragOver;
    private Point _dragGrip;
    /// <summary>The camera has just moved; the grid still has to say what is under the pointer now.</summary>
    private bool _dragSettling;
    /// <summary>Put down with Esc; letting the button go afterwards isn't a click.</summary>
    private bool _dragCancelled;

    private static Border? TileBorderAt(object? source)
    {
        for (var c = source as Control; c != null; c = c.Parent as Control)
            if (c is Border { DataContext: CameraTileViewModel } b) return b;
        return null;
    }

    private void Tile_DragPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragCancelled = false;
        if (Vm is not { IsGridMode: true }) return;
        if (TileBorderAt(e.Source) is not { DataContext: CameraTileViewModel tile } border) return;
        _dragTile = tile;
        _dragVisual = border;
        _dragStart = e.GetPosition(this);
        _dragging = false;
    }

    private void Tile_DragMoved(object? sender, PointerEventArgs e)
    {
        if (_dragCancelled && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) _dragCancelled = false;
        if (_dragTile is not { } tile) return;
        // Let go where the window didn't hear of it.
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndDrag();
            return;
        }
        if (!_dragging)
        {
            var d = e.GetPosition(this) - _dragStart;
            if (Math.Abs(d.X) < 12 && Math.Abs(d.Y) < 12) return;
            _dragging = true;
            _dragOver = tile;
            if (_dragVisual != null) _dragVisual.Opacity = 0.45;
            if (TileOnScreen(tile) is { } at)
            {
                _dragGrip = _dragStart - at.Position;
                DragPreview.Width = at.Width;
                DragPreview.Height = at.Height;
            }
            DragSurface.Source = tile.Client;
            DragSurface.ShowLatestFrame();
            DragPreview.IsVisible = true;
        }
        var pointer = e.GetPosition(TravelLayer);
        Canvas.SetLeft(DragPreview, pointer.X - _dragGrip.X);
        Canvas.SetTop(DragPreview, pointer.Y - _dragGrip.Y);
        DragOver(tile, e.GetPosition(Cameras));
    }

    /// <summary>The grid rearranges while the camera is dragged, like macOS, not only once it is dropped.</summary>
    private void DragOver(CameraTileViewModel tile, Point at)
    {
        if (Vm is not { } vm || _dragSettling) return;
        var over = TileAt(vm, at);
        if (over == _dragOver) return;
        _dragOver = over;
        if (over == null || over == tile) return;
        vm.MoveTile(tile, over);
        // Whatever the new arrangement brings under the pointer wasn't dragged to.
        _dragSettling = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _dragSettling = false;
                if (_dragging) _dragOver = TileAt(vm, at);
            },
            Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>By the places the layout gave the tiles, not by where they are while they glide.</summary>
    private static CameraTileViewModel? TileAt(MainViewModel vm, Point at)
        => vm.Tiles.FirstOrDefault(t => t.MatchesSearch && CameraCanvas.Target(t).Contains(at));

    private void EndDrag()
    {
        if (_dragVisual != null) _dragVisual.Opacity = 1.0;
        _dragTile = null;
        _dragVisual = null;
        _dragOver = null;
        _dragging = false;
        DragPreview.IsVisible = false;
        DragSurface.Source = null;
    }

    private void Tile_DragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragCancelled)
        {
            _dragCancelled = false;
            e.Handled = true;
            return;
        }
        var tile = _dragTile;
        var wasDragging = _dragging;
        if (tile != null && wasDragging) DragOver(tile, e.GetPosition(Cameras));
        EndDrag();
        if (tile == null || Vm is not { } vm) return;

        if (!wasDragging)
        {
            // Plain left-click anywhere on the tile (video included — it's
            // composited now) focuses the camera, like tapping a macOS tile.
            if (e.InitialPressMouseButton == MouseButton.Left) vm.Focus(tile.Camera);
            return;
        }

        e.Handled = true;
    }

    // MARK: - Tile context menu (macOS grid-tile menu parity, built dynamically)

    private void Tile_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Border { DataContext: CameraTileViewModel tile } border || Vm is not { } vm) return;
        e.Handled = true;
        var flyout = new MenuFlyout();
        var items = flyout.Items;

        var fullscreen = new MenuItem { Header = Localization.Loc.Get("View fullscreen") };
        fullscreen.Click += (_, _) => { vm.Focus(tile.Camera); EnterFullscreen(); };
        items.Add(fullscreen);

        var openProtect = new MenuItem { Header = Localization.Loc.Get("Open in Protect") };
        openProtect.Click += (_, _) => OpenInProtect(vm, tile);
        items.Add(openProtect);

        var pinned = App.Instance.PinnedWindows.IsPinned(tile.Camera.Id);
        var pin = new MenuItem
        {
            Header = Localization.Loc.Get(pinned ? "Unpin Floating Window" : "Pin as Floating Window")
        };
        pin.Click += (_, _) =>
        {
            if (pinned) App.Instance.PinnedWindows.Unpin(tile.Camera.Id);
            else App.Instance.PinnedWindows.Pin(tile.Camera);
        };
        items.Add(pin);

        items.Add(new Separator());

        if (vm.GridMode == GridMode.Custom)
        {
            // Size (Small / Medium / Large + reset)
            var currentSize = vm.SizeFor(tile);
            var sizeMenu = new MenuItem { Header = Localization.Loc.Get("Size") };
            foreach (var (label, size) in new[]
                     {
                     ("Small", QuickProtect.Core.Services.AppSettings.CameraSize.Small),
                     ("Medium", QuickProtect.Core.Services.AppSettings.CameraSize.Medium),
                     ("Large", QuickProtect.Core.Services.AppSettings.CameraSize.Large)
                 })
            {
                var isCurrent = currentSize == size || (currentSize == null && size == QuickProtect.Core.Services.AppSettings.CameraSize.Medium);
                var item = new MenuItem { Header = (isCurrent ? "✓ " : "   ") + Localization.Loc.Get(label) };
                var s = size;
                item.Click += (_, _) => vm.SetTileSize(tile, s);
                sizeMenu.Items.Add(item);
            }
            var resetSize = new MenuItem { Header = Localization.Loc.Get("Reset size to Auto") };
            resetSize.Click += (_, _) => vm.SetTileSize(tile, null);
            sizeMenu.Items.Add(new Separator());
            sizeMenu.Items.Add(resetSize);
            items.Add(sizeMenu);
        }
        else if (vm.Tiles.Count > 1)
        {
            // Sizes only mean something in the Custom Sizes layout.
            var large = new MenuItem
            {
                Header = Localization.Loc.Get("Show as Large Camera"),
                IsEnabled = tile.Camera.Id != vm.LargeCameraId
            };
            large.Click += (_, _) => vm.ShowAsLargeCamera(tile);
            items.Add(large);
        }

        // Stream quality (default + explicit tiers)
        var currentQuality = vm.QualityFor(tile);
        var qualityMenu = new MenuItem { Header = Localization.Loc.Get("Stream quality") };
        var useDefault = new MenuItem
        {
            // Composed like macOS ("Use default" + " (High)"), both parts from the catalog.
            Header = (currentQuality == null ? "✓ " : "   ") +
                     $"{Localization.Loc.Get("Use default")} ({QualityName(vm.DefaultQuality)})"
        };
        useDefault.Click += (_, _) => vm.SetTileQuality(tile, null);
        qualityMenu.Items.Add(useDefault);
        foreach (var q in new[] { StreamQuality.Auto, StreamQuality.Low, StreamQuality.Medium, StreamQuality.High })
        {
            var item = new MenuItem { Header = (currentQuality == q ? "✓ " : "   ") + QualityName(q) };
            var quality = q;
            item.Click += (_, _) => vm.SetTileQuality(tile, quality);
            qualityMenu.Items.Add(item);
        }
        items.Add(qualityMenu);

        items.Add(new Separator());

        // Add Camera (hidden cameras in this profile)
        var hidden = vm.HiddenCameras();
        if (hidden.Count > 0)
        {
            var addMenu = new MenuItem { Header = Localization.Loc.Get("Add Camera") };
            // With several sites, one labelled group per site (in site order).
            foreach (var group in vm.HiddenCamerasBySite())
            {
                if (group.SiteName is { } siteName)
                {
                    if (addMenu.Items.Count > 0) addMenu.Items.Add(new Separator());
                    addMenu.Items.Add(new MenuItem { Header = siteName, IsEnabled = false });
                }
                foreach (var cam in group.Cameras)
                {
                    var item = new MenuItem { Header = cam.Name };
                    var id = cam.Id;
                    item.Click += (_, _) => vm.UnhideCamera(id);
                    addMenu.Items.Add(item);
                }
            }
            items.Add(addMenu);
        }

        var hide = new MenuItem { Header = Localization.Loc.Get("Hide this camera") };
        hide.Click += (_, _) => vm.HideCamera(tile);
        items.Add(hide);

        TrackMenu(flyout);
        flyout.ShowAt(border, true);
    }

    /// <summary>The quality's display name from the catalog (macOS <c>StreamQuality.displayName</c>).</summary>
    private static string QualityName(StreamQuality q) => Localization.Loc.Get(q switch
    {
        StreamQuality.Auto => "Auto",
        StreamQuality.High => "High",
        StreamQuality.Medium => "Medium",
        _ => "Low"
    });

    /// <summary>The browser takes over: the panel would only be in front of it. The wall monitor stays.</summary>
    private void OpenInProtect(MainViewModel vm, CameraTileViewModel tile)
    {
        if (vm.OpenInProtect(tile) && !vm.IsWallMonitor) Hide();
    }

    // MARK: - Focus entry / exit

    private void Focus_Back(object? sender, RoutedEventArgs e) => ExitFocus();

    // MARK: - Focus-surface interactions (click back, double-click Protect,
    // drag-to-pan when zoomed, scroll pan, Ctrl+scroll digital zoom)

    private Point _focusPressPos;
    private bool _focusDragPanned;
    /// <summary>The further clicks of a double-click aren't for going back.</summary>
    private bool _focusDoubleClicked;
    private CancellationTokenSource? _pendingExit;

    private void FocusSurface_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _focusPressPos = e.GetPosition(FocusSurface);
        _focusDragPanned = false;
        _focusDoubleClicked = e.ClickCount >= 2;
        if (e.ClickCount == 2)
        {
            // Double-click: open in Protect (cancels the pending single-click exit).
            _pendingExit?.Cancel();
            _pendingExit = null;
            if (Vm is { FocusTile: { } ft } vm) OpenInProtect(vm, ft);
            e.Handled = true;
        }
    }

    private void FocusSurface_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (Vm?.FocusTile is not { IsDigitallyZoomed: true } ft) return;
        if (!e.GetCurrentPoint(FocusSurface).Properties.IsLeftButtonPressed) return;
        var pos = e.GetPosition(FocusSurface);
        var delta = pos - _focusPressPos;
        if (!_focusDragPanned && Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        _focusDragPanned = true;
        _focusPressPos = pos;
        var bounds = FocusSurface.Bounds;
        if (bounds.Width < 1 || bounds.Height < 1) return;
        // Drag moves the image with the pointer (macOS drag-to-pan).
        ft.DigitalPan(-delta.X / bounds.Width, -delta.Y / bounds.Height);
    }

    private void FocusSurface_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_focusDragPanned || _focusDoubleClicked || e.InitialPressMouseButton != MouseButton.Left) return;
        // Single click on the video goes back to the grid (macOS tap behavior),
        // deferred briefly so a double-click can cancel it.
        _pendingExit?.Cancel();
        _pendingExit?.Dispose();
        var cts = new CancellationTokenSource();
        _pendingExit = cts;
        _ = Task.Delay(280, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (Vm?.IsFocusMode == true) ExitFocus(); });
        });
    }

    private void FocusSurface_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Vm?.FocusTile is not { } ft) return;
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Ctrl+scroll (also what a touchpad pinch synthesizes on Windows).
            ft.DigitalZoomBy(e.Delta.Y > 0 ? 1.15 : 1 / 1.15);
        }
        else if (ft.IsDigitallyZoomed)
        {
            // Two-finger scroll pans the zoomed view (macOS scroll-to-pan).
            ft.DigitalPan(-e.Delta.X * 0.08, -e.Delta.Y * 0.08);
        }
    }

    private void Pip_Clicked(object? sender, PointerReleasedEventArgs e)
    {
        e.Handled = true;
        Vm?.SwapSecondary();
    }

    /// <summary>PiP sizing: ~26% of the focus width, 4:3, like macOS.</summary>
    private void FocusRoot_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var w = Math.Max(120, e.NewSize.Width * 0.26);
        PipBorder.Width = w;
        PipBorder.Height = w * 0.75 + 22; // + label row
    }

    // MARK: - Header actions

    private void Header_Settings(object? sender, RoutedEventArgs e) => App.Instance.ShowSettings();

    private async void Certificate_Review(object? sender, RoutedEventArgs e)
        => await App.Instance.ReviewCertificateAsync(this);

    private void Header_Quit(object? sender, RoutedEventArgs e) => App.Instance.RequestShutdown();

    private async void Header_SaveProfile(object? sender, RoutedEventArgs e)
    {
        var name = await NamePromptWindow.ShowAsync(this,
            Localization.Loc.Get("Save Current View as New Profile…"));
        if (!string.IsNullOrWhiteSpace(name)) Vm?.SaveCurrentViewAsProfile(name!);
    }

    /// <summary>Back to the grid: the fullscreen one if the camera was opened there, otherwise the window's.</summary>
    private void ExitFocus() => Vm?.ExitFocus();

    private void Focus_ToggleFullscreen(object? sender, RoutedEventArgs e) => ToggleFocusFullscreen();

    private void ToggleFocusFullscreen()
    {
        // The wall monitor's fullscreen isn't the camera's to end.
        if (Vm is { IsWallMonitor: true }) ExitFocus();
        else if (WindowState == WindowState.FullScreen) LeaveFullscreen();
        else EnterFullscreen();
    }

    private void Focus_Pin(object? sender, RoutedEventArgs e)
    {
        if (Vm?.FocusTile is { } ft) App.Instance.PinnedWindows.Pin(ft.Camera);
    }

    private void Focus_Snapshot(object? sender, RoutedEventArgs e) => CaptureSnapshot();

    private void Focus_Mute(object? sender, RoutedEventArgs e) => Vm?.FocusTile?.ToggleMute();

    private void Focus_SwapPip(object? sender, RoutedEventArgs e) => Vm?.SwapSecondary();

    private void Focus_Fill(object? sender, RoutedEventArgs e) => Vm?.FocusTile?.ToggleFill();

    private async void CaptureSnapshot()
    {
        if (Vm?.FocusTile is not { } ft) return;
        var result = await Services.SnapshotService.CaptureAsync(ft);
        Vm?.ShowToast(result.Message);
    }

    // MARK: - PTZ d-pad (pointer hold)

    private void Dpad_Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (Direction(sender) is { } d) Vm?.FocusTile?.PtzPress(d);
    }

    private void Dpad_Released(object? sender, PointerReleasedEventArgs e) => ReleaseDpad(sender);

    // Releasing on pointer-exit too, so a drag off the button stops the motion.
    private void Dpad_Exited(object? sender, PointerEventArgs e) => ReleaseDpad(sender);

    private void ReleaseDpad(object? sender)
    {
        if (Direction(sender) is { } d) Vm?.FocusTile?.PtzRelease(d);
    }

    private static PtzDirection? Direction(object? sender)
        => sender is Control { Tag: string tag } && Enum.TryParse<PtzDirection>(tag, out var d) ? d : null;

    // MARK: - Keyboard (arrows pan/tilt, I/O zoom, Esc back, F fullscreen)

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        HandleGlobalKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        HandleGlobalKeyUp(e);
    }

    private void HandleGlobalKeyDown(KeyEventArgs e)
    {
        if (e.Handled) return;
        if (Vm is not { } vm) return;
        if (WindowState == WindowState.FullScreen && vm.IsFocusMode) ShowHud();

        // Esc goes back one step at a time: camera → grid → window → closed.
        if (e.Key == Key.Escape && vm.IsFocusMode)
        {
            if (WindowState == WindowState.FullScreen && !vm.FullscreenStartedFromGrid && !vm.IsWallMonitor) LeaveFullscreen();
            else ExitFocus();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (WindowState == WindowState.FullScreen) LeaveFullscreen(); else Hide();
            e.Handled = true;
            return;
        }
        if (vm.IsFocusMode && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0
            && e.Key is Key.F or Key.Space or Key.S or Key.M or Key.C) return;
        if (e.Key is Key.F or Key.Space && vm.IsFocusMode)
        {
            if (_shortcutKeys.Press(e.Key, Environment.TickCount64)) ToggleFocusFullscreen();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.S && vm.IsFocusMode) { CaptureSnapshot(); e.Handled = true; return; }
        if (e.Key == Key.M && vm.IsFocusMode) { vm.FocusTile?.ToggleMute(); e.Handled = true; return; }
        if (e.Key == Key.C && vm.IsFocusMode) { vm.SwapSecondary(); e.Handled = true; return; }

        if (vm.FocusTile is not { } ft) return;

        // Digital zoom (crop-based, 1–8× like the macOS pinch zoom): +/- zoom,
        // 0 resets. Panning uses the arrows — plain arrows on non-PTZ cameras,
        // Shift+arrows on PTZ cameras (whose plain arrows drive the mount).
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: ft.DigitalZoomIn(); e.Handled = true; return;
            case Key.OemMinus or Key.Subtract: ft.DigitalZoomOut(); e.Handled = true; return;
            case Key.D0 or Key.NumPad0: ft.DigitalZoomReset(); e.Handled = true; return;
        }
        if (ft.IsDigitallyZoomed && (!ft.IsPtz || e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            const double step = 0.15; // fraction of the visible window per key press
            var panned = e.Key switch
            {
                Key.Left => (Vector?)new Vector(-step, 0),
                Key.Right => new Vector(step, 0),
                Key.Up => new Vector(0, -step),
                Key.Down => new Vector(0, step),
                _ => null
            };
            if (panned is { } p) { ft.DigitalPan(p.X, p.Y); e.Handled = true; return; }
        }

        if (MapKey(e.Key, ft) is not { } d) return;
        if (!_heldKeys.Add(e.Key)) { e.Handled = true; return; } // ignore key-repeat
        ft.PtzPress(d);
        e.Handled = true;
    }

    private void HandleGlobalKeyUp(KeyEventArgs e)
    {
        _shortcutKeys.Release(e.Key, Environment.TickCount64);
        if (!_heldKeys.Remove(e.Key)) return; // not a key we pressed (or tunnel already released it)
        if (Vm?.FocusTile is { } ft && MapKey(e.Key, ft) is { } d)
        {
            ft.PtzRelease(d);
            e.Handled = true;
        }
    }

    private static PtzDirection? MapKey(Key key, CameraTileViewModel ft) => key switch
    {
        Key.Left when ft.IsPtz => PtzDirection.Left,
        Key.Right when ft.IsPtz => PtzDirection.Right,
        Key.Up when ft.IsPtz => PtzDirection.Up,
        Key.Down when ft.IsPtz => PtzDirection.Down,
        Key.I when ft.CanZoom => PtzDirection.ZoomIn,
        Key.O when ft.CanZoom => PtzDirection.ZoomOut,
        _ => null
    };
}
