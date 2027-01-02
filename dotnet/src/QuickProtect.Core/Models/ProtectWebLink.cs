namespace QuickProtect.Core.Models;

/// <summary>
/// A page of the Protect web UI. The one place that knows their paths: they
/// aren't documented by Ubiquiti, and the same path is used below the console's
/// own address and below <c>unifi.ui.com/consoles/&lt;id&gt;/</c>. Turned into a
/// link by <see cref="Services.AppSettings.ProtectUrl"/>. Port of the macOS
/// <c>ProtectWebPage</c>.
/// </summary>
public sealed record ProtectWebPage
{
    /// <summary>Path and query, without a leading slash.</summary>
    public string Path { get; }

    private ProtectWebPage(string path) => Path = path;

    /// <summary>
    /// A camera's recording timeline. It opens on the live picture, with the
    /// detections below it, so it is the page for "this camera" too.
    /// </summary>
    /// <param name="start">Asks for a moment in the past. Not seen working yet: a
    /// page that ignores it shows the live picture.</param>
    public static ProtectWebPage Timeline(string cameraId, DateTimeOffset? start = null)
        => new($"protect/timelapse/{Uri.EscapeDataString(cameraId)}"
               + (start is { } at ? $"?start={at.ToUnixTimeMilliseconds()}" : ""));
}

/// <summary>Where links into the Protect web UI lead (macOS <c>AppSettings.BrowserTarget</c>).</summary>
public enum BrowserTarget
{
    /// <summary>The console's own address.</summary>
    Local,
    /// <summary>unifi.ui.com, for the sites with a console link.</summary>
    UnifiPortal
}

public static class BrowserTargetExtensions
{
    /// <summary>The stored form, the same as on macOS.</summary>
    public static string RawValue(this BrowserTarget target)
        => target == BrowserTarget.UnifiPortal ? "unifiPortal" : "local";

    /// <summary>Anything unknown, such as a newer version's value, is the local address.</summary>
    public static BrowserTarget FromRawValue(string? raw)
        => raw == BrowserTarget.UnifiPortal.RawValue() ? BrowserTarget.UnifiPortal : BrowserTarget.Local;
}

/// <summary>
/// Ubiquiti's cloud portal, which reaches a console by its console ID. Port of
/// the macOS <c>UnifiPortal</c>; both apps must accept the same input.
/// </summary>
public static class UnifiPortal
{
    public const string Host = "unifi.ui.com";

    /// <summary>
    /// The console ID in what the user pasted: a portal link with anything after
    /// the ID, or the bare ID. The ID can carry a <c>:&lt;number&gt;</c> suffix,
    /// which belongs to it. Null for anything else, such as the portal's start
    /// page, a local address or another website.
    /// </summary>
    public static string? ConsoleId(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.IndexOfAny(['?', '#']) is var end and >= 0) text = text[..end];
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) text = text[(scheme + 3)..];
        var parts = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        if (parts[0].Equals(Host, StringComparison.OrdinalIgnoreCase))
        {
            var consoles = Array.FindIndex(parts, p => p.Equals("consoles", StringComparison.OrdinalIgnoreCase));
            return consoles >= 0 && consoles + 1 < parts.Length ? ValidId(parts[consoles + 1]) : null;
        }
        return scheme < 0 && parts.Length == 1 && ValidId(parts[0]) is { } id && LooksLikeBareId(id) ? id : null;
    }

    /// <summary>The portal link to a console.</summary>
    public static string Link(string consoleId) => $"https://{Host}/consoles/{consoleId}";

    /// <summary>
    /// Nothing around a bare ID says what it is, so a host name, an IPv6 address
    /// or a half-typed link must not pass for one: that would open a dead portal
    /// page instead of the local address. Assumes that IDs are long, contain
    /// digits and have at most one <c>:&lt;number&gt;</c> suffix; an ID this turns
    /// away still works as a full link.
    /// </summary>
    private static bool LooksLikeBareId(string id)
        => id.Length >= 16 && id.Any(char.IsAsciiDigit) && id.Count(c => c == ':') <= 1;

    /// <summary>The ID goes into a URL path as it is, so only characters that need no escaping there are accepted.</summary>
    private static string? ValidId(string segment)
    {
        var id = Uri.UnescapeDataString(segment);
        return id.Any(char.IsAsciiLetterOrDigit) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_')
            ? id : null;
    }
}
