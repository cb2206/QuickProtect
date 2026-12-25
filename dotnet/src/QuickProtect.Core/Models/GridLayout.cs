namespace QuickProtect.Core.Models;

/// <summary>How a layout profile arranges its cameras.</summary>
public enum GridMode
{
    /// <summary>Every camera visible at once, as large as the panel allows.</summary>
    Fit,
    /// <summary>One large camera, the others small beside or below it.</summary>
    Featured,
    /// <summary>Each camera has its own size (S/M/L of the panel width); scrolls.</summary>
    Custom
}

public static class GridModeExtensions
{
    /// <summary>The stored value (the same words the macOS app stores).</summary>
    public static string RawValue(this GridMode mode) => mode switch
    {
        GridMode.Featured => "featured",
        GridMode.Custom => "custom",
        _ => "fit"
    };

    public static GridMode? FromRawValue(string? raw) => raw switch
    {
        "fit" => GridMode.Fit,
        "featured" => GridMode.Featured,
        "custom" => GridMode.Custom,
        _ => null
    };
}

/// <summary>Width and height in layout units (Core has no UI toolkit to borrow one from).</summary>
public readonly record struct GridSize(double Width, double Height);

/// <summary>A rectangle in layout units, y pointing down.</summary>
public readonly record struct GridRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
    public GridSize Size => new(Width, Height);
    public GridRect Offset(double dx, double dy) => this with { X = X + dx, Y = Y + dy };
}

/// <summary>
/// Computes where each grid tile goes. Port of the macOS <c>GridLayout</c>:
/// pure geometry — no views, settings or screens — so every rule is
/// unit-tested, and the window can ask "how big would the grid be?" when it
/// shapes itself around it.
/// </summary>
public sealed class GridLayout
{
    /// <param name="Aspect">Width / height of the camera's picture.</param>
    /// <param name="Span">Columns out of <see cref="ColumnCount"/> in <see cref="GridMode.Custom"/>.</param>
    public readonly record struct Item(string Id, double Aspect, int Span = 2);

    public const int ColumnCount = 4;
    public const double Spacing = 2;
    /// <summary>Below this height a camera is no longer recognisable; Fit scrolls instead.</summary>
    public const double MinimumTileHeight = 90;
    /// <summary>The small tiles next to a featured camera may be a little smaller.</summary>
    public const double MinimumStripTileHeight = 64;

    private const double WideAspect = 16.0 / 9.0;

    /// <summary>Frame per camera id, in the coordinates of the scrolled content.</summary>
    public IReadOnlyDictionary<string, GridRect> Frames { get; } = new Dictionary<string, GridRect>();
    /// <summary>Size of the scrolled content; taller than the viewport when it scrolls.</summary>
    public GridSize ContentSize { get; }
    /// <summary>The tiles' bounding size plus the outer margin: the smallest viewport that shows this same layout.</summary>
    public GridSize HuggingSize { get; }
    /// <summary>True when the tiles don't fit the viewport's height.</summary>
    public bool Scrolls { get; }

    public GridLayout(IReadOnlyList<Item> items, GridMode mode, GridSize viewport, string? featuredId = null)
    {
        var area = new GridSize(viewport.Width - Spacing * 2, viewport.Height - Spacing * 2);
        if (items.Count == 0 || !(area.Width > 1) || !(area.Height > 1)) return;
        var sane = items.Select(i => i with { Aspect = Sane(i.Aspect), Span = Math.Clamp(i.Span, 1, ColumnCount) }).ToList();

        var block = mode switch
        {
            GridMode.Custom => CustomBlock(sane, area.Width),
            GridMode.Featured when sane.Count > 1 => FeaturedBlock(sane, featuredId ?? sane[0].Id, area),
            _ => FitBlock(sane, area, MinimumTileHeight)
        };

        Scrolls = block.Size.Height > area.Height + 0.5;
        // Sized modes are centred in the panel; custom sizes start at the top.
        var slackY = mode == GridMode.Custom ? 0 : Math.Max(0, (area.Height - block.Size.Height) / 2);
        var slackX = Math.Max(0, (area.Width - block.Size.Width) / 2);
        Frames = block.Frames.ToDictionary(f => f.Key, f => f.Value.Offset(Spacing + slackX, Spacing + slackY));
        ContentSize = new GridSize(viewport.Width, Math.Max(viewport.Height, block.Size.Height + Spacing * 2));
        HuggingSize = new GridSize(block.Size.Width + Spacing * 2, block.Size.Height + Spacing * 2);
    }

    /// <summary>A stream reporting nonsense dimensions must not break the whole grid.</summary>
    private static double Sane(double aspect)
        => double.IsFinite(aspect) && aspect > 0 ? Math.Clamp(aspect, 0.25, 8) : WideAspect;

    // MARK: - Blocks

    /// <summary>Tiles laid out from (0, 0), before centring.</summary>
    private sealed class Block
    {
        public Dictionary<string, GridRect> Frames { get; } = new();
        public GridSize Size { get; set; }

        public void Add(Block other, double x, double y)
        {
            foreach (var (id, rect) in other.Frames) Frames[id] = rect.Offset(x, y);
            Size = new GridSize(Math.Max(Size.Width, x + other.Size.Width), Math.Max(Size.Height, y + other.Size.Height));
        }
    }

    /// <summary>
    /// Fills rows in order with tiles of one height, breaking where the next
    /// tile would no longer fit <paramref name="width"/>.
    /// </summary>
    private static List<List<Item>> Rows(IReadOnlyList<Item> items, double height, double width)
    {
        var rows = new List<List<Item>>();
        List<Item>? row = null;
        double used = 0;
        foreach (var item in items)
        {
            var tile = item.Aspect * height;
            if (row != null && used + Spacing + tile > width + 0.01) row = null;
            if (row == null)
            {
                row = new List<Item>();
                rows.Add(row);
                used = tile;
            }
            else
            {
                used += Spacing + tile;
            }
            row.Add(item);
        }
        return rows;
    }

    /// <summary>How many rows <see cref="Rows"/> would make, without building them (the searches ask often).</summary>
    private static int RowCount(IReadOnlyList<Item> items, double height, double width)
    {
        var count = 0;
        double used = 0;
        foreach (var item in items)
        {
            var tile = item.Aspect * height;
            if (count == 0 || used + Spacing + tile > width + 0.01)
            {
                count++;
                used = tile;
            }
            else
            {
                used += Spacing + tile;
            }
        }
        return count;
    }

    /// <summary>
    /// The same number of rows, but as narrow as possible: 2 + 2 rather than
    /// 3 + 1 when the height is what limits the tiles.
    /// </summary>
    private static List<List<Item>> BalancedRows(IReadOnlyList<Item> items, double height, double width)
    {
        var count = RowCount(items, height, width);
        var narrow = items.Max(i => i.Aspect) * height;
        var wide = width;
        if (RowCount(items, height, narrow) <= count) return Rows(items, height, narrow);
        while (wide - narrow > 0.5)
        {
            var mid = (narrow + wide) / 2;
            if (RowCount(items, height, mid) <= count) wide = mid; else narrow = mid;
        }
        return Rows(items, height, wide);
    }

    private static double StackHeight(int rows, double tile) => rows * tile + (rows - 1) * Spacing;

    /// <summary>
    /// The largest tile height for which <paramref name="accepts"/>(rowCount, height)
    /// holds. Growing the tiles only ever adds rows and height, so bisection finds it.
    /// </summary>
    private static double LargestHeight(IReadOnlyList<Item> items, double width, double limit, Func<int, double, bool> accepts)
    {
        double low = 0;
        var high = Math.Min(limit, width / items.Max(i => i.Aspect));
        if (accepts(RowCount(items, high, width), high)) return high;
        for (var i = 0; i < 40; i++)
        {
            var mid = (low + high) / 2;
            if (accepts(RowCount(items, mid, width), mid)) low = mid; else high = mid;
        }
        return low;
    }

    /// <summary>
    /// Every tile the same height, uncropped, as large as possible with all of
    /// them in <paramref name="area"/>. With too many cameras for that, tiles
    /// stay at least <paramref name="minimumHeight"/> tall and the block grows
    /// past the area (it scrolls). They never get taller than
    /// <paramref name="maximumHeight"/>.
    /// </summary>
    private static Block FitBlock(IReadOnlyList<Item> items, GridSize area, double minimumHeight,
                                  double maximumHeight = double.PositiveInfinity)
    {
        var height = LargestHeight(items, area.Width, area.Height, (rows, tile) => StackHeight(rows, tile) <= area.Height);
        if (height < minimumHeight)
        {
            var floor = Math.Min(minimumHeight, area.Width / items.Max(i => i.Aspect));
            if (floor > height)
            {
                // Use the width those rows leave over.
                var rowCount = RowCount(items, floor, area.Width);
                height = Math.Max(floor, LargestHeight(items, area.Width, double.MaxValue, (rows, _) => rows <= rowCount));
            }
        }
        height = Math.Min(height, maximumHeight);
        return Place(BalancedRows(items, height, area.Width), height);
    }

    /// <summary>Stacks rows of equal-height tiles, each row centred.</summary>
    private static Block Place(List<List<Item>> rows, double height)
    {
        var widths = rows.Select(row => row.Sum(i => i.Aspect * height) + (row.Count - 1) * Spacing).ToList();
        var block = new Block { Size = new GridSize(widths.Max(), StackHeight(rows.Count, height)) };
        for (var index = 0; index < rows.Count; index++)
        {
            var x = (block.Size.Width - widths[index]) / 2;
            var y = index * (height + Spacing);
            foreach (var item in rows[index])
            {
                var width = item.Aspect * height;
                block.Frames[item.Id] = new GridRect(x, y, width, height);
                x += width + Spacing;
            }
        }
        return block;
    }

    /// <summary>
    /// One large tile with the others beside or below it, whichever split shows
    /// the most picture. The large tile gets at least half of the panel.
    /// </summary>
    private static Block FeaturedBlock(IReadOnlyList<Item> items, string featuredId, GridSize area)
    {
        var index = Math.Max(0, items.ToList().FindIndex(i => i.Id == featuredId));
        var main = items[index];
        var others = items.Where(i => i.Id != main.Id).ToList();
        if (others.Count == 0) return FitBlock(items, area, MinimumTileHeight);

        (Block Block, double Score, bool Beside, double Share)? best = null;
        void Consider(bool beside, double share)
        {
            if (Split(main, others, area, beside, share) is not { } split || split.Score <= (best?.Score ?? 0)) return;
            best = (split.Block, split.Score, beside, share);
        }
        foreach (var beside in new[] { true, false })
            for (var step = 0; step <= 21; step++) Consider(beside, 0.92 - 0.02 * step);
        // Then close in on the best split. A coarse step would leave bars, and
        // pick another split once the panel has been shaped to this one.
        foreach (var step in new[] { 0.004, 0.0008, 0.0002 })
        {
            if (best is not { } around) break;
            for (var offset = -5; offset <= 5; offset++) Consider(around.Beside, around.Share + offset * step);
        }
        if (best is { } found) return found.Block;

        // Too many cameras or too small a panel: the large tile on top, the
        // others scroll below it.
        var mainHeight = Math.Min(area.Height * 0.6, area.Width / main.Aspect);
        // A flat panorama is small up there: the others stay below its size.
        var limit = Math.Min(mainHeight * 0.75, Math.Sqrt(0.75 * mainHeight * mainHeight * main.Aspect / others.Max(i => i.Aspect)));
        var strip = FitBlock(others, new GridSize(area.Width, Math.Max(1, area.Height - mainHeight - Spacing)),
            Math.Min(MinimumTileHeight, limit), limit);
        return Join(main, new GridSize(mainHeight * main.Aspect, mainHeight), strip, beside: false);
    }

    /// <summary>
    /// One way to split the panel: <paramref name="share"/> of its width (or
    /// height) for the large tile. Null when the small tiles come out too
    /// small, or so large that nothing stands out.
    /// </summary>
    private static (Block Block, double Score)? Split(Item main, List<Item> others, GridSize area, bool beside, double share)
    {
        var mainHeight = beside
            ? Math.Min(area.Height, area.Width * share / main.Aspect)
            : Math.Min(area.Height * share, area.Width / main.Aspect);
        var mainSize = new GridSize(mainHeight * main.Aspect, mainHeight);
        var rest = beside
            ? new GridSize(area.Width - mainSize.Width - Spacing, area.Height)
            : new GridSize(area.Width, area.Height - mainSize.Height - Spacing);
        if (rest.Width <= 1 || rest.Height <= 1) return null;
        var strip = FitBlock(others, rest, minimumHeight: 0);
        var tile = strip.Frames.Values.First().Height;
        if (tile < MinimumStripTileHeight || tile > mainHeight * 0.75) return null;
        var block = Join(main, mainSize, strip, beside);
        var mainArea = mainSize.Width * mainSize.Height;
        var stripArea = strip.Frames.Values.Sum(f => f.Area);
        // Wider ones can be lower and still outgrow it.
        if (strip.Frames.Values.Max(f => f.Area) > mainArea * 0.9) return null;
        // Weighted towards the large tile: the point of this mode. A product,
        // not a sum: the large tile's last few percent must not cost the small
        // ones most of their size. `fill` counts against black bars.
        var fill = (mainArea + stripArea) / (block.Size.Width * block.Size.Height);
        // A panorama can cover more than a portrait "large" tile; last resort.
        var standsOut = strip.Frames.Values.Max(f => f.Area) < mainArea ? 1 : 0.1;
        return (block, Math.Pow(mainArea, 0.7) * Math.Pow(stripArea, 0.3) * fill * standsOut);
    }

    /// <summary>Puts the strip next to the large tile, the two centred on each other.</summary>
    private static Block Join(Item main, GridSize mainSize, Block strip, bool beside)
    {
        var big = new Block { Size = mainSize };
        big.Frames[main.Id] = new GridRect(0, 0, mainSize.Width, mainSize.Height);
        var block = new Block();
        if (beside)
        {
            var height = Math.Max(mainSize.Height, strip.Size.Height);
            block.Add(big, 0, (height - mainSize.Height) / 2);
            block.Add(strip, mainSize.Width + Spacing, (height - strip.Size.Height) / 2);
        }
        else
        {
            var width = Math.Max(mainSize.Width, strip.Size.Width);
            block.Add(big, (width - mainSize.Width) / 2, 0);
            block.Add(strip, (width - strip.Size.Width) / 2, mainSize.Height + Spacing);
        }
        return block;
    }

    /// <summary>
    /// Widths are 1, 2 or 4 columns of the panel; heights follow each picture.
    /// Rows fill left to right and are centred, tiles centred within a row.
    /// </summary>
    private static Block CustomBlock(IReadOnlyList<Item> items, double width)
    {
        var column = (width - Spacing * (ColumnCount - 1)) / ColumnCount;
        GridSize SizeOf(Item item)
        {
            var tile = item.Span * column + (item.Span - 1) * Spacing;
            return new GridSize(tile, tile / item.Aspect);
        }

        var rows = new List<List<Item>>();
        var used = ColumnCount;
        foreach (var item in items)
        {
            if (used + item.Span > ColumnCount)
            {
                rows.Add(new List<Item>());
                used = 0;
            }
            rows[^1].Add(item);
            used += item.Span;
        }

        var block = new Block();
        double y = 0;
        foreach (var row in rows)
        {
            var sizes = row.Select(SizeOf).ToList();
            var rowHeight = sizes.Max(s => s.Height);
            var x = (width - sizes.Sum(s => s.Width) - (row.Count - 1) * Spacing) / 2;
            for (var i = 0; i < row.Count; i++)
            {
                var size = sizes[i];
                block.Frames[row[i].Id] = new GridRect(x, y + (rowHeight - size.Height) / 2, size.Width, size.Height);
                x += size.Width + Spacing;
            }
            y += rowHeight + Spacing;
        }
        block.Size = new GridSize(width, Math.Max(0, y - Spacing));
        return block;
    }
}
