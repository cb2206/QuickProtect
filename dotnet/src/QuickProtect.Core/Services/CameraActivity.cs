using System.Text.Json;

namespace QuickProtect.Core.Services;

/// <summary>Why a camera is highlighted, most urgent first.</summary>
public enum ActivityKind { Ring, Person, Vehicle, Animal, Package, Motion }

/// <summary>
/// One message of the Integration API's event feed (<c>/v1/subscribe/events</c>):
/// <c>{"type": "add"|"update", "item": {…}}</c>. Updates may carry only the
/// fields that changed, so all but the id are optional.
/// </summary>
public sealed record ProtectEvent(string Id, string? Type = null, string? CameraId = null, bool Ended = false)
{
    public IReadOnlyList<string> Detected { get; init; } = Array.Empty<string>();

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
                    : Array.Empty<string>()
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

    /// <summary>
    /// The highlight this event asks for; null for the many event types that
    /// aren't something happening in front of a camera.
    /// </summary>
    public ActivityKind? Kind => Type switch
    {
        "ring" => ActivityKind.Ring,
        "motion" => ActivityKind.Motion,
        "smartDetectZone" or "smartDetectLine" or "smartDetectLoiterZone"
            => Detected.Select(Detection).Append(ActivityKind.Motion).Min(),
        _ => null
    };

    private static ActivityKind Detection(string type) => type switch
    {
        "person" or "face" => ActivityKind.Person,
        "vehicle" or "licensePlate" => ActivityKind.Vehicle,
        "animal" => ActivityKind.Animal,
        "package" => ActivityKind.Package,
        _ => ActivityKind.Motion
    };
}

/// <summary>
/// Turns the event feed into "which cameras are active right now". Time is
/// passed in, so the rules are tested without waiting. Not thread-safe.
/// </summary>
public sealed class ActivityTracker
{
    /// <summary>How long a highlight outlives its event; a passing car is over before anyone looks up.</summary>
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(5);
    /// <summary>A ring is a moment, not a span: it ends as soon as it starts.</summary>
    public static readonly TimeSpan RingLinger = TimeSpan.FromSeconds(20);
    /// <summary>An event whose end never arrives (feed dropped) stops counting.</summary>
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(120);

    private sealed class Entry
    {
        public string? CameraId;
        public ActivityKind? Kind;
        public bool Ended;
        public DateTime Expires;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    public void Apply(ProtectEvent e, DateTime now)
    {
        Prune(now);
        var known = _entries.TryGetValue(e.Id, out var entry);
        // An update for an event already forgotten has nothing left to end.
        if (!known && e.Ended && (e.Type == null || e.CameraId == null)) return;
        entry ??= new Entry { Expires = now + MaximumDuration };
        entry.CameraId = e.CameraId ?? entry.CameraId;
        // A more specific detection wins; an update without a type keeps the kind.
        if (e.Kind is { } kind) entry.Kind = entry.Kind is { } before && before < kind ? before : kind;
        if (entry.Kind == ActivityKind.Ring)
        {
            if (!known) entry.Expires = now + RingLinger;
        }
        else if (e.Ended)
        {
            if (!entry.Ended) entry.Expires = now + Linger;
        }
        else if (!entry.Ended)
        {
            // Still going on: any sign of life restarts the clock.
            entry.Expires = now + MaximumDuration;
        }
        entry.Ended |= e.Ended;
        _entries[e.Id] = entry;
    }

    /// <summary>Active cameras with their most urgent reason.</summary>
    public Dictionary<string, ActivityKind> Active(DateTime now)
    {
        var result = new Dictionary<string, ActivityKind>();
        foreach (var entry in _entries.Values)
            if (entry.Expires > now && entry is { CameraId: { } camera, Kind: { } kind })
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
