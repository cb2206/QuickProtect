using System.Collections.Concurrent;
using System.Runtime.Versioning;
using QuickProtect.App.Platform;
using Tmds.DBus.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace QuickProtect.App.Tests;

/// <summary>
/// <see cref="LinuxNotifications"/> against a fake notification service on a
/// private bus: what it is told, what comes back from a click, and a desktop
/// without one. Linux-only and skipped without <c>dbus-daemon</c>, like
/// <see cref="PortalGlobalHotkeyTests"/>; it never touches the user's session bus.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxNotificationsTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly string[] Full = ["body", "body-markup", "actions", "icon-static"];
    private static readonly DateTime Start = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private static AlertNotice Notice(string camera = "cam1", string? body = "Home & <Garden>", bool sound = true, byte[]? jpeg = null)
        => new("event-" + camera, camera, "Person detected · Front Door", body, Start, sound, jpeg);

    /// <summary>A 2×1 picture, red and blue, as the console's JPEG would arrive (the decoder takes any format).</summary>
    private static readonly byte[] RedBlue = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAIAAAB7QOjdAAAADUlEQVR4nGP4zwAE/wEHAAH/4iOeWQAAAABJRU5ErkJggg==");

    private async Task Run(string[] capabilities, Func<Setup, Task> body)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (PrivateBus.FindDaemon() is not { } daemon)
        {
            output.WriteLine("Skipped: dbus-daemon is not installed.");
            return;
        }
        using var bus = await PrivateBus.StartAsync(daemon);
        using var service = await FakeService.StartAsync(bus.Address, capabilities);
        var setup = new Setup(bus, service);
        using var owned = setup.Notifications;
        await body(setup);
    }

    private sealed class Setup
    {
        private int _sounds;
        public Setup(PrivateBus bus, FakeService service)
        {
            Bus = bus;
            Service = service;
            Notifications = new LinuxNotifications(bus.Address, Logs.Enqueue, () => _sounds++);
            Notifications.Clicked += Clicks.Enqueue;
        }

        public PrivateBus Bus { get; }
        public FakeService Service { get; }
        public LinuxNotifications Notifications { get; }
        // Never wait for it by blocking: the test may be running on the connection's own thread.
        public ConcurrentQueue<AlertLink> Clicks { get; } = new();
        public ConcurrentQueue<string> Logs { get; } = new();
        public int OwnSounds => _sounds;
    }

    [Fact]
    public Task A_notification_says_what_happened_and_offers_both_actions() => Run(Full, async s =>
    {
        await s.Notifications.PostAsync(Notice()).WaitAsync(Timeout);
        Assert.Equal(NotificationAccess.Allowed, s.Notifications.Access);
        var shown = Assert.Single(s.Service.Shown);
        Assert.Equal("QuickProtect", shown.App);
        Assert.Equal("Person detected · Front Door", shown.Title);
        Assert.Equal("Home &amp; &lt;Garden&gt;", shown.Body); // this service reads markup
        Assert.Equal(new[] { "default", "recording" }, shown.Actions.Where((_, i) => i % 2 == 0));
        Assert.All(shown.Actions.Where((_, i) => i % 2 == 1), label => Assert.NotEmpty(label));
        Assert.Equal("quickprotect", shown.Hints["desktop-entry"].GetString());
        Assert.False(shown.Hints.ContainsKey("image-data"));
        Assert.Equal(-1, shown.Expires);
        // It doesn't play sounds, so the app does, and only one of the two may.
        Assert.True(shown.Hints["suppress-sound"].GetBool());
        Assert.Equal(1, s.OwnSounds);
    });

    [Fact]
    public Task It_asks_for_no_more_than_the_desktop_can_do() => Run(["sound"], async s =>
    {
        await s.Notifications.PostAsync(Notice()).WaitAsync(Timeout);
        await s.Notifications.PostAsync(Notice(sound: false)).WaitAsync(Timeout);
        var (loud, silent) = (s.Service.Shown[0], s.Service.Shown[1]);
        Assert.Empty(loud.Actions);
        Assert.Equal("", loud.Body);
        Assert.True(loud.Hints.ContainsKey("sound-name"));
        Assert.False(loud.Hints.ContainsKey("suppress-sound"));
        Assert.True(silent.Hints["suppress-sound"].GetBool());
        Assert.Equal(0, s.OwnSounds);
    });

    [Fact]
    public Task Plain_text_stays_plain_where_no_markup_is_read() => Run(["body"], async s =>
    {
        await s.Notifications.PostAsync(Notice()).WaitAsync(Timeout);
        await s.Notifications.PostAsync(Notice(body: null)).WaitAsync(Timeout);
        Assert.Equal(new[] { "Home & <Garden>", "" }, s.Service.Shown.Select(n => n.Body));
    });

    [Fact]
    public Task The_still_image_goes_along_as_red_green_blue() => Run(Full, async s =>
    {
        // The app's decoder, without a window.
        UiThread.Run(Avalonia.Skia.SkiaPlatform.Initialize);
        await s.Notifications.PostAsync(Notice(jpeg: RedBlue)).WaitAsync(Timeout);
        var image = s.Service.Shown.Single().Hints["image-data"];
        var (width, height, stride) = (image.GetItem(0).GetInt32(), image.GetItem(1).GetInt32(), image.GetItem(2).GetInt32());
        Assert.Equal(width, 2 * height);
        Assert.Equal(width * 3, stride);
        Assert.Equal((false, 8, 3), (image.GetItem(3).GetBool(), image.GetItem(4).GetInt32(), image.GetItem(5).GetInt32()));
        var pixels = image.GetItem(6).GetArray<byte>();
        Assert.Equal(stride * height, pixels.Length);
        Assert.Equal(new byte[] { 255, 0, 0 }, pixels[..3]);
        Assert.Equal(new byte[] { 0, 0, 255 }, pixels[^3..]);
    });

    [Fact]
    public Task A_broken_image_leaves_a_notification_without_one() => Run(Full, async s =>
    {
        UiThread.Run(Avalonia.Skia.SkiaPlatform.Initialize);
        await s.Notifications.PostAsync(Notice(jpeg: [1, 2, 3])).WaitAsync(Timeout);
        Assert.False(s.Service.Shown.Single().Hints.ContainsKey("image-data"));
        Assert.Contains(s.Logs, l => l.Contains("still image not attached"));
    });

    [Fact]
    public Task A_click_names_its_camera_and_a_strangers_is_ignored() => Run(Full, async s =>
    {
        await s.Notifications.PostAsync(Notice("cam1")).WaitAsync(Timeout);
        await s.Notifications.PostAsync(Notice("cam2")).WaitAsync(Timeout);
        s.Service.EmitAction(999, "default"); // another app's notification
        s.Service.EmitAction(1, "something else");
        s.Service.EmitAction(2, "recording");
        s.Service.EmitAction(1, "default");
        s.Service.EmitAction(1, "default"); // kept in the desktop's list and clicked again
        await Until(() => s.Clicks.Count >= 3, "the clicks arrived");
        Assert.Equal(new AlertLink[] { new("cam2", Start, true), new("cam1", Start, false), new("cam1", Start, false) }, s.Clicks);
    });

    /// <summary>A restarted service counts from 1 again, so its numbers mean other notifications now.</summary>
    [Fact]
    public Task Numbers_of_a_service_that_is_gone_are_forgotten() => Run(Full, async s =>
    {
        await s.Notifications.PostAsync(Notice("cam1")).WaitAsync(Timeout);
        var changes = 0;
        s.Notifications.AccessChanged += () => Interlocked.Increment(ref changes);
        s.Service.Dispose();
        await Until(() => s.Notifications.Access == NotificationAccess.Unavailable, "it was noticed");
        using var fresh = await FakeService.StartAsync(s.Bus.Address, Full);
        await Until(() => s.Notifications.Access == NotificationAccess.Allowed, "the new one was noticed");
        Assert.Equal(2, changes);

        fresh.EmitAction(1, "default");
        await s.Notifications.PostAsync(Notice("cam2")).WaitAsync(Timeout);
        fresh.EmitAction(1, "default");
        await Until(() => !s.Clicks.IsEmpty, "the click arrived");
        Assert.Equal("cam2", Assert.Single(s.Clicks).CameraId);
    });

    [Fact]
    public async Task A_bus_that_was_restarted_doesnt_swallow_the_next_notification()
    {
        if (!OperatingSystem.IsLinux() || PrivateBus.FindDaemon() is not { } daemon) return;
        var socket = $"unix:path=/tmp/qp-test-{Guid.NewGuid():N}";
        using var notifications = new LinuxNotifications(socket, output.WriteLine, () => { });
        using (var bus = await PrivateBus.StartAsync(daemon, socket))
        using (var service = await FakeService.StartAsync(socket, Full))
        {
            await notifications.PostAsync(Notice("cam1")).WaitAsync(Timeout);
            Assert.Single(service.Shown);
        }
        using var nextBus = await PrivateBus.StartAsync(daemon, socket);
        using var nextService = await FakeService.StartAsync(socket, Full);
        await notifications.PostAsync(Notice("cam2")).WaitAsync(Timeout);
        Assert.Single(nextService.Shown);
        Assert.Equal(NotificationAccess.Allowed, notifications.Access);
    }

    [Fact]
    public async Task Without_a_bus_or_a_service_it_says_so()
    {
        if (!OperatingSystem.IsLinux()) return;
        var sounds = 0;
        using (var none = new LinuxNotifications(null, _ => { }, () => sounds++))
        {
            await none.PostAsync(Notice()).WaitAsync(Timeout);
            Assert.Equal(NotificationAccess.Unavailable, none.Access);
        }
        if (PrivateBus.FindDaemon() is not { } daemon) return;
        using var bus = await PrivateBus.StartAsync(daemon);
        using var unanswered = new LinuxNotifications(bus.Address, _ => { }, () => sounds++);
        await unanswered.PostAsync(Notice()).WaitAsync(Timeout);
        Assert.Equal(NotificationAccess.Unavailable, unanswered.Access);
        Assert.Equal(0, sounds);

        // One that starts later is found by itself.
        using var late = await FakeService.StartAsync(bus.Address, Full);
        await Until(() => unanswered.Access == NotificationAccess.Allowed, "the service was noticed");
    }

    /// <summary>Signing out ends the service and the app together.</summary>
    [Fact]
    public async Task It_ends_while_the_service_comes_and_goes()
    {
        if (!OperatingSystem.IsLinux() || PrivateBus.FindDaemon() is not { } daemon) return;
        using var bus = await PrivateBus.StartAsync(daemon);
        using var ended = new CancellationTokenSource();
        var service = Task.Run(async () =>
        {
            while (!ended.IsCancellationRequested) (await FakeService.StartAsync(bus.Address, Full)).Dispose();
        });
        for (var i = 0; i < 300; i++)
        {
            var notifications = new LinuxNotifications(bus.Address, _ => { }, () => { });
            await notifications.RefreshAccessAsync().WaitAsync(Timeout);
            await Task.Run(notifications.Dispose).WaitAsync(Timeout);
        }
        ended.Cancel();
        await service.WaitAsync(Timeout);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), what);
    }

    private sealed record Shown(string App, string Title, string Body, string[] Actions,
        Dictionary<string, VariantValue> Hints, int Expires);

    private sealed class FakeService : IPathMethodHandler, IDisposable
    {
        private const string Name = "org.freedesktop.Notifications";
        private readonly DBusConnection _conn;
        private readonly string[] _capabilities;
        private readonly List<Shown> _shown = new();

        private FakeService(DBusConnection conn, string[] capabilities)
        {
            _conn = conn;
            _capabilities = capabilities;
        }

        public string Path => "/org/freedesktop/Notifications";
        public bool HandlesChildPaths => false;
        public List<Shown> Shown { get { lock (_shown) return _shown.ToList(); } }

        public static async Task<FakeService> StartAsync(string address, string[] capabilities)
        {
            var conn = new DBusConnection(address);
            try
            {
                await conn.ConnectAsync().AsTask().WaitAsync(Timeout);
                var service = new FakeService(conn, capabilities);
                conn.AddMethodHandler(service);
                await conn.RequestNameAsync(Name).WaitAsync(Timeout);
                return service;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            switch (context.Request.MemberAsString)
            {
                case "GetCapabilities":
                    using (var w = context.CreateReplyWriter("as"))
                    {
                        w.WriteArray(_capabilities);
                        context.Reply(w.CreateMessage());
                    }
                    break;
                case "Notify":
                    uint id;
                    lock (_shown)
                    {
                        _shown.Add(Read(context.Request));
                        id = (uint)_shown.Count;
                    }
                    using (var w = context.CreateReplyWriter("u"))
                    {
                        w.WriteUInt32(id);
                        context.Reply(w.CreateMessage());
                    }
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
            return default;
        }

        private static Shown Read(Message request)
        {
            var r = request.GetBodyReader();
            var app = r.ReadString();
            r.ReadUInt32();
            r.ReadString(); // icon
            return new Shown(app, r.ReadString(), r.ReadString(), r.ReadArrayOfString(),
                r.ReadDictionaryOfStringToVariantValue(), r.ReadInt32());
        }

        public void EmitAction(uint id, string action)
        {
            using var w = _conn.GetMessageWriter();
            w.WriteSignalHeader(path: Path, @interface: Name, member: "ActionInvoked", signature: "us");
            w.WriteUInt32(id);
            w.WriteString(action);
            Assert.True(_conn.TrySendMessage(w.CreateMessage()), "the signal could not be sent");
        }

        public void Dispose() => _conn.Dispose();
    }
}
