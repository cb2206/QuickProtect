namespace QuickProtect.Core.Models;

/// <summary>
/// Picks the stream quality <see cref="StreamQuality.Auto"/> cameras use in the
/// grid from how many screen pixels each tile covers. The controller's tiers
/// are roughly 360 lines (low), 720 (medium) and the sensor's native resolution
/// (high). Every change costs the controller a new session, so a tile must
/// clearly outgrow or undercut its tier before it switches.
/// </summary>
public static class GridQuality
{
    /// <summary>Tile height (16:9 equivalent, in pixels) above which a tier looks soft…</summary>
    public const double LowUpTo = 480;
    public const double MediumUpTo = 1100;
    /// <summary>…and how far below that a tile must shrink before it steps back down.</summary>
    public const double Hysteresis = 0.85;
    /// <summary>Native streams are 4K and up; decoding many at once isn't worth it.</summary>
    public const int MaximumHighTiles = 2;

    /// <summary>
    /// Height of a 16:9 tile with the same number of pixels, so a portrait
    /// doorbell and a panorama are judged by the detail they can show.
    /// </summary>
    public static double EquivalentHeight(GridSize size, double scale)
        => Math.Sqrt(Math.Max(0, size.Width) * Math.Max(0, size.Height) * 9 / 16) * scale;

    public static StreamQuality Tier(double height, StreamQuality? current)
    {
        var rank = current?.Rank() ?? 0;
        if (height > MediumUpTo * (rank >= StreamQuality.High.Rank() ? Hysteresis : 1)) return StreamQuality.High;
        if (height > LowUpTo * (rank >= StreamQuality.Medium.Rank() ? Hysteresis : 1)) return StreamQuality.Medium;
        return StreamQuality.Low;
    }

    /// <summary>
    /// Qualities for a whole grid. When more tiles than <see cref="MaximumHighTiles"/>
    /// would qualify for high, all of them stay at medium rather than two
    /// arbitrary ones looking sharper than their neighbours.
    /// </summary>
    public static Dictionary<string, StreamQuality> Resolve(IReadOnlyDictionary<string, GridRect> frames, double scale,
                                                           IReadOnlyDictionary<string, StreamQuality> current)
    {
        var result = frames.ToDictionary(f => f.Key, f => Tier(EquivalentHeight(f.Value.Size, scale),
            current.TryGetValue(f.Key, out var now) ? now : null));
        if (result.Values.Count(q => q == StreamQuality.High) > MaximumHighTiles)
            foreach (var id in result.Where(q => q.Value == StreamQuality.High).Select(q => q.Key).ToList())
                result[id] = StreamQuality.Medium;
        return result;
    }
}

/// <summary>The grid's current per-tile qualities, remembered so the hysteresis has something to compare with.</summary>
public sealed class GridQualityBoard
{
    private Dictionary<string, StreamQuality> _qualities = new();

    /// <summary>Low until the camera has a tile.</summary>
    public StreamQuality QualityFor(string cameraId) => _qualities.GetValueOrDefault(cameraId, StreamQuality.Low);

    public void Update(IReadOnlyDictionary<string, GridRect> frames, double scale)
        => _qualities = GridQuality.Resolve(frames, scale, _qualities);
}
