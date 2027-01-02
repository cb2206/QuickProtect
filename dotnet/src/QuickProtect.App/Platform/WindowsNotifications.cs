using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Platform;

/// <summary>
/// Who the app is to Windows' notifications. The Store package has an identity
/// of its own. The installed app and a copied folder have none and register one
/// for the user, the first time alerts need it; the uninstaller removes it
/// (<c>installer/QuickProtect.iss</c>).
/// </summary>
/// <param name="AppId">Null for the Store package.</param>
/// <param name="Scheme">The URI scheme a click is sent to. Each package has its own,
/// so with both installed a click doesn't ask which one to open.</param>
/// <param name="Files">Folder for the icon and the still images.</param>
/// <param name="ImageSource">What a notification calls that folder.</param>
internal sealed record WindowsAlertIdentity(string? AppId, string Scheme, string Files, Func<string, string> ImageSource)
{
    public const string InstalledScheme = "quickprotect-alert";
    /// <summary>Declared in <c>installer/msix/AppxManifest.xml</c>.</summary>
    public const string StoreScheme = "quickprotect-store-alert";

    [SupportedOSPlatform("windows")]
    public static WindowsAlertIdentity Current()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (AppDistribution.IsWindowsPackaged && PackageFamilyName() is { } family)
        {
            // Not LocalApplicationData itself: a package's files there are kept
            // somewhere else, where Windows' notifications don't look.
            return new WindowsAlertIdentity(null, StoreScheme,
                Path.Combine(local, "Packages", family, "LocalState", "alerts"),
                file => "ms-appdata:///local/alerts/" + Path.GetFileName(file));
        }
        return Unpackaged("QuickProtect.Alerts", InstalledScheme, Path.Combine(local, AppPaths.AppFolderName, "alerts"));
    }

    internal static WindowsAlertIdentity Unpackaged(string appId, string scheme, string files)
        => new(appId, scheme, files, file => new Uri(file).AbsoluteUri);

    /// <summary>
    /// Names nothing that exists. Windows only keeps a notification in its
    /// notification center when the app id has an activator, even though the
    /// clicks here go through the URI scheme.
    /// </summary>
    private const string StubActivator = "{6E0F5C0B-3F5B-4B1E-9E0A-2D0B6A7C41D3}";

    private string AppKey => @"Software\Classes\AppUserModelId\" + AppId;
    private string SchemeKey => @"Software\Classes\" + Scheme;

    /// <summary>Writes what Windows needs to know; again on every start, as the app may have moved.</summary>
    [SupportedOSPlatform("windows")]
    public void Register(string exe, byte[] icon)
    {
        if (AppId == null) return;
        Directory.CreateDirectory(Files);
        var iconFile = Path.Combine(Files, "icon.png");
        if (!File.Exists(iconFile) || new FileInfo(iconFile).Length != icon.Length) File.WriteAllBytes(iconFile, icon);
        using (var app = Registry.CurrentUser.CreateSubKey(AppKey))
        {
            app.SetValue("DisplayName", "QuickProtect", RegistryValueKind.ExpandString);
            app.SetValue("IconUri", iconFile, RegistryValueKind.ExpandString);
            app.SetValue("CustomActivator", StubActivator);
        }
        using (var scheme = Registry.CurrentUser.CreateSubKey(SchemeKey))
        {
            scheme.SetValue("", "URL:QuickProtect alert");
            scheme.SetValue("URL Protocol", "");
        }
        using var command = Registry.CurrentUser.CreateSubKey(SchemeKey + @"\shell\open\command");
        command.SetValue("", $"\"{exe}\" \"%1\"");
    }

    [SupportedOSPlatform("windows")]
    internal void Unregister()
    {
        if (AppId == null) return;
        Registry.CurrentUser.DeleteSubKeyTree(AppKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(SchemeKey, throwOnMissingSubKey: false);
    }

    [SupportedOSPlatform("windows")]
    private static string? PackageFamilyName()
    {
        var length = 0;
        _ = GetCurrentPackageFamilyName(ref length, null);
        if (length <= 1) return null;
        var name = new char[length];
        return GetCurrentPackageFamilyName(ref length, name) == 0 ? new string(name, 0, length - 1) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref int length, char[]? name);
}

/// <summary>
/// Alerts as Windows notifications ("toasts"). A click opens a URI of the app's
/// own scheme: Windows starts the app with it, and that copy hands it to the
/// running one (<see cref="AlertLinkChannel"/>). So a click also works when the
/// app isn't running.
/// </summary>
[SupportedOSPlatform("windows10.0.17763")]
internal sealed class WindowsNotifications : IAlertNotifier
{
    private const string Group = "alerts";

    private readonly WindowsAlertIdentity _identity;
    private readonly byte[] _icon;
    private readonly Action<string> _log;
    private readonly object _registering = new();
    private bool _registered;
    private readonly object _images = new();
    private readonly Timer _cleaning;
    private bool _keepsImages;

    public WindowsNotifications(WindowsAlertIdentity identity, byte[] icon, Action<string> log)
    {
        _identity = identity;
        _icon = icon;
        _log = log;
        _cleaning = new Timer(_ => CleanImages());
    }

    public NotificationAccess Access { get; private set; }
    public event Action? AccessChanged;
    /// <summary>Clicks arrive as a start of the app instead; see <c>App</c>.</summary>
    public event Action<AlertLink>? Clicked { add { } remove { } }

    public bool HasSystemSettings => true;

    public void OpenSystemSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log($"[Alerts] can't open Windows' settings: {e.Message}");
        }
    }

    public Task RefreshAccessAsync()
    {
        lock (_images) _keepsImages = true;
        // The images' time also runs out while no new alert comes.
        _cleaning.Change(TimeSpan.Zero, CleaningInterval);
        return Task.Run(RefreshAccess);
    }

    /// <summary>
    /// The registration stays: clicks on the notifications still in Windows'
    /// notification center need it. The uninstaller removes it.
    /// </summary>
    public Task ForgetAsync()
    {
        lock (_images) _keepsImages = false;
        _cleaning.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return Task.Run(CleanImages);
    }

    private void RefreshAccess()
    {
        NotificationAccess access;
        try
        {
            Register();
            access = WindowsToasts.GetSetting(_identity.AppId) == WindowsToasts.Setting.Enabled
                ? NotificationAccess.Allowed
                : NotificationAccess.TurnedOff;
        }
        catch (Exception e)
        {
            _log($"[Alerts] Windows has no notifications here: {e.Message}");
            access = NotificationAccess.Unavailable;
        }
        if (Access == access) return;
        Access = access;
        AccessChanged?.Invoke();
    }

    private void Register()
    {
        lock (_registering)
        {
            if (_registered) return;
            if (Environment.ProcessPath is { } exe) _identity.Register(exe, _icon);
            _registered = true;
        }
    }

    public Task PostAsync(AlertNotice notice) => Task.Run(() =>
    {
        RefreshAccess();
        if (Access != NotificationAccess.Allowed)
        {
            _log($"[Alerts] not shown: notifications are {Access}");
            return;
        }
        try
        {
            var tag = Tag(notice.EventId);
            var image = notice.Jpeg is { } jpeg ? SaveImage(tag, jpeg) : null;
            WindowsToasts.Show(_identity.AppId, ToastXml(notice, _identity.Scheme, image == null ? null : _identity.ImageSource(image)), tag, Group);
        }
        catch (Exception e)
        {
            _log($"[Alerts] notification refused: {e.Message}");
        }
    });

    /// <summary>Short and safe as a file name, whatever the console calls its events.</summary>
    internal static string Tag(string eventId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(eventId)), 0, 8);

    internal static string ToastXml(AlertNotice notice, string scheme, string? imageSource)
    {
        var link = new AlertLink(notice.CameraId, notice.StartedAt, OpensRecording: false);
        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"), new XElement("text", Printable(notice.Title)));
        if (notice.Body is { } body) binding.Add(new XElement("text", Printable(body)));
        if (imageSource != null) binding.Add(new XElement("image", new XAttribute("src", imageSource)));
        return new XElement("toast",
            new XAttribute("activationType", "protocol"),
            new XAttribute("launch", link.ToUri(scheme)),
            new XElement("visual", binding),
            new XElement("actions", new XElement("action",
                new XAttribute("content", Localization.Loc.Get("Open Recording")),
                new XAttribute("activationType", "protocol"),
                new XAttribute("arguments", (link with { OpensRecording = true }).ToUri(scheme)))),
            new XElement("audio", notice.Sound
                ? new XAttribute("src", "ms-winsoundevent:Notification.Default")
                : new XAttribute("silent", "true"))).ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>XML has no way to write some characters, and a camera's name may hold one.</summary>
    private static string Printable(string text)
        => string.Concat(text.EnumerateRunes().Where(r => !Rune.IsControl(r) && r.Value is not (0xFFFE or 0xFFFF)));

    // MARK: - Still images

    /// <summary>How long Windows keeps a notification, and so the longest its image is needed.</summary>
    private static readonly TimeSpan ImageLifetime = TimeSpan.FromDays(3);
    private const int MostImages = 100;
    private static readonly TimeSpan CleaningInterval = TimeSpan.FromHours(6);

    /// <summary>
    /// Windows reads the image from a file, and again when the notification
    /// center is opened. Null, and the notification without an image, when it can't be saved.
    /// </summary>
    private string? SaveImage(string tag, byte[] jpeg)
    {
        try
        {
            lock (_images)
            {
                // Notifications were switched off a moment ago.
                if (!_keepsImages) return null;
                Directory.CreateDirectory(_identity.Files);
                RemoveImages(_identity.Files, DateTime.UtcNow, ImageLifetime, _log);
                var file = Path.Combine(_identity.Files, tag + ".jpg");
                File.WriteAllBytes(file, jpeg);
                return file;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"[Alerts] still image not attached: {e.Message}");
            return null;
        }
    }

    private void CleanImages()
    {
        try
        {
            lock (_images)
            {
                if (Directory.Exists(_identity.Files))
                    RemoveImages(_identity.Files, DateTime.UtcNow, _keepsImages ? ImageLifetime : null, _log);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"[Alerts] old still images not removed: {e.Message}");
        }
    }

    /// <param name="lifetime">Null removes them all.</param>
    internal static void RemoveImages(string folder, DateTime now, TimeSpan? lifetime, Action<string> log)
    {
        var images = new DirectoryInfo(folder).GetFiles("*.jpg").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        foreach (var (file, index) in images.Select((file, index) => (file, index)))
        {
            if (lifetime is { } kept && index < MostImages - 1 && now - file.LastWriteTimeUtc <= kept) continue;
            try
            {
                file.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // In use, perhaps; the others and the next one still count. Tried again later.
                log($"[Alerts] old still image not removed: {e.Message}");
            }
        }
    }

    public void Dispose() => _cleaning.Dispose();
}
