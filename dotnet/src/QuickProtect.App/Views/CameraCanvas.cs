using Avalonia;
using Avalonia.Controls;
using QuickProtect.App.ViewModels;

namespace QuickProtect.App.Views;

/// <summary>
/// Puts every camera tile where the grid layout wants it, and lets the tiles
/// glide there when the arrangement changes (another layout, order or profile,
/// a search). Resizing the panel doesn't animate: tiles follow the window's
/// edge without lagging behind. Tiles are moved and resized in place, so their
/// video surfaces are never rebuilt.
/// </summary>
public sealed class CameraCanvas : Panel
{
    private readonly FrameClock _clock;
    /// <summary>Where each tile is on screen right now.</summary>
    private readonly Dictionary<CameraTileViewModel, Rect> _shown = new();
    private Dictionary<CameraTileViewModel, Rect> _from = new();
    private double _progress = 1;
    private MainViewModel? _vm;

    public CameraCanvas() => _clock = new FrameClock(this, Tick);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.TilesPlaced -= OnTilesPlaced;
        _vm = DataContext as MainViewModel;
        if (_vm != null) _vm.TilesPlaced += OnTilesPlaced;
        InvalidateMeasure();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Finish();
    }

    private void OnTilesPlaced(bool rearranged)
    {
        if (rearranged && IsEffectivelyVisible && TopLevel.GetTopLevel(this) is { IsVisible: true })
        {
            _from = new Dictionary<CameraTileViewModel, Rect>(_shown); // also from halfway
            _progress = 0;
            _clock.Start();
        }
        InvalidateMeasure();
    }

    private bool Tick(TimeSpan elapsed)
    {
        _progress = Motion.EaseInOut(elapsed, Motion.Arrange);
        InvalidateMeasure();
        if (_progress < 1) return true;
        _from.Clear();
        return false;
    }

    private void Finish()
    {
        _clock.Stop();
        _from.Clear();
        _progress = 1;
    }

    /// <summary>The place the layout gave a tile, whatever it is still moving through.</summary>
    internal static Rect Target(CameraTileViewModel tile) => new(tile.TileX, tile.TileY, tile.TileWidth, tile.TileHeight);

    protected override Size MeasureOverride(Size availableSize)
    {
        var present = new HashSet<CameraTileViewModel>();
        foreach (var child in Children)
        {
            if (child.DataContext is not CameraTileViewModel tile) continue;
            present.Add(tile);
            var target = Target(tile);
            var moving = _progress < 1;
            var start = _from.GetValueOrDefault(tile);
            // One that wasn't there before appears in its place.
            var appears = moving && start.Width <= 0;
            var frame = moving && !appears && target.Width > 0 ? Motion.Lerp(start, target, _progress) : target;
            child.Opacity = appears ? _progress : 1;
            _shown[tile] = frame;
            child.Measure(frame.Size);
        }
        foreach (var gone in _shown.Keys.Where(t => !present.Contains(t)).ToList()) _shown.Remove(gone);
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0,
                        double.IsFinite(availableSize.Height) ? availableSize.Height : 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            if (child.DataContext is CameraTileViewModel tile && _shown.TryGetValue(tile, out var frame))
                child.Arrange(frame);
        return finalSize;
    }
}
