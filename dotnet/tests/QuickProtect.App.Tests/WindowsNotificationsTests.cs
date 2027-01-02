using System.Runtime.Versioning;
using System.Xml.Linq;
using Microsoft.Win32;
using QuickProtect.App.Platform;
using Xunit;
using Xunit.Abstractions;

namespace QuickProtect.App.Tests;

/// <summary>
/// Alerts as Windows notifications. What they say and the kept images are
/// checked everywhere; the registration and a real notification only on
/// Windows, where CI is the one place that proves them.
/// </summary>
public sealed class WindowsNotificationsTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

#pragma warning disable CA1416 // only the parts that run everywhere
    private static XElement Toast(AlertNotice notice, string? image = null)
        => XElement.Parse(WindowsNotifications.ToastXml(notice, "qp", image));

    [Fact]
    public void A_notification_carries_its_text_image_and_both_links()
    {
        var toast = Toast(new AlertNotice("e1", "cam1", "Person detected · Tom & <Jerry>", "Home", Start, true, null), "file:///C:/a%20b.jpg");
        var binding = toast.Element("visual")!.Element("binding")!;
        Assert.Equal("ToastGeneric", (string)binding.Attribute("template")!);
        Assert.Equal(new[] { "Person detected · Tom & <Jerry>", "Home" }, binding.Elements("text").Select(t => t.Value));
        Assert.Equal("file:///C:/a%20b.jpg", (string)binding.Element("image")!.Attribute("src")!);

        Assert.Equal("protocol", (string)toast.Attribute("activationType")!);
        Assert.Equal(new AlertLink("cam1", Start, false), AlertLink.Parse((string)toast.Attribute("launch")!, "qp"));
        var button = Assert.Single(toast.Element("actions")!.Elements("action"));
        Assert.Equal("protocol", (string)button.Attribute("activationType")!);
        Assert.Equal(new AlertLink("cam1", Start, true), AlertLink.Parse((string)button.Attribute("arguments")!, "qp"));
        Assert.Null(toast.Element("audio")!.Attribute("silent"));
    }

    [Fact]
    public void Without_sound_site_or_image_it_has_none()
    {
        var toast = Toast(new AlertNotice("e1", "cam1", "Ring\u0001 · \uFFFEDoor", null, Start, false, null));
        var binding = toast.Element("visual")!.Element("binding")!;
        Assert.Equal("Ring · Door", Assert.Single(binding.Elements("text")).Value); // XML can't hold the rest
        Assert.Empty(binding.Elements("image"));
        Assert.Equal("true", (string)toast.Element("audio")!.Attribute("silent")!);
    }

    /// <summary>Windows allows 64 characters, and the image is a file of that name.</summary>
    [Fact]
    public void A_tag_is_short_and_safe_whatever_the_console_sends()
    {
        var tag = WindowsNotifications.Tag("../..\\" + new string('x', 500));
        Assert.Matches("^[0-9A-F]{16}$", tag);
        Assert.NotEqual(tag, WindowsNotifications.Tag("another"));
    }

    [Fact]
    public void Only_recent_images_are_kept()
    {
        var folder = Directory.CreateTempSubdirectory("qp-test-").FullName;
        try
        {
            var now = new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc);
            void Clean(DateTime at, double? days = 3)
                => WindowsNotifications.RemoveImages(folder, at, days is { } d ? TimeSpan.FromDays(d) : null, output.WriteLine);
            void Save(string name, TimeSpan age)
            {
                var path = Path.Combine(folder, name);
                File.WriteAllText(path, "");
                File.SetLastWriteTimeUtc(path, now - age);
            }
            for (var i = 0; i < 120; i++) Save($"{i:000}.jpg", TimeSpan.FromMinutes(i));
            Save("icon.png", TimeSpan.FromDays(30));
            Clean(now);
            Assert.Equal(99, Directory.GetFiles(folder, "*.jpg").Length); // and the new one makes 100
            Assert.True(File.Exists(Path.Combine(folder, "000.jpg")));
            Clean(now.AddDays(3).AddMinutes(-9.5));
            Assert.Equal(10, Directory.GetFiles(folder, "*.jpg").Length);
            // Windows doesn't delete a file in use; that one stops nothing else.
            using (File.Open(Path.Combine(folder, "000.jpg"), FileMode.Open, FileAccess.Read, FileShare.None)) Clean(now, days: null);
            Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, Directory.GetFiles(folder, "*.jpg").Length);
            Assert.True(File.Exists(Path.Combine(folder, "icon.png")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
#pragma warning restore CA1416

    /// <summary>
    /// The whole way on a real Windows, under an identity of the test's own. Only
    /// in CI: it writes to the registry and puts notifications on the desktop.
    /// </summary>
    [Fact]
    public async Task Windows_takes_a_notification_from_the_registered_app()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        if (Environment.GetEnvironmentVariable("CI") == null)
        {
            output.WriteLine("Skipped: runs in CI only (set CI=true to run it here).");
            return;
        }
        await OnWindows();
    }

    [SupportedOSPlatform("windows10.0.17763")]
    private async Task OnWindows()
    {
        var folder = Directory.CreateTempSubdirectory("qp-test-").FullName;
        var id = $"QuickProtect.Test.{Guid.NewGuid():N}";
        var identity = WindowsAlertIdentity.Unpackaged(id, "quickprotect-test-alert", folder);
        try
        {
            using var notifications = new WindowsNotifications(identity, [1, 2, 3], output.WriteLine);
            await notifications.RefreshAccessAsync();
            output.WriteLine($"access: {notifications.Access}");
            using (var app = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\" + id))
                Assert.Equal("QuickProtect", app?.GetValue("DisplayName"));
            using (var command = Registry.CurrentUser.OpenSubKey(@"Software\Classes\quickprotect-test-alert\shell\open\command"))
                Assert.Equal($"\"{Environment.ProcessPath}\" \"%1\"", command?.GetValue(""));
            Assert.Equal(NotificationAccess.Allowed, notifications.Access);

            await notifications.PostAsync(new AlertNotice("e1", "cam1", "Test · QuickProtect", "Test", Start, false, [1, 2, 3]));
            await notifications.PostAsync(new AlertNotice("e1", "cam1", "Test · QuickProtect", "Test", Start, false, null)); // replaces it
            await notifications.PostAsync(new AlertNotice("e2", "cam1", "Test · QuickProtect", null, Start, false, null));
            var count = 0;
            for (var i = 0; i < 100 && (count = WindowsToasts.CountInHistory(id)) < 2; i++) await Task.Delay(100);
            Assert.Equal(2, count);

            await notifications.PostAsync(new AlertNotice("e3", "cam1", "Test · QuickProtect", null, Start, false, [1, 2, 3]));
            Assert.Equal(2, Directory.GetFiles(folder, "*.jpg").Length); // its own and the first one's
            await notifications.ForgetAsync();
            Assert.Empty(Directory.GetFiles(folder, "*.jpg"));
        }
        finally
        {
            identity.Unregister();
            Directory.Delete(folder, recursive: true);
        }
        Assert.Null(Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\" + id));
    }
}
