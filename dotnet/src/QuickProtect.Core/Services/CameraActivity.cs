using System.Text.Json;

namespace QuickProtect.Core.Services;

/// <summary>
/// What a camera reports, most urgent first. Also the detection types a user
/// can choose alerts for; <see cref="ActivityKinds.RawValue"/> is what the
/// preferences store.
/// </summary>
public enum ActivityKind { Ring, Person, Vehicle, Animal, Package, Sound, Motion }

public static class ActivityKinds
{
    public static readonly IReadOnlyList<ActivityKind> All = Enum.GetValues<ActivityKind>();

    /// <summary>The stored name, the same as in the macOS app's preferences.</summary>
    public static string RawValue(this ActivityKind kind) => kind switch
    {
        ActivityKind.Ring => "ring",
        ActivityKind.Person => "person",
        ActivityKind.Vehicle => "vehicle",
        ActivityKind.Animal => "animal",
        ActivityKind.Package => "package",
        ActivityKind.Sound => "sound",
        _ => "motion"
    };

    /// <summary>Null for a name this version doesn't know.</summary>
    public static ActivityKind? FromRawValue(string? raw)
    {
        foreach (var kind in All)
            if (kind.RawValue() == raw) return kind;
        return null;
    }

    /// <summary>
    /// The kind a controller's smart-detect object type belongs to. Coarser
    /// than the controller: nobody wants a switch of its own for a face.
    /// </summary>
    public static ActivityKind? ForObjectType(string type) => type switch
    {
        "person" or "face" => ActivityKind.Person,
        "vehicle" or "licensePlate" => ActivityKind.Vehicle,
        "animal" => ActivityKind.Animal,
        "package" => ActivityKind.Package,
        _ => null
    };
}

/// <summary>
/// One message of the Integration API's event feed (<c>/v1/subscribe/events</c>):
/// <c>{"type": "add"|"update", "item": {…}}</c>. Updates may carry only the
/// fields that changed, so all but the id are optional.
/// </summary>
public sealed record ProtectEvent(string Id, string? Type = null, string? CameraId = null, bool Ended = false)
{
    public IReadOnlyList<string> Detected { get; init; } = Array.Empty<string>();

    /// <summary>The feed announced the event with this message ("add").</summary>
    public bool IsAnnouncement { get; init; }

    public DateTime? StartedAt { get; init; }
    public DateTime? EndedAt { get; init; }

    /// <summary>Null for anything that isn't an event message.</summary>
    public static ProtectEvent? Parse(ReadOnlyMemory<byte> message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object
                || Text(item, "id") is not { } id) return null;
            return new ProtectEvent(id, Text(item, "type"), Text(item, "device"),
                item.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.Number)
            {
                Detected = item.TryGetProperty("smartDetectTypes", out var types) && types.ValueKind == JsonValueKind.Array
                    ? types.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
                    : Array.Empty<string>(),
                IsAnnouncement = Text(doc.RootElement, "type") == "add",
                StartedAt = Time(item, "start"),
                EndedAt = Time(item, "end")
            };
        }
        catch (JsonException ex)
        {
            Log.Line($"[Events] ignored a message: {ex.Message}");
            return null;
        }
    }

    private static string? Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static readonly double LastMillisecond = (DateTime.MaxValue - DateTime.UnixEpoch).TotalMilliseconds - 1;

    /// <summary>Milliseconds since 1970, as UTC; null for anything a date can't hold.</summary>
    private static DateTime? Time(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
           && value.TryGetDouble(out var ms) && ms >= 0 && ms < LastMillisecond
            ? DateTime.UnixEpoch.AddMilliseconds(ms) : null;

    private bool IsSmartDetection => Type is "smartDetectZone" or "smartDetectLine" or "smartDetectLoiterZone";

    /// <summary>
    /// Everything the event is known to have seen or heard. A smart detection
    /// is announced before it is classified, so this can be empty at first.
    /// </summary>
    public IReadOnlySet<ActivityKind> Kinds => Type switch
    {
        "ring" => new HashSet<ActivityKind> { ActivityKind.Ring },
        "motion" => new HashSet<ActivityKind> { ActivityKind.Motion },
        "smartAudioDetect" => new HashSet<ActivityKind> { ActivityKind.Sound },
        _ when IsSmartDetection => Detected.Select(ActivityKinds.ForObjectType).OfType<ActivityKind>().ToHashSet(),
        _ => new HashSet<ActivityKind>()
    };

    /// <summary>
    /// The highlight this event asks for; null for the many event types that
    /// aren't something happening in front of a camera. Something moved even if
    /// it isn't classified yet.
    /// </summary>
    public ActivityKind? Kind
        => Kinds is { Count: > 0 } kinds ? kinds.Min() : IsSmartDetection ? ActivityKind.Motion : null;

    /// <summary>What the debug log tells apart: messages alike in this are noted once.</summary>
    public string Signature
        => $"{Type ?? "no type"} [{string.Join(", ", Detected.Order(StringComparer.Ordinal))}] "
           + (IsAnnouncement ? "add" : "update") + (Ended ? " ended" : "");

    /// <summary>This message on top of what <paramref name="earlier"/> ones said about the same event.</summary>
    public ProtectEvent MergedOnto(ProtectEvent earlier) => earlier with
    {
        Type = Type ?? earlier.Type,
        CameraId = CameraId ?? earlier.CameraId,
        Ended = Ended || earlier.Ended,
        Detected = earlier.Detected.Union(Detected).ToList(),
        StartedAt = StartedAt ?? earlier.StartedAt,
        EndedAt = EndedAt ?? earlier.EndedAt
    };
}

public enum DetectionPhase { Started, Updated, Ended }

/// <summary>One camera event as far as it is known: what alerts are decided on.</summary>
/// <param name="EventId">Generated by the controller and, like camera ids, unique across consoles.</param>
/// <param name="Kinds">Every classified type so far; empty while a smart detection has none.</param>
public sealed record CameraDetection(string EventId, string CameraId, IReadOnlySet<ActivityKind> Kinds, DetectionPhase Phase)
{
    public DateTime? StartedAt { get; init; }

    /// <summary>It was already going on when the feed started: no news to alert about.</summary>
    public bool PredatesFeed { get; init; }
}

/// <summary>A bounded set of ids that forgets the oldest once full. Not thread-safe.</summary>
public sealed class RecentIds(int capacity)
{
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _members = new();

    public bool Contains(string id) => _members.Contains(id);

    /// <summary>True when the id was not already present.</summary>
    public bool Add(string id)
    {
        if (!_members.Add(id)) return false;
        _order.Enqueue(id);
        if (_order.Count > Math.Max(1, capacity)) _members.Remove(_order.Dequeue());
        return true;
    }
}

/// <summary>
/// Turns the event feed into "which cameras are active right now", and each
/// message into what is known about its event. Time is passed in, so the rules
/// are tested without waiting. Not thread-safe.
/// </summary>
public sealed class ActivityTracker
{
    /// <summary>How long a highlight outlives its event; a passing car is over before anyone looks up.</summary>
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(5);
    /// <summary>A ring is a moment, not a span: it ends as soon as it starts.</summary>
    public static readonly TimeSpan RingLinger = TimeSpan.FromSeconds(20);
    /// <summary>An event whose end never arrives (feed dropped) stops counting.</summary>
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(120);
    /// <summary>
    /// An event first heard of through an update after it ended this long ago
    /// is old news (the controller still edits finished events).
    /// </summary>
    public static readonly TimeSpan OldNews = TimeSpan.FromSeconds(30);

    private sealed record Entry(ProtectEvent Event, DateTime Expires, bool PredatesFeed);

    private readonly Dictionary<string, Entry> _entries = new();
    /// <summary>
    /// Ended events; the controller keeps sending updates for them, which must
    /// not bring them back once their entry is gone.
    /// </summary>
    private readonly RecentIds _finished = new(256);

    /// <summary>
    /// When the feed was started. Reconnects don't move it: what begins while
    /// the connection is down is still news afterwards.
    /// </summary>
    public DateTime FeedStart { get; set; } = DateTime.MinValue;

    /// <summary>Null when the message says nothing new about a camera.</summary>
    public CameraDetection? Apply(ProtectEvent e, DateTime now)
    {
        Prune(now);
        var known = _entries.GetValueOrDefault(e.Id);
        if (known == null)
        {
            if (_finished.Contains(e.Id)) return null;
            if (e.Ended)
            {
                // An update for an event already forgotten has nothing left to end.
                if (e.Type == null || e.CameraId == null) return null;
                if (!e.IsAnnouncement && e.EndedAt is { } end && now - end > OldNews)
                {
                    _finished.Add(e.Id);
                    return null;
                }
            }
        }
        var merged = known == null ? e : e.MergedOnto(known.Event);
        var isRing = merged.Type == "ring";
        var expires = known?.Expires ?? now + MaximumDuration;
        if (isRing)
        {
            if (known?.Event.Type != "ring") expires = now + RingLinger;
        }
        else if (e.Ended)
        {
            if (known?.Event.Ended != true) expires = now + Linger;
        }
        else if (!merged.Ended)
        {
            // Still going on: any sign of life restarts the clock.
            expires = now + MaximumDuration;
        }
        var predates = known?.PredatesFeed ?? (!e.IsAnnouncement && e.StartedAt is { } start && start < FeedStart);
        _entries[e.Id] = new Entry(merged, expires, predates);
        // A ring has no span, so one without an end is over as well.
        if (merged.Ended || isRing) _finished.Add(e.Id);

        if (merged.CameraId is not { } camera || merged.Kind == null) return null;
        var phase = merged.Ended ? DetectionPhase.Ended : known == null ? DetectionPhase.Started : DetectionPhase.Updated;
        return new CameraDetection(e.Id, camera, merged.Kinds, phase) { StartedAt = merged.StartedAt, PredatesFeed = predates };
    }

    /// <summary>Active cameras with their most urgent reason.</summary>
    public Dictionary<string, ActivityKind> Active(DateTime now)
    {
        var result = new Dictionary<string, ActivityKind>();
        foreach (var entry in _entries.Values)
            if (entry.Expires > now && entry.Event is { CameraId: { } camera, Kind: { } kind })
                result.MergeMostUrgent(camera, kind);
        return result;
    }

    /// <summary>When <see cref="Active"/> next changes by itself.</summary>
    public DateTime? NextExpiry(DateTime now)
    {
        var pending = _entries.Values.Where(e => e.Expires > now).Select(e => e.Expires).ToList();
        return pending.Count == 0 ? null : pending.Min();
    }

    public void Prune(DateTime now)
    {
        foreach (var id in _entries.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList()) _entries.Remove(id);
    }

    /// <summary>Forgets what is going on, but not which events are over.</summary>
    public void Clear() => _entries.Clear();
}

public static class ActivityMaps
{
    /// <summary>Records <paramref name="kind"/> unless the camera already has a more urgent one.</summary>
    public static void MergeMostUrgent(this Dictionary<string, ActivityKind> map, string cameraId, ActivityKind kind)
    {
        if (!map.TryGetValue(cameraId, out var before) || kind < before) map[cameraId] = kind;
    }

    public static bool SameAs(this IReadOnlyDictionary<string, ActivityKind> a, IReadOnlyDictionary<string, ActivityKind> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var kind) && kind == p.Value);
}
