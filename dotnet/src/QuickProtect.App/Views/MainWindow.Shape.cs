using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Views;

// The panel takes the shape of the camera grid, so no empty bars remain.
//
// The size the user gave the panel (_requested) and the size it has are kept
// apart: shaping always starts from the former, so the panel doesn't shrink a
// little more with every change, and only the former is saved. A window
// manager reports every resize the same way, whoever asked for it, so a size
// is taken for the user's once it has settled and isn't the one set here.
public partial class MainWindow
{
    private static readonly GridSize MinimumPanelSize = new(400, 300);

    /// <summary>Quiet time after the last change. A window manager's own resize
    /// (GNOME, KDE) doesn't say when the drag ends, so it gets longer. Windows does
    /// (<see cref="_sizeMove"/>).</summary>
    private static readonly TimeSpan ShapeDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ForeignResizeDelay = TimeSpan.FromMilliseconds(700);

    private GridSize _requested;
    /// <summary>
    /// How many of the window's units make one of <see cref="_requested"/>. In the
    /// overlay that one is in Hyprland's logical pixels. Mostly the same, but not on
    /// a display connected or rescaled after the start, or with a scale the user
    /// set for the app (<see cref="LinuxDisplayScaling"/>).
    /// </summary>
    private double _unitsPerLogical = 1;
    /// <summary>The user's size in the window's units, on the display it was last worked out for.</summary>
    private GridSize RequestedHere => PanelShape.Scaled(_requested, _unitsPerLogical);
    /// <summary>The size last set here (or accepted from the user).</summary>
    private GridSize _applied;
    /// <summary>The window is coming back from fullscreen or maximized: its size is nobody's choice.</summary>
    private bool _returningToNormal;
    /// <summary>Another profile's panel size applies, even around an enlarged camera.</summary>
    private bool _profileSwitched;
    /// <summary>Everything above the grid; a guess until the first layout pass.</summary>
    private double _chromeHeight = 53;
    /// <summary>Where the overlay was centered; it recenters while it is still there.</summary>
    private PixelPoint? _centeredAt;
    private readonly PanelPlace _place = new();
    /// <summary>The display the overlay's size was last worked out for.</summary>
    private string? _shapedOn;
    /// <summary>The display X11 had it on then, which can be another one while it hangs over an edge.</summary>
    private string? _seenOn;
    /// <summary>How often it was asked back because it was drawn for the wrong display. Hyprland moves nothing that is being dragged.</summary>
    private int _pulls;
    private DispatcherTimer? _shapeTimer;
    /// <summary>Windows only: a drag it runs itself. Nothing takes or saves a size meanwhile.</summary>
    private readonly WindowsSizeMove _sizeMove = new();
    /// <summary>Such a drag has ended since the last look at the size.</summary>
    private bool _sizedByHand;

    private void InitializeShape()
    {
        // The per-profile panel size (macOS persists panel geometry).
        _requested = AppSettings.Shared.PanelSize() is { } saved
            ? new GridSize(saved.Width, saved.Height) : DefaultSize();
        SetSize(_requested);
        SizeChanged += (_, _) => ScheduleShape(IsOverlay || _sizedByHand ? ShapeDelay : ForeignResizeDelay);
        Grips.ResizeEnded += (_, _) => ScheduleShape(ShapeDelay);
        if (!OperatingSystem.IsWindows()) return;
        _sizeMove.Watch(this);
        _sizeMove.Ended += (_, _) =>
        {
            _sizedByHand = true;
            ScheduleShape(ShapeDelay);
            ScheduleGeometrySave();
        };
    }

    /// <summary>For a panel nobody has sized yet: by the display it is about to open on.</summary>
    private GridSize DefaultSize()
    {
        var monitor = IsOverlay ? Hyprland.FocusedMonitor() : null;
        if (OpeningScreen(monitor) is not { } screen) return new GridSize(Width, Height);
        var area = IsOverlay ? OverlayArea(screen, monitor) : screen.WorkingArea;
        var scale = monitor != null ? Hyprland.PixelsPerLogical(screen.Bounds, monitor) : screen.Scaling;
        return PanelShape.DefaultSize(new GridSize(area.Width / scale, area.Height / scale));
    }

    private void ScheduleShape(TimeSpan delay)
    {
        _shapeTimer ??= new DispatcherTimer(ShapeDelay, DispatcherPriority.Background, (_, _) =>
        {
            _shapeTimer?.Stop();
            Shape();
        });
        _shapeTimer.Stop();
        _shapeTimer.Interval = delay;
        _shapeTimer.Start();
    }

    /// <summary>
    /// Lets the panel take the grid's shape, unless something else decides its
    /// size right now: a drag, fullscreen, the wall monitor on its way to its
    /// display, or a single camera filling it (the grid's shape waits until the
    /// camera is back in its tile).
    /// </summary>
    private void Shape()
    {
        if (!IsVisible || WindowState != WindowState.Normal || UserIsResizing || PanelIsMoving || Vm is { IsWallMonitor: true }) return;
        var screen = CurrentScreen();
        // To another display, or this one has another scale now.
        var moved = IsOverlay && (screen?.DisplayName != _shapedOn || Math.Abs(UnitsPerLogicalOn(screen) - _unitsPerLogical) > 0.01);
        if (moved)
        {
            // Hyprland keeps the logical size, which is another one in pixels here. So does the app.
            _returningToNormal = true;
            // Its display is gone: where Hyprland put it instead is nobody's choice.
            if (_shapedOn is { } before && Screens.All.All(s => s.DisplayName != before)) _putAt = Position;
            var unitsBefore = _unitsPerLogical;
            ShapeFor(screen);
            _applied = PanelShape.Scaled(_applied, _unitsPerLogical / unitsBefore);
        }
        _seenOn = Screens.ScreenFromWindow(this)?.DisplayName;
        if (IsDrawnForAnotherDisplay)
        {
            // The size that came with the scale is nobody's choice either, and none set now would be right.
            _returningToNormal = true;
            if (++_pulls > 10) return; // the next move brings it here again
            Position = PulledIn(_applied);
            ScheduleShape(_pulls == 1 ? ShapeDelay : ForeignResizeDelay);
            return;
        }
        _pulls = 0;
        var refused = TakeUserSize();
        var returning = _returningToNormal;
        _returningToNormal = false;
        if (Vm is not { } vm) return;
        if (vm.IsFocusMode)
        {
            // Hyprland remembers an older size than the one before fullscreen.
            if (returning) SetSize(FittedTo(screen, _applied));
            if (moved) Position = PulledIn(_applied);
            if (!_profileSwitched) return;
        }
        _profileSwitched = false;
        var target = vm.IsFocusMode ? FittedTo(screen, RequestedHere) : ShapedSize(screen);
        // The window manager won't have this size (a tiled window): asking
        // again would go on forever.
        if (refused && Same(target, _applied)) return;
        var current = new GridSize(ClientSize.Width, ClientSize.Height);
        if (Same(target, current)) return;
        var position = PulledIn(target);
        MovePanel(new Rect(Position.X, Position.Y, current.Width, current.Height),
                  new Rect(position.X, position.Y, target.Width, target.Height));
    }

    /// <summary>Where the panel goes with this size; still not the user's place if it wasn't before.</summary>
    private PixelPoint PulledIn(GridSize size)
    {
        var position = PositionFor(size);
        if (_putAt is { } put && SamePlace(Position, put)) _putAt = position;
        return position;
    }

    private GridSize ShapedSize(Avalonia.Platform.Screen? screen)
    {
        var requested = FittedTo(screen, RequestedHere);
        return Vm?.ShapedPanelSize(requested, _chromeHeight, MinimumPanelSize) ?? requested;
    }

    /// <summary>
    /// The size, as far as this display has room for it, and never below the
    /// window's minimum: the window wouldn't take it, and the size it has instead
    /// would pass for one the user chose. The overlay opens on any
    /// of them, and past the edge it would show on the next one. Only for now:
    /// the size that is saved stays the user's.
    /// </summary>
    private static GridSize FittedTo(Avalonia.Platform.Screen? screen, GridSize size)
    {
        if (!IsOverlay || screen == null) return size;
        var area = OverlayArea(screen);
        return PanelShape.Within(size, new GridSize(area.Width / screen.Scaling, area.Height / screen.Scaling), MinimumPanelSize);
    }

    /// <summary>
    /// The display the panel is on. Hyprland decides that for the overlay: X11 can
    /// have the displays in another order, and then something that hangs over an
    /// edge here counts for a display on the other side.
    /// </summary>
    private Avalonia.Platform.Screen? CurrentScreen()
        => IsOverlay && Hyprland.MonitorOf(Title ?? "") is { } monitor
            && Screens.All.FirstOrDefault(s => s.DisplayName == monitor.Name) is { } screen
            ? screen : Screens.ScreenFromWindow(this);

    /// <summary>The button is still down, however long the pointer rests.</summary>
    private bool UserIsResizing => Grips.IsResizing || _sizeMove.IsUnderWay;

    private static bool Same(GridSize a, GridSize b) => PanelShape.Same(a, b);

    /// <summary>
    /// Takes over a size the user gave the window since the last one set here.
    /// True when it is the same as before: the window went back to it by itself.
    /// </summary>
    private bool TakeUserSize()
    {
        var size = new GridSize(ClientSize.Width, ClientSize.Height);
        var byHand = _sizedByHand;
        _sizedByHand = false;
        if (_returningToNormal) return false;
        switch (PanelShape.Compare(size, _applied, RequestedHere, byHand))
        {
            case PanelShape.SizeChange.None: return false;
            case PanelShape.SizeChange.WentBack: return true;
        }
        _requested = PanelShape.Scaled(size, 1 / _unitsPerLogical);
        _applied = size;
        _centeredAt = _putAt = null; // arranged by hand: it stays where it is
        _place.Forget();
        AppSettings.Shared.SetPanelSize(_requested.Width, _requested.Height);
        return false;
    }

    private void SetSize(GridSize size)
    {
        _applied = size;
        Width = size.Width;
        Height = size.Height;
    }

    /// <summary>
    /// Where the panel belongs once it has this size: a popover stays in its
    /// corner; a panel that stays open keeps its own, as long as it fits the screen.
    /// </summary>
    private PixelPoint PositionFor(GridSize size)
    {
        var now = Position;
        if (IsOverlay && _centeredAt == now)
        {
            // On the display it is on, wherever the focus has gone since.
            if (CurrentScreen() is not { } own) return now;
            var centered = CenteredOn(own, size);
            _centeredAt = centered;
            if (_placedAt != null) _placedAt = centered;
            return centered;
        }
        if (!KeepsOpen) return NearTrayPosition(size) ?? now;
        if (CurrentScreen() is not { } screen) return now;
        var area = IsOverlay ? OverlayArea(screen) : screen.WorkingArea;
        var k = screen.Scaling;
        var chosen = _place.Chosen(now);
        var frame = PanelShape.ResizedFrame(
            new GridRect(chosen.X, chosen.Y, 0, 0), new GridSize(size.Width * k, size.Height * k),
            new GridRect(area.X, area.Y, area.Width, area.Height));
        var position = _place.Put(chosen, new PixelPoint((int)Math.Round(frame.X), (int)Math.Round(frame.Y)));
        // Going back to the user's place: that is where it belongs from now on.
        if (_placedAt != null && chosen != now) _placedAt = position;
        return position;
    }

    /// <summary>The panel is about to appear: in shape from the start.</summary>
    private void ShapeBeforeShowing()
    {
        if (WindowState != WindowState.Normal) return;
        var screen = IsOverlay ? OpeningScreen(Hyprland.FocusedMonitor()) : null;
        ShapeFor(screen);
        _seenOn = _shapedOn;
        // Avalonia changes the scale once the window is there, and may bring back the size from before.
        if (IsDrawnForAnotherDisplay) _returningToNormal = true;
        SetSize(ShapedSize(screen));
        // Closed before the last look at its size: otherwise the next size chosen by hand would be taken for that one.
        if (_returningToNormal) ScheduleShape(ShapeDelay);
    }

    private void ShapeFor(Avalonia.Platform.Screen? screen)
    {
        _shapedOn = screen?.DisplayName;
        _unitsPerLogical = UnitsPerLogicalOn(screen);
    }

    /// <summary>As it was when Hyprland doesn't answer.</summary>
    private double UnitsPerLogicalOn(Avalonia.Platform.Screen? screen)
        => !IsOverlay || screen == null ? 1
            : Hyprland.Monitors().FirstOrDefault(m => m.Name == screen.DisplayName) is { } monitor
              && Hyprland.PixelsPerLogical(screen.Bounds, monitor) / screen.Scaling is > 0 and var units ? units
            : _unitsPerLogical;

    /// <summary>The overlay was moved to another display by hand: once it rests there, it has to fit that one.</summary>
    private void ShapeOnNewDisplay()
    {
        if (!IsOverlay || !IsVisible) return;
        if (_pulls > 10) _pulls = 0;
        if (IsOnUnseenDisplay || IsDrawnForAnotherDisplay) ScheduleShape(ForeignResizeDelay);
        // Its new size came first, and it is still being moved.
        else if (_shapeTimer is { IsEnabled: true } timer) ScheduleShape(timer.Interval);
    }

    /// <summary>Since the last look at its size the overlay got to another display, where Hyprland gives it another one.</summary>
    private bool IsOnUnseenDisplay => IsOverlay && Screens.ScreenFromWindow(this) is { } screen && screen.DisplayName != _seenOn;

    /// <summary>
    /// Avalonia draws a window at the scale of the display its top left corner is
    /// on for X11. Hanging over the left edge, that is whichever one X11 has there.
    /// </summary>
    private bool IsDrawnForAnotherDisplay => IsOverlay
        && Screens.All.FirstOrDefault(s => s.DisplayName == _shapedOn) is { } screen && Math.Abs(screen.Scaling - RenderScaling) > 0.01;

    private void SaveGeometry()
    {
        // Between displays the wall monitor has sizes and positions nobody chose;
        // so does a panel on its way to another shape.
        var normal = WindowState == WindowState.Normal && !PanelIsMoving && !_sizeMove.IsUnderWay && !_returningToNormal && !IsOnUnseenDisplay && !IsDrawnForAnotherDisplay && Vm is not { IsWallMonitor: true };
        if (normal) TakeUserSize();
        AppSettings.Shared.SetPanelSize(_requested.Width, _requested.Height);
        if (!KeepsOpen || !normal) return;
        var chosen = _place.Chosen(Position);
        if (IsOverlay)
        {
            // Hyprland no longer knows a closed window's display; this one is up to date.
            if (!IsUsersPosition(Position, expected: _placedAt, putAt: _putAt)
                || _shapedOn is not { } display || Screens.All.FirstOrDefault(s => s.DisplayName == display) is not { } screen) return;
            // Dragged so far past the edge that it wouldn't open there again: then where it was pulled back to.
            var size = new PixelSize((int)Math.Round(ClientSize.Width * screen.Scaling), (int)Math.Round(ClientSize.Height * screen.Scaling));
            if (RestorablePosition(chosen, size, [screen.Bounds]) == null) chosen = Position;
            AppSettings.Shared.SetPanelPositionOn(display, BoundsOf(screen), chosen.X, chosen.Y);
        }
        AppSettings.Shared.SetPanelPosition(chosen.X, chosen.Y);
    }

    /// <summary>
    /// Another profile: it has a panel size of its own, or takes over the
    /// current one. In fullscreen that is the size to go back to.
    /// </summary>
    private void OnProfileSwitched()
    {
        if (AppSettings.Shared.PanelSize() is { } saved) _requested = new GridSize(saved.Width, saved.Height);
        else AppSettings.Shared.SetPanelSize(_requested.Width, _requested.Height);
        _profileSwitched = true;
        // Whatever the window has now belongs to the profile before it.
        if (WindowState == WindowState.Normal) _applied = new GridSize(ClientSize.Width, ClientSize.Height);
        ScheduleShape(ShapeDelay);
    }

    /// <summary>Grid viewport resize → lay the tiles out again (macOS GeometryReader).</summary>
    private void GridScroll_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        Vm?.SetGridViewport(e.NewSize.Width, e.NewSize.Height, RenderScaling);
        if (WindowState != WindowState.Normal || Vm is not { IsGridMode: true, IsFullscreen: false }) return;
        var chrome = ClientSize.Height - e.NewSize.Height;
        if (chrome <= 0 || Math.Abs(chrome - _chromeHeight) < 0.5) return;
        // A notice appeared or went away.
        _chromeHeight = chrome;
        ScheduleShape(ShapeDelay);
    }
}
