using System.Net.WebSockets;
using System.Text;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>
/// What alerts need from the event feeds: dead connections noticed, every
/// message handed on, and feeds running with the panel closed only where an
/// alert can come from. Against fake consoles, several sites included.
/// </summary>
public class AlertFeedTests
{
    private const string Events = "GET /proxy/protect/integration/v1/subscribe/events";
    private static readonly IReadOnlySet<string> NoAlerts = new HashSet<string>();
    private static IReadOnlySet<string> Alerts(params string[] ids) => ids.ToHashSet();

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), what);
    }

    private static string CameraList(params string[] ids)
        => "{\"data\":[" + string.Join(",", ids.Select(id => $"{{\"id\":\"{id}\",\"name\":\"{id}\",\"state\":\"CONNECTED\"}}")) + "]}";

    /// <summary>A console with these cameras whose event sockets stay open, and read, until it is disposed.</summary>
    private static FakeProtectConsole Console(params string[] cameras)
    {
        var console = new FakeProtectConsole
        {
            IntegrationBody = CameraList(cameras),
            Override = r => r.Route == Events ? new FakeResponse(101) : null
        };
        console.Controller.OnWebSocket = async (_, socket) => await ReadUntilClosed(socket);
        return console;
    }

    /// <summary>Pings are only answered while something reads.</summary>
    private static async Task ReadUntilClosed(WebSocket socket)
    {
        var buffer = new byte[1024];
        try
        {
            while ((await socket.ReceiveAsync(buffer, CancellationToken.None)).MessageType != WebSocketMessageType.Close) { }
        }
        catch (WebSocketException) { /* the client just went away */ }
    }

    // MARK: - One feed

    /// <summary>Half-open, as after sleep: the connection looks fine, but nothing ever comes back.</summary>
    [Fact]
    public async Task A_missing_pong_ends_the_connection()
    {
        await using var console = Console("cam1");
        var connections = 0;
        using var over = new CancellationTokenSource();
        console.Controller.OnWebSocket = async (_, _) =>
        {
            Interlocked.Increment(ref connections);
            await Task.Delay(Timeout.Infinite, over.Token).ContinueWith(_ => { }, TaskScheduler.Default); // never reads
        };
        var (service, _) = console.NewService();
        using var owned = service;
        service.EventKeepAlive = (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300));
        using var feed = new ActivityFeed(service.ConnectEventSocketAsync) { RetryDelay = (_, _) => TimeSpan.FromMilliseconds(50) };
        feed.Start();
        await Eventually(() => connections >= 2, "it reconnects by itself");
        over.Cancel();
    }

    [Fact]
    public async Task An_answered_ping_keeps_it_open()
    {
        await using var console = Console("cam1");
        var (service, _) = console.NewService();
        using var owned = service;
        // Room for a busy machine, and still longer than an unanswered ping gets.
        service.EventKeepAlive = (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1000));
        using var feed = new ActivityFeed(service.ConnectEventSocketAsync) { RetryDelay = (_, _) => TimeSpan.FromMilliseconds(50) };
        feed.Start();
        await console.Controller.WaitFor(Events);
        await Task.Delay(2000);
        Assert.Single(console.Controller.To(Events));
    }

    [Fact]
    public async Task Retries_stay_close_for_a_while_and_can_be_brought_forward()
    {
        static double Delay(double backoff, double sinceStart)
            => ActivityFeed.DefaultRetryDelay(TimeSpan.FromSeconds(backoff), TimeSpan.FromSeconds(sinceStart)).TotalSeconds;
        Assert.Equal((5, 10, 60), (Delay(5, 0), Delay(60, 100), Delay(60, 301)));

        var attempts = 0;
        using var feed = new ActivityFeed(_ => { Interlocked.Increment(ref attempts); return Task.FromResult<WebSocket?>(null); })
        {
            RetryDelay = (_, _) => TimeSpan.FromMinutes(10)
        };
        feed.Start();
        await Eventually(() => attempts == 1, "the first attempt");
        await Task.Delay(100);
        Assert.Equal(1, attempts);
        feed.RetryNow();
        await Eventually(() => attempts == 2, "the attempt brought forward");
    }

    /// <summary>
    /// Sleep stops the feed. What the console reports afterwards about the time
    /// in between is no news; what begins from then on is.
    /// </summary>
    [Fact]
    public void Events_from_while_it_was_stopped_are_marked()
    {
        using var feed = new ActivityFeed(_ => Task.FromResult<WebSocket?>(null));
        var seen = new Dictionary<string, bool>();
        feed.Detected += d => seen[d.EventId] = d.PredatesFeed;
        var now = DateTime.UtcNow;
        void Hear(string id, double began) => feed.Apply(
            new ProtectEvent(id, "smartDetectZone", "cam") { Detected = new[] { "person" }, StartedAt = now.AddSeconds(began) }, now);

        feed.Start(now.AddSeconds(-100));
        Hear("awake", -90);
        feed.Stop();
        feed.Start(now.AddSeconds(-10));
        Hear("asleep", -50);
        Hear("awake again", -5);
        Assert.Equal(new Dictionary<string, bool> { ["awake"] = false, ["asleep"] = true, ["awake again"] = false }, seen);
    }

    [Fact]
    public void Every_message_about_an_event_is_handed_on_with_what_is_known()
    {
        using var feed = new ActivityFeed(_ => Task.FromResult<WebSocket?>(null));
        var seen = new List<string>();
        feed.Detected += d => seen.Add($"{d.EventId} {d.CameraId} {d.Phase} [{string.Join(",", d.Kinds.Order().Select(k => k.RawValue()))}]");
        var now = DateTime.UtcNow;
        feed.Apply(new ProtectEvent("e", "smartDetectZone", "cam"), now);
        feed.Apply(new ProtectEvent("e") { Detected = new[] { "person" } }, now);
        feed.Apply(new ProtectEvent("e", Ended: true) { Detected = new[] { "face", "vehicle" } }, now);
        feed.Apply(new ProtectEvent("b", "sensorBatteryLow", "sensor"), now);
        Assert.Equal(new[] { "e cam Started []", "e cam Updated [person]", "e cam Ended [person,vehicle]" }, seen);
    }

    // MARK: - Which sites

    private static (ProtectHub Hub, AppSettings Settings, string Home, string Cabin) TwoSites(FakeProtectConsole home, FakeProtectConsole cabin)
    {
        var settings = new AppSettings(new InMemoryPreferences(), new InMemorySecretStore());
        settings.Sites[0].IpAddress = home.Address;
        settings.Sites[0].ApiKey = "k1";
        var second = settings.AddSite("Cabin");
        second.IpAddress = cabin.Address;
        second.ApiKey = "k2";
        var hub = new ProtectHub(settings, s => new ProtectService(s, new CertificateTrust(new InMemoryPreferences())));
        return (hub, settings, settings.Sites[0].Id, second.Id);
    }

    private static void Follows(ProtectHub hub, params string[] sites) => Assert.Equal(sites.ToHashSet(), hub.FollowedSites);

    /// <summary>While the panel is closed only a site with an alerting camera is followed.</summary>
    [Fact]
    public async Task Feeds_run_only_where_they_are_needed()
    {
        await using var c1 = Console("i1");
        await using var c2 = Console("b1");
        var (hub, _, home, cabin) = TwoSites(c1, c2);
        using var owned = hub;
        Follows(hub);

        // Before the lists are there, either site may have the camera.
        hub.WatchForAlerts(Alerts("b1"));
        Follows(hub, home, cabin);
        await hub.FetchCamerasAsync(forced: true);
        Follows(hub, cabin);

        hub.WatchActivity(true);
        Follows(hub, home, cabin);
        hub.WatchActivity(false);
        Follows(hub, cabin);
        hub.WatchForAlerts(NoAlerts);
        Follows(hub);
        // A camera of a removed site keeps no feed open.
        hub.WatchForAlerts(Alerts("gone"));
        Follows(hub);
    }

    /// <summary>One that is down may be the one with the camera; one that isn't needed is left alone.</summary>
    [Fact]
    public async Task A_site_that_has_not_answered_is_followed_only_while_a_camera_is_missing()
    {
        await using var c1 = Console("i1");
        await using var c2 = Console("b1");
        c2.Override = r => r.Route == FakeProtectConsole.IntegrationCameras ? new FakeResponse(503) : null;
        var (hub, _, home, cabin) = TwoSites(c1, c2);
        using var owned = hub;
        await hub.FetchCamerasAsync(forced: true);
        hub.WatchForAlerts(Alerts("i1"));
        Follows(hub, home);
        hub.WatchForAlerts(Alerts("i1", "b1"));
        Follows(hub, home, cabin);
    }

    [Fact]
    public async Task Detections_arrive_from_every_site_with_the_panel_closed_and_do_not_highlight()
    {
        await using var c1 = Console("i1");
        await using var c2 = Console("b1");
        foreach (var (console, camera) in new[] { (c1, "i1"), (c2, "b1") })
            console.Controller.OnWebSocket = async (_, socket) =>
            {
                var message = $$"""{"type":"add","item":{"id":"e-{{camera}}","type":"smartDetectZone","device":"{{camera}}","smartDetectTypes":["person"]} }""";
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);
                await ReadUntilClosed(socket);
            };
        var (hub, _, _, _) = TwoSites(c1, c2);
        using var owned = hub;
        await hub.FetchCamerasAsync(forced: true);
        var heard = new System.Collections.Concurrent.ConcurrentBag<string>();
        hub.Detected += d => heard.Add(d.CameraId);
        hub.WatchForAlerts(Alerts("i1", "b1"));
        await Eventually(() => heard.Count == 2, "a detection from each site");
        Assert.Equal(new[] { "b1", "i1" }, heard.Order());
        Assert.Empty(hub.Activity);
    }

    /// <summary>Nothing may wake the feeds while the computer sleeps; waking brings them back by themselves.</summary>
    [Fact]
    public async Task Sleep_stops_the_feeds_and_waking_brings_them_back()
    {
        await using var c1 = Console("i1");
        await using var c2 = Console("b1");
        var (hub, settings, home, _) = TwoSites(c1, c2);
        using var owned = hub;
        await hub.FetchCamerasAsync(forced: true);
        hub.WatchForAlerts(Alerts("i1"));
        Follows(hub, home);
        hub.SuspendForSleep();
        Follows(hub);

        hub.Recompute();
        hub.WatchForAlerts(NoAlerts);
        hub.WatchForAlerts(Alerts("i1"));
        hub.WatchActivity(true);
        hub.WatchActivity(false);
        var added = settings.AddSite("Barn");
        Follows(hub);
        settings.RemoveSite(added.Id);

        var before = c1.Controller.To(Events).Count;
        hub.ResumeAfterWake();
        Follows(hub, home);
        await c1.Controller.WaitFor(Events, before + 1);
        Assert.Empty(c2.Controller.To(Events));
    }

    /// <summary>Nobody could release it through the hub any more, and the console would stream to no one.</summary>
    [Fact]
    public async Task A_stream_granted_after_its_site_was_removed_is_given_back()
    {
        await using var c1 = Console("i1");
        await using var c2 = Console("b1");
        using var asked = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        c2.Override = r =>
        {
            if (r.Route != FakeProtectConsole.CreateStream("b1")) return null;
            asked.Set();
            answer.Wait(TimeSpan.FromSeconds(10));
            return FakeResponse.Json("""{"medium":"rtsps://console:7441/b1"}""");
        };
        var (hub, settings, _, cabin) = TwoSites(c1, c2);
        using var owned = hub;
        await hub.FetchCamerasAsync(forced: true);
        var request = Task.Run(() => hub.CreatePinnedStreamUrlAsync(hub.Cameras.Single(c => c.Id == "b1"), "medium"));
        Assert.True(await Task.Run(() => asked.Wait(TimeSpan.FromSeconds(10))));
        settings.RemoveSite(cabin);
        answer.Set();
        Assert.Null(await request);
        await Eventually(() => c2.Controller.Requests.Any(r => r.Method == "DELETE"), "the release of the stream");
    }

    [Fact]
    public async Task A_removed_site_takes_its_alert_choices_along()
    {
        await using var c1 = Console("a1", "shared");
        await using var c2 = Console("b1", "shared");
        var (hub, settings, _, cabin) = TwoSites(c1, c2);
        using var owned = hub;
        await hub.FetchCamerasAsync(forced: true);
        settings.SetAlertMode(AlertMode.Notification, new[] { "a1", "b1", "shared" });
        settings.SetAlertKinds(new[] { ActivityKind.Person }, "b1");
        settings.NoteRing("b1");
        settings.RemoveSite(cabin);
        Assert.Equal(new[] { "a1", "shared" }, settings.AlertingCameraIds.Order());
        Assert.False(settings.HasRung("b1"));
        Assert.Contains(ActivityKind.Package, settings.AlertKindsFor(new Camera { Id = "b1", Name = "b1", State = "CONNECTED" }));
    }

    // MARK: - Still images

    private const string Snapshot = "GET /proxy/protect/integration/v1/cameras/cam1/snapshot";
    private static readonly Camera FrontDoor = new() { Id = "cam1", Name = "Front Door", State = "CONNECTED" };

    [Theory]
    [InlineData(200, "jpeg")]
    [InlineData(429, null)] // a busy console is not asked again
    public async Task An_alert_image_is_one_snapshot_request(int status, string? expected)
    {
        await using var console = new FakeProtectConsole
        {
            Override = r => r.Route == Snapshot ? new FakeResponse(status, "jpeg", "image/jpeg") : null
        };
        var (service, _) = console.NewService();
        using var owned = service;
        var image = await service.FetchAlertImageAsync(FrontDoor);
        Assert.Equal(expected, image == null ? null : Encoding.UTF8.GetString(image));
        Assert.Equal(Snapshot, Assert.Single(console.Controller.Requests).Route);
    }

    [Fact]
    public async Task A_slow_image_is_given_up()
    {
        using var over = new ManualResetEventSlim();
        await using var console = new FakeProtectConsole
        {
            Override = r => { over.Wait(TimeSpan.FromSeconds(20)); return new FakeResponse(200, "jpeg", "image/jpeg"); }
        };
        var (service, _) = console.NewService();
        using var owned = service;
        var started = DateTime.UtcNow;
        Assert.Null(await service.FetchAlertImageAsync(FrontDoor));
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 2, 8);
        over.Set();
    }
}
