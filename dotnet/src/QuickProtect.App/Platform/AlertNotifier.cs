using System.Globalization;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Platform;

/// <summary>Whether notifications can appear on this desktop.</summary>
public enum NotificationAccess
{
    Unknown,
    Allowed,
    /// <summary>Switched off in the system's settings.</summary>
    TurnedOff,
    /// <summary>Nothing here shows notifications.</summary>
    Unavailable
}

/// <summary>One alert as a system notification.</summary>
/// <param name="Jpeg">A still image; null leaves the notification with text only.</param>
public sealed record AlertNotice(string EventId, string CameraId, string Title, string? Body, DateTime StartedAt, bool Sound, byte[]? Jpeg);

/// <summary>Posts alerts as system notifications and reports what the user does with them.</summary>
public interface IAlertNotifier : IDisposable
{
    NotificationAccess Access { get; }

    /// <summary><see cref="Access"/> changed; raised on any thread.</summary>
    event Action? AccessChanged;

    /// <summary>A notification or its button was clicked; raised on any thread.</summary>
    event Action<AlertLink>? Clicked;

    /// <summary>Looks again: the user can change it in the system's settings at any time.</summary>
    Task RefreshAccessAsync();

    /// <summary>No camera uses notifications (any more): nothing stays behind for them.</summary>
    Task ForgetAsync();

    /// <summary>Never throws: what goes wrong is logged, and <see cref="Access"/> follows.</summary>
    Task PostAsync(AlertNotice notice);

    /// <summary>The system has a page where notifications are switched on.</summary>
    bool HasSystemSettings { get; }

    void OpenSystemSettings();
}

internal static class AlertNotifierFactory
{
    /// <summary>Call on the UI thread.</summary>
    public static IAlertNotifier Create()
    {
        // The oldest Windows the Store package takes as well.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            return new WindowsNotifications(WindowsAlertIdentity.Current(), ApertureIcon.Png(256), Log.Line);
        if (OperatingSystem.IsLinux()) return new LinuxNotifications(Log.Line);
        return new NoNotifications();
    }

    private sealed class NoNotifications : IAlertNotifier
    {
        public NotificationAccess Access => NotificationAccess.Unavailable;
        public event Action? AccessChanged { add { } remove { } }
        public event Action<AlertLink>? Clicked { add { } remove { } }
        public Task RefreshAccessAsync() => Task.CompletedTask;
        public Task ForgetAsync() => Task.CompletedTask;
        public Task PostAsync(AlertNotice notice) => Task.CompletedTask;
        public bool HasSystemSettings => false;
        public void OpenSystemSettings() { }
        public void Dispose() { }
    }
}

/// <summary>
/// Where clicking an alert leads. On Windows it travels as a URI of the app's
/// own scheme, which anything on the computer can send: it only ever names a
/// camera and a time, and the camera has to be one of the user's.
/// </summary>
public sealed record AlertLink(string CameraId, DateTime StartedAt, bool OpensRecording)
{
    private const string CameraAction = "camera";
    private const string RecordingAction = "recording";
    private const int LongestUri = 512;

    public string ToUri(string scheme)
        => string.Create(CultureInfo.InvariantCulture,
            $"{scheme}:{(OpensRecording ? RecordingAction : CameraAction)}?id={Uri.EscapeDataString(CameraId)}&at={new DateTimeOffset(StartedAt.ToUniversalTime()).ToUnixTimeMilliseconds()}");

    /// <summary>A command line that starts with one of these links, well-formed or not.</summary>
    public static bool IsIn(string? argument, params string[] schemes)
        => argument != null && schemes.Any(s => argument.StartsWith(s + ":", StringComparison.OrdinalIgnoreCase));

    /// <summary>Null for anything but what <see cref="ToUri"/> writes, in one of <paramref name="schemes"/>.</summary>
    public static AlertLink? Parse(string? uri, params string[] schemes)
    {
        if (uri is not { Length: > 0 and <= LongestUri }) return null;
        var scheme = schemes.FirstOrDefault(s => uri.StartsWith(s + ":", StringComparison.OrdinalIgnoreCase));
        if (scheme == null) return null;
        // Windows may put slashes behind the colon.
        var parts = uri[(scheme.Length + 1)..].TrimStart('/').Split('?');
        if (parts.Length != 2) return null;
        var action = parts[0].TrimEnd('/');
        if (action is not (CameraAction or RecordingAction)) return null;
        string? id = null;
        DateTime? at = null;
        foreach (var field in parts[1].Split('&'))
        {
            if (field.StartsWith("id=", StringComparison.Ordinal)) id = Uri.UnescapeDataString(field[3..]);
            else if (field.StartsWith("at=", StringComparison.Ordinal)
                     && long.TryParse(field[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                     && ms <= LatestMs) at = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        }
        if (at is not { } startedAt || id is not { Length: > 0 and <= 128 } || id.Any(char.IsControl)) return null;
        return new AlertLink(id, startedAt, action == RecordingAction);
    }

    /// <summary>The year 2100.</summary>
    private const long LatestMs = 4_102_444_800_000;
}
