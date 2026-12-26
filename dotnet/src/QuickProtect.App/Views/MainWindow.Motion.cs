using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using QuickProtect.App.ViewModels;

namespace QuickProtect.App.Views;

// Enlarging a camera, like macOS: it grows out of its tile while its neighbours
// fade away, and shrinks back into its place on the way out. The grid and the
// focus view are separate views here, so a third surface playing the same
// stream travels between them.
public partial class MainWindow
{
    private FrameClock? _focusClock;
    private CameraTileViewModel? _travelling;
    private bool _growing;
    /// <summary>0: in its tile; 1: filling the panel.</summary>
    private double _enlarged;
    private double _enlargedFrom;
    private double _gridOpacityFrom;
    private CameraTileViewModel? _lastFocus;

    /// <summary>The camera shown enlarged changed; the views themselves follow their bindings.</summary>
    private void AnimateFocus(MainViewModel vm)
    {
        var focus = vm.FocusTile ?? _lastFocus;
        _lastFocus = vm.FocusTile;
        var tile = vm.Tiles.FirstOrDefault(t => t.Camera.Id == focus?.Camera.Id && t.MatchesSearch);
        // Nothing on screen to start from, or to go back to.
        if (!IsVisible || focus == null || tile?.Client is not { HasFrame: true } client || TileOnScreen(tile) is null)
        {
            EndFocusMotion();
            return;
        }
        var underway = _travelling == tile;
        _travelling = tile;
        _growing = vm.IsFocusMode;
        _enlargedFrom = _enlarged = underway ? _enlarged : _growing ? 0 : 1;
        _gridOpacityFrom = underway ? GridScroll.Opacity : _growing ? 1 : 0;
        SetGridOpacity(_gridOpacityFrom);
        TravellerSurface.Fill = focus.FillMode;
        TravellerSurface.Source = client;
        TravellerSurface.ShowLatestFrame();
        Traveller.IsVisible = true;
        vm.GridLingers = _growing;
        FocusSurface.Opacity = FocusBackdrop.Opacity = FocusChrome.Opacity = _growing ? 0 : 1;
        PlaceTraveller();
        _focusClock ??= new FrameClock(this, FocusTick);
        _focusClock.Start();
    }

    private bool FocusTick(TimeSpan elapsed)
    {
        if (!IsVisible || _travelling == null)
        {
            EndFocusMotion();
            return false;
        }
        var progress = Motion.Spring(elapsed);
        _enlarged = Motion.Lerp(_enlargedFrom, _growing ? 1 : 0, progress);
        SetGridOpacity(Motion.Lerp(_gridOpacityFrom, _growing ? 0 : 1, Motion.EaseOut(elapsed, Motion.Neighbours)));
        if (_growing) FocusChrome.Opacity = Math.Clamp(progress, 0, 1);
        PlaceTraveller();
        if (elapsed < Motion.Focus) return true;
        EndFocusMotion();
        return false;
    }

    /// <summary>The header comes and goes with the other cameras.</summary>
    private void SetGridOpacity(double opacity) => GridScroll.Opacity = HeaderLayer.Opacity = opacity;

    /// <summary>Both ends are looked up every time: the panel can change size meanwhile (fullscreen).</summary>
    private void PlaceTraveller()
    {
        if (_travelling == null || TileOnScreen(_travelling) is not { } tile) return;
        var frame = Motion.Lerp(tile, new Rect(TravelLayer.Bounds.Size), _enlarged);
        Canvas.SetLeft(Traveller, frame.X);
        Canvas.SetTop(Traveller, frame.Y);
        Traveller.Width = frame.Width;
        Traveller.Height = frame.Height;
        Traveller.CornerRadius = new CornerRadius(_enlarged > 0.95 ? 0 : 4);
    }

    /// <summary>Also puts everything right when there was no motion.</summary>
    internal void EndFocusMotion()
    {
        _focusClock?.Stop();
        _travelling = null;
        Traveller.IsVisible = false;
        TravellerSurface.Source = null;
        SetGridOpacity(1);
        FocusSurface.Opacity = FocusBackdrop.Opacity = FocusChrome.Opacity = 1;
        _enlarged = Vm is { IsFocusMode: true } ? 1 : 0;
        if (Vm is { } vm) vm.GridLingers = false;
    }

    private CameraCanvas? _cameraCanvas;
    private CameraCanvas? Cameras => _cameraCanvas ??= GridScroll.GetVisualDescendants().OfType<CameraCanvas>().FirstOrDefault();

    /// <summary>Where the grid has the tile, in the coordinates of the layers above it.</summary>
    private Rect? TileOnScreen(CameraTileViewModel tile)
        => tile.TileWidth > 0 && Cameras?.TranslatePoint(new Point(tile.TileX, tile.TileY), TravelLayer) is { } at
            ? new Rect(at, new Size(tile.TileWidth, tile.TileHeight)) : null;

    // MARK: - The panel easing into the grid's shape

    private FrameClock? _panelClock;
    private Rect _panelFrom, _panelTo;

    /// <summary>The panel's size and place are on the way to another shape; neither is the user's choice.</summary>
    private bool PanelIsMoving => _panelClock is { IsRunning: true };

    private void StopPanelMotion() => _panelClock?.Stop();

    /// <summary>Something else takes over the window: straight to the end, so no size on the way is mistaken for a chosen one.</summary>
    /// <param name="moves">False leaves the panel where it is right now.</param>
    private void FinishPanelMotion(bool moves = true)
    {
        if (!PanelIsMoving) return;
        StopPanelMotion();
        SetSize(new(_panelTo.Width, _panelTo.Height));
        if (moves) Position = PanelTarget;
    }

    private PixelPoint PanelTarget => new((int)_panelTo.X, (int)_panelTo.Y);

    /// <param name="from">Position in screen pixels, size in window units; so is <paramref name="to"/>.</param>
    private void MovePanel(Rect from, Rect to)
    {
        (_panelFrom, _panelTo) = (from, to);
        // Size and position reach the screen one after the other. Hyprland keeps
        // up; elsewhere a panel held in a corner would tremble all the way.
        if (!IsOverlay && from.Position != to.Position)
        {
            SetSize(new(to.Width, to.Height));
            Position = PanelTarget;
            return;
        }
        _panelClock ??= new FrameClock(this, elapsed =>
        {
            // The user takes over, or another state decides the size.
            if (!IsVisible || Grips.IsResizing || WindowState != WindowState.Normal) return false;
            var frame = Motion.Lerp(_panelFrom, _panelTo, Motion.EasePanel(elapsed));
            SetSize(new(Math.Round(frame.Width), Math.Round(frame.Height)));
            var position = new PixelPoint((int)Math.Round(frame.X), (int)Math.Round(frame.Y));
            if (position != Position) Position = position;
            if (elapsed < Motion.Panel) return true;
            // What came up on the way was put off.
            ScheduleShape(ShapeDelay);
            return false;
        });
        _panelClock.Start();
    }
}
