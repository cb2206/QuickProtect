namespace QuickProtect.Core.Models;

/// <summary>The screen corner where the live windows of alerts stack up.</summary>
public enum AlertCorner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>A window's place or a screen's work area; Y grows downwards.</summary>
public readonly record struct AlertFrame(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public static class AlertCorners
{
    public const double Margin = 16;
    public const double Gap = 10;

    /// <summary>The stored name, the same as in the macOS app's preferences.</summary>
    public static string RawValue(this AlertCorner corner) => corner switch
    {
        AlertCorner.TopLeft => "topLeft",
        AlertCorner.TopRight => "topRight",
        AlertCorner.BottomLeft => "bottomLeft",
        _ => "bottomRight"
    };

    /// <summary>Null for a name this version doesn't know.</summary>
    public static AlertCorner? FromRawValue(string? raw)
    {
        foreach (var corner in Enum.GetValues<AlertCorner>())
            if (corner.RawValue() == raw) return corner;
        return null;
    }

    /// <summary>
    /// Frames for windows of these sizes within <paramref name="area"/>, the
    /// first one in the corner and the others following along the edge. A window
    /// that no longer fits starts a new column further in; where there is no
    /// room for that either, windows overlap rather than leave the screen.
    /// </summary>
    public static IReadOnlyList<AlertFrame> Frames(
        this AlertCorner corner, IEnumerable<PinnedWindowGeometry.Size> sizes, AlertFrame area)
    {
        var isLeft = corner is AlertCorner.TopLeft or AlertCorner.BottomLeft;
        var isTop = corner is AlertCorner.TopLeft or AlertCorner.TopRight;
        var frames = new List<AlertFrame>();
        double along = Margin, inward = Margin, columnWidth = 0;
        foreach (var size in sizes)
        {
            if (along > Margin && along + size.Height + Margin > area.Height)
            {
                inward += columnWidth + Gap;
                along = Margin;
                columnWidth = 0;
            }
            var x = isLeft ? Math.Min(area.X + inward, area.Right - size.Width)
                           : Math.Max(area.Right - inward - size.Width, area.X);
            var y = isTop ? area.Y + along : area.Bottom - along - size.Height;
            frames.Add(new AlertFrame(x, y, size.Width, size.Height));
            along += size.Height + Gap;
            columnWidth = Math.Max(columnWidth, size.Width);
        }
        return frames;
    }
}

/// <summary>
/// How long an alert's live window stays: while something is going on, and a
/// little longer. Time is passed in, so the rules are tested without waiting.
/// </summary>
public sealed class LiveAlertTiming
{
    /// <summary>At least, so there is time to look up and for the video to start.</summary>
    public static readonly TimeSpan Minimum = TimeSpan.FromSeconds(20);
    /// <summary>After the end of the detection.</summary>
    public static readonly TimeSpan Tail = TimeSpan.FromSeconds(10);
    /// <summary>
    /// After the latest detection began: somebody working in the garden all day
    /// is no longer news, and the end of a detection can get lost.
    /// </summary>
    public static readonly TimeSpan Maximum = TimeSpan.FromSeconds(300);
    /// <summary>
    /// How much longer the pointer over a window can hold it open. Not for good:
    /// the pointer may just have been left in that corner.
    /// </summary>
    public static readonly TimeSpan PointerHold = TimeSpan.FromSeconds(600);

    /// <summary>Detections still going on.</summary>
    private readonly HashSet<string> _ongoing = new();
    private DateTime _earliestClose = DateTime.MinValue;
    private DateTime _latestStart = DateTime.MinValue;

    /// <param name="isMoment">Nothing follows that would say it is over (a ring).</param>
    public void Begin(string eventId, DateTime now, bool isMoment = false)
    {
        if (!isMoment) _ongoing.Add(eventId);
        _latestStart = now;
        KeepUntil(now + Minimum);
    }

    /// <summary>Ignored for detections the window isn't about.</summary>
    public void End(string eventId, DateTime now)
    {
        if (_ongoing.Remove(eventId)) KeepUntil(now + Tail);
    }

    private void KeepUntil(DateTime time)
    {
        if (time > _earliestClose) _earliestClose = time;
    }

    public DateTime ClosesAt => _ongoing.Count == 0 ? _earliestClose : _latestStart + Maximum;
}
