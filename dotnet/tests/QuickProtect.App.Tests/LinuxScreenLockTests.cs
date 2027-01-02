using System.Runtime.Versioning;
using QuickProtect.App.Platform;
using Tmds.DBus.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace QuickProtect.App.Tests;

/// <summary>
/// <see cref="LinuxScreenLock"/> against a fake systemd-logind on a private bus.
/// Skipped off Linux and without <c>dbus-daemon</c>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxScreenLockTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task It_follows_the_sessions_hint()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (PrivateBus.FindDaemon() is not { } daemon)
        {
            output.WriteLine("Skipped: dbus-daemon is not installed.");
            return;
        }
        using var bus = await PrivateBus.StartAsync(daemon);
        using var conn = new DBusConnection(bus.Address);
        await conn.ConnectAsync().AsTask().WaitAsync(Timeout);
        var logind = new FakeLogind { Locked = true };
        conn.AddMethodHandler(logind);
        await conn.RequestNameAsync("org.freedesktop.login1").WaitAsync(Timeout);

        using var screen = new LinuxScreenLock(bus.Address);
        await screen.Started.WaitAsync(Timeout);
        Assert.True(screen.IsLocked);
        foreach (var locked in new[] { false, true })
        {
            logind.Locked = locked;
            using (var w = conn.GetMessageWriter())
            {
                w.WriteSignalHeader(path: FakeLogind.Session, @interface: "org.freedesktop.DBus.Properties",
                    member: "PropertiesChanged", signature: "s");
                w.WriteString("org.freedesktop.login1.Session");
                Assert.True(conn.TrySendMessage(w.CreateMessage()));
            }
            for (var i = 0; i < 500 && screen.IsLocked != locked; i++) await Task.Delay(20);
            Assert.Equal(locked, screen.IsLocked);
        }
    }

    [Fact]
    public async Task Without_logind_nothing_is_locked()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var none = new LinuxScreenLock(null);
        Assert.False(none.IsLocked);
        if (PrivateBus.FindDaemon() is not { } daemon) return;
        using var bus = await PrivateBus.StartAsync(daemon);
        using var screen = new LinuxScreenLock(bus.Address);
        await screen.Started.WaitAsync(Timeout);
        Assert.False(screen.IsLocked);
    }

    private sealed class FakeLogind : IPathMethodHandler
    {
        public const string Session = "/org/freedesktop/login1/session/_31";
        public volatile bool Locked;
        public string Path => "/org/freedesktop/login1";
        public bool HandlesChildPaths => true;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.MemberAsString == "GetSession")
            {
                using var w = context.CreateReplyWriter("o");
                w.WriteObjectPath(Session);
                context.Reply(w.CreateMessage());
            }
            else if (context.Request.MemberAsString == "Get" && context.Request.PathAsString == Session)
            {
                using var w = context.CreateReplyWriter("v");
                w.WriteVariantBool(Locked);
                context.Reply(w.CreateMessage());
            }
            else context.ReplyUnknownMethodError();
            return default;
        }
    }
}
