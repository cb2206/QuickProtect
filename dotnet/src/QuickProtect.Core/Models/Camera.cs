using System.Text.Json;
using System.Text.Json.Serialization;
using QuickProtect.Core.Services;

namespace QuickProtect.Core.Models;

/// <summary>
/// A UniFi Protect camera. Decoded leniently from both the Integration API
/// (<c>{ data: [...] }</c>, id/name/state/hasPackageCamera) and the classic API
/// (plain array with <c>featureFlags</c>). Mirrors <c>Camera</c> in the macOS app.
/// </summary>
[JsonConverter(typeof(CameraJsonConverter))]
public sealed class Camera
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string State { get; init; } = "UNKNOWN";
    public IReadOnlyList<Channel> Channels { get; init; } = Array.Empty<Channel>();

    /// <summary>
    /// Id of the <c>ControllerSite</c> this camera was fetched from, stamped by
    /// the site's <c>ProtectService</c>. Camera ids are controller-generated
    /// object ids, unique across consoles, so layouts, pins and per-camera
    /// preferences keep keying on <see cref="Id"/> alone.
    /// </summary>
    public string SiteId { get; set; } = "";

    /// <summary>True if the camera supports physical pan/tilt/zoom (classic-API enrichment).</summary>
    public bool IsPtz { get; set; }

    /// <summary>True if the camera has an optical zoom lens.</summary>
    public bool CanZoom { get; set; }

    /// <summary>Secondary lens (e.g. doorbell package camera), or null for single-lens cameras.</summary>
    public SecondaryLens? Secondary { get; init; }

    /// <summary>
    /// Object types this camera can detect (<c>person</c>, <c>vehicle</c>, …), from the
    /// Integration API's feature flags. Null when the payload didn't say.
    /// </summary>
    public IReadOnlyList<string>? DetectableObjects { get; init; }

    /// <summary>True if the camera can classify sounds (smoke alarm, speech, …).</summary>
    public bool DetectsSound { get; init; }

    /// <summary>
    /// The detection types worth offering for this camera, most urgent first;
    /// everything while its capabilities are unknown. The Integration API has no
    /// doorbell flag, but only doorbells detect packages or have a package lens;
    /// others are recognised by their first ring (<paramref name="hasRung"/>).
    /// </summary>
    public IReadOnlyList<ActivityKind> SupportedActivity(bool hasRung = false)
    {
        if (DetectableObjects == null) return ActivityKinds.All;
        var supported = DetectableObjects.Select(ActivityKinds.ForObjectType).OfType<ActivityKind>().ToHashSet();
        supported.Add(ActivityKind.Motion);
        if (DetectsSound) supported.Add(ActivityKind.Sound);
        if (hasRung || Secondary != null || supported.Contains(ActivityKind.Package)) supported.Add(ActivityKind.Ring);
        return supported.Order().ToList();
    }

    /// <summary>The same detections are on offer for both.</summary>
    public bool DetectsSameAs(Camera other)
        => DetectsSound == other.DetectsSound && Secondary == other.Secondary
           && (DetectableObjects == null) == (other.DetectableObjects == null)
           && (DetectableObjects ?? Array.Empty<string>()).SequenceEqual(other.DetectableObjects ?? Array.Empty<string>());

    public bool IsOnline => State == "CONNECTED";

    /// <summary>Prefer the first enabled channel; fall back to any channel that has an alias.</summary>
    public string? PrimaryRtspAlias =>
        Channels.FirstOrDefault(c => c.IsRtspEnabled && c.RtspAlias != null)?.RtspAlias
        ?? Channels.FirstOrDefault(c => c.RtspAlias != null)?.RtspAlias;

    public sealed record SecondaryLens(string Quality, string Label);

    public sealed record Channel(int Id, string Name, string? RtspAlias, bool IsRtspEnabled);
}

/// <summary>
/// Lenient converter handling both API shapes, equivalent to the macOS app's
/// hand-written <c>Codable</c> conformance. Tolerates missing fields rather than throwing.
/// </summary>
public sealed class CameraJsonConverter : JsonConverter<Camera>
{
    public override Camera Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;

        var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
        var state = root.TryGetProperty("state", out var stateEl) ? stateEl.GetString() ?? "UNKNOWN" : "UNKNOWN";

        var channels = new List<Camera.Channel>();
        if (root.TryGetProperty("channels", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in chEl.EnumerateArray())
            {
                var alias = c.TryGetProperty("rtspAlias", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString() : null;
                var chId = c.TryGetProperty("id", out var ci) && ci.TryGetInt32(out var civ) ? civ : 0;
                var chName = c.TryGetProperty("name", out var cn) ? cn.GetString() ?? "" : "";
                // field is isRtspEnabled in classic API; treat missing as "usable if it has an alias"
                var enabled = c.TryGetProperty("isRtspEnabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? en.GetBoolean() : alias != null;
                channels.Add(new Camera.Channel(chId, chName, alias, enabled));
            }
        }

        bool isPtz = false, canZoom = false, detectsSound = false;
        IReadOnlyList<string>? detectable = null;
        if (root.TryGetProperty("featureFlags", out var ff) && ff.ValueKind == JsonValueKind.Object)
        {
            var flagPtz = ff.TryGetProperty("isPtz", out var p) && p.ValueKind == JsonValueKind.True;
            var canOptical = ff.TryGetProperty("canOpticalZoom", out var co) && co.ValueKind == JsonValueKind.True;
            double zoomRatio = 1;
            // Protect lists empty zoom steps for lenses it can't move, and still
            // reports a placeholder ratio for them: 22 for third-party (ONVIF)
            // cameras and 3 for some fixed UniFi ones.
            var zoomStepsAreEmpty = false;
            if (ff.TryGetProperty("zoom", out var z) && z.ValueKind == JsonValueKind.Object)
            {
                if (z.TryGetProperty("ratio", out var r) && r.ValueKind == JsonValueKind.Number
                    && r.TryGetDouble(out var rv))
                    zoomRatio = rv;
                zoomStepsAreEmpty = z.TryGetProperty("steps", out var steps)
                    && steps.ValueKind == JsonValueKind.Object
                    && !(steps.TryGetProperty("max", out var max) && max.ValueKind == JsonValueKind.Number);
            }
            var hasOpticalZoom = canOptical || (zoomRatio > 1 && (flagPtz || !zoomStepsAreEmpty));
            isPtz = flagPtz || hasOpticalZoom;
            canZoom = hasOpticalZoom;
            detectable = Strings(ff, "smartDetectTypes");
            detectsSound = Strings(ff, "smartDetectAudioTypes") is { Count: > 0 };
        }

        Camera.SecondaryLens? secondary = null;
        if (root.TryGetProperty("hasPackageCamera", out var pkg) && pkg.ValueKind == JsonValueKind.True)
            secondary = new Camera.SecondaryLens("package", "Package Camera");

        return new Camera
        {
            Id = id,
            Name = name,
            State = state,
            Channels = channels,
            IsPtz = isPtz,
            CanZoom = canZoom,
            Secondary = secondary,
            DetectableObjects = detectable,
            DetectsSound = detectsSound
        };
    }

    /// <summary>The texts of an array; null when there is none.</summary>
    private static IReadOnlyList<string>? Strings(JsonElement item, string name)
        => item.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : null;

    public override void Write(Utf8JsonWriter writer, Camera value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("id", value.Id);
        writer.WriteString("name", value.Name);
        writer.WriteString("state", value.State);
        writer.WriteBoolean("hasPackageCamera", value.Secondary?.Quality == "package");
        writer.WriteEndObject();
    }
}
