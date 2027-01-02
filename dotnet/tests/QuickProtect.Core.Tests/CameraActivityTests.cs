using System.Net.WebSockets;
using System.Text;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>Port of the macOS <c>CameraActivityTests</c>, plus the feed against a scripted console.</summary>
public class CameraActivityTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime At(double seconds) => Start.AddSeconds(seconds);
    private static ProtectEvent? Parse(string json) => ProtectEvent.Parse(Encoding.UTF8.GetBytes(json));

    private static void Active(ActivityTracker tracker, double at, params (string Camera, ActivityKind Kind)[] expected)
        => Assert.Equal(expected.ToDictionary(e => e.Camera, e => e.Kind), tracker.Active(At(at)));

    // MARK: - Messages

    [Fact]
    public void Parses_a_detection()
    {
        var e = Parse("""{"type":"add","item":{"id":"e1","modelKey":"event","type":"smartDetectZone","start":1,"end":null,"device":"cam","smartDetectTypes":["vehicle","person"]}}""");
        Assert.NotNull(e);
        Assert.Equal(("e1", "smartDetectZone", "cam", false), (e.Id, e.Type, e.CameraId, e.Ended));
        Assert.Equal(new[] { "vehicle", "person" }, e.Detected);
        Assert.True(e.IsAnnouncement);
        Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(1), e.StartedAt);
        Assert.Null(e.EndedAt);
        Assert.Equal(new HashSet<ActivityKind> { ActivityKind.Vehicle, ActivityKind.Person }, e.Kinds);
        Assert.Equal(ActivityKind.Person, e.Kind);
    }

    /// <summary>A time no calendar holds must not cost the message.</summary>
    [Fact]
    public void An_impossible_time_is_left_out()
    {
        var e = Parse("""{"type":"add","item":{"id":"e1","type":"motion","start":1e300,"end":-5,"device":"cam"}}""");
        Assert.NotNull(e);
        Assert.Null(e.StartedAt);
        Assert.Null(e.EndedAt);
        Assert.Equal(ActivityKind.Motion, e.Kind);
    }

    [Fact]
    public void Parses_a_partial_update()
    {
        var e = Parse("""{"type":"update","item":{"id":"e1","end":1445408048748}}""");
        Assert.NotNull(e);
        Assert.True(e.Ended);
        Assert.Null(e.CameraId);
        Assert.Null(e.Kind);
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("[]")]
    [InlineData("""{"type":"add"}""")]
    [InlineData("""{"item":{"id":5}}""")]
    public void Ignores_other_messages(string message) => Assert.Null(Parse(message));

    [Theory]
    [InlineData("sensorBatteryLow", "", null)]
    [InlineData("ring", "", ActivityKind.Ring)]
    [InlineData("smartDetectLine", "licensePlate", ActivityKind.Vehicle)]
    [InlineData("smartDetectLoiterZone", "face", ActivityKind.Person)]
    [InlineData("smartDetectZone", "somethingNew", ActivityKind.Motion)]
    public void Kind_follows_type_and_detection(string type, string detected, ActivityKind? expected)
        => Assert.Equal(expected, new ProtectEvent("e", type, "c") { Detected = new[] { detected } }.Kind);

    /// <summary>An alert names what was seen, so unlike a highlight it can't call an unclassified detection motion.</summary>
    [Theory]
    [InlineData("smartDetectLine", "face,licensePlate,package,animal", "person,vehicle,animal,package")]
    [InlineData("smartDetectZone", "", "")]
    [InlineData("smartAudioDetect", "alrmBark", "sound")]
    [InlineData("ring", "", "ring")]
    [InlineData("motion", "", "motion")]
    [InlineData("somethingNew", "person", "")]
    public void Kinds_are_only_what_was_classified(string type, string detected, string expected)
    {
        var e = new ProtectEvent("e", type, "c") { Detected = detected.Split(',', StringSplitOptions.RemoveEmptyEntries) };
        Assert.Equal(expected, string.Join(",", e.Kinds.Order().Select(k => k.RawValue())));
    }

    // MARK: - Tracker

    [Fact]
    public void Motion_lasts_until_shortly_after_its_end()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("e", "motion", "cam"), Start);
        Active(tracker, 30, ("cam", ActivityKind.Motion));
        tracker.Apply(new ProtectEvent("e", Ended: true), At(40));
        Active(tracker, 44, ("cam", ActivityKind.Motion));
        Active(tracker, 46);
    }

    [Fact]
    public void An_event_whose_end_never_arrives_expires()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("e", "motion", "cam"), Start);
        Assert.Equal(Start + ActivityTracker.MaximumDuration, tracker.NextExpiry(Start));
        Active(tracker, 121);
    }

    [Fact]
    public void Ongoing_motion_stays_active_and_a_late_update_does_not_revive()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("e", "motion", "cam"), Start);
        tracker.Apply(new ProtectEvent("e", "motion", "cam"), At(100));
        Active(tracker, 200, ("cam", ActivityKind.Motion));
        tracker.Apply(new ProtectEvent("e", "motion", "cam", Ended: true), At(200));
        tracker.Apply(new ProtectEvent("e", "motion", "cam"), At(202));
        Active(tracker, 206);
    }

    [Fact]
    public void Ring_outlasts_its_immediate_end_and_is_not_extended()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("r", "ring", "door", Ended: true), Start);
        tracker.Apply(new ProtectEvent("r", "ring", "door", Ended: true), At(10));
        Active(tracker, 19, ("door", ActivityKind.Ring));
        Active(tracker, 21);
    }

    [Fact]
    public void The_most_urgent_reason_wins()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("m", "motion", "door"), Start);
        tracker.Apply(new ProtectEvent("p", "smartDetectZone", "door") { Detected = new[] { "person" } }, Start);
        tracker.Apply(new ProtectEvent("r", "ring", "door"), Start);
        Active(tracker, 1, ("door", ActivityKind.Ring));
        Active(tracker, 25, ("door", ActivityKind.Person));
    }

    [Fact]
    public void A_detection_refines_an_earlier_update_of_the_same_event()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("z", "smartDetectZone", "cam"), Start);
        Active(tracker, 0, ("cam", ActivityKind.Motion));
        tracker.Apply(new ProtectEvent("z", "smartDetectZone") { Detected = new[] { "animal" } }, At(1));
        Active(tracker, 1, ("cam", ActivityKind.Animal));
    }

    [Fact]
    public void The_end_of_an_unknown_event_is_ignored()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("x", Ended: true), Start);
        Assert.Null(tracker.NextExpiry(Start));
    }

    [Fact]
    public void An_update_without_the_event_type_still_classifies()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("z", "smartDetectZone", "cam"), Start);
        tracker.Apply(new ProtectEvent("z") { Detected = new[] { "person" } }, At(1));
        Active(tracker, 1, ("cam", ActivityKind.Person));
    }

    [Fact]
    public void A_late_update_of_a_finished_event_does_not_highlight_again()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("e", "motion", "cam", Ended: true), Start);
        Assert.Null(tracker.Apply(new ProtectEvent("e", "motion", "cam", Ended: true), At(60)));
        Assert.Null(tracker.Apply(new ProtectEvent("e", "motion", "cam"), At(61)));
        Active(tracker, 61);
    }

    /// <summary>
    /// The controller edits finished events; the first thing heard about one can
    /// be such an edit, long after it happened.
    /// </summary>
    [Fact]
    public void Old_news_is_ignored()
    {
        var tracker = new ActivityTracker();
        var old = new ProtectEvent("old", "ring", "door", Ended: true) { EndedAt = At(-31) };
        Assert.Null(tracker.Apply(old, Start));
        Assert.Null(tracker.Apply(old, Start));
        var recent = new ProtectEvent("recent", "ring", "door", Ended: true) { EndedAt = At(-5) };
        Assert.Equal(DetectionPhase.Ended, tracker.Apply(recent, Start)?.Phase);
        // Announced just now: a controller whose clock is behind.
        var behind = new ProtectEvent("behind", "ring", "door", Ended: true) { EndedAt = At(-300), IsAnnouncement = true };
        Assert.NotNull(tracker.Apply(behind, Start));
    }

    [Fact]
    public void What_began_before_the_feed_is_marked()
    {
        var tracker = new ActivityTracker { FeedStart = Start };
        ProtectEvent Event(string id, double began, bool announced = false) => new(id, "smartDetectZone", "cam")
        {
            Detected = new[] { "person" },
            StartedAt = At(began),
            IsAnnouncement = announced
        };
        Assert.True(tracker.Apply(Event("old", -20), At(1))?.PredatesFeed);
        Active(tracker, 1, ("cam", ActivityKind.Person)); // still highlighted
        Assert.True(tracker.Apply(new ProtectEvent("old", Ended: true), At(2))?.PredatesFeed);
        // First heard of after a reconnect, and announced by a console whose clock is behind.
        Assert.False(tracker.Apply(Event("missed", 5), At(9))?.PredatesFeed);
        Assert.False(tracker.Apply(Event("behind", -60, announced: true), At(9))?.PredatesFeed);
    }

    [Fact]
    public void A_ring_without_an_end_does_not_come_back()
    {
        var tracker = new ActivityTracker();
        tracker.Apply(new ProtectEvent("r", "ring", "door"), Start);
        Assert.Null(tracker.Apply(new ProtectEvent("r", "ring", "door"), At(60)));
        Active(tracker, 61);
    }

    [Fact]
    public void Recent_ids_forget_the_oldest()
    {
        var ids = new RecentIds(2);
        Assert.True(ids.Add("a"));
        ids.Add("b");
        Assert.False(ids.Add("a"));
        ids.Add("c");
        Assert.Equal((false, true, true), (ids.Contains("a"), ids.Contains("b"), ids.Contains("c")));
    }

    // MARK: - Feed

    private const string Events = "GET /proxy/protect/integration/v1/subscribe/events";
    private static string Motion(string id, string camera) => $$"""{"type":"add","item":{"type":"motion","device":"{{camera}}","id":"{{id}}"} }""";
    private static Task Send(WebSocket socket, string text, bool end = true)
        => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, end, CancellationToken.None);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public void Feed_publishes_and_clears_on_stop()
    {
        using var feed = new ActivityFeed(_ => Task.FromResult<WebSocket?>(null));
        var changes = 0;
        feed.Changed += () => changes++;
        feed.Apply(new ProtectEvent("e", "motion", "cam"), DateTime.UtcNow);
        Assert.Equal(ActivityKind.Motion, feed.Active["cam"]);
        feed.Stop();
        Assert.Empty(feed.Active);
        Assert.False(feed.IsRunning);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Feed_connects_with_the_key_reads_split_messages_and_reconnects_after_a_drop()
    {
        await using var console = new FakeProtectConsole { Override = r => r.Route == Events ? new FakeResponse(101) : null };
        var connections = 0;
        var hold = new TaskCompletionSource();
        console.Controller.OnWebSocket = async (_, socket) =>
        {
            var n = Interlocked.Increment(ref connections);
            var message = Motion($"e{n}", $"cam{n}");
            await Send(socket, message[..20], end: false);
            await Send(socket, message[20..]);
            if (n > 1) await hold.Task; // the first connection drops right away
        };
        var (service, site) = console.NewService();
        using var owned = service;
        site.ApiKey = " test-api-key\n";
        using var feed = new ActivityFeed(service.ConnectEventSocketAsync) { InitialDelay = TimeSpan.FromMilliseconds(50) };

        feed.Start();
        await Eventually(() => feed.Active.ContainsKey("cam2"));
        Assert.True(feed.Active.ContainsKey("cam1")); // still within its duration
        Assert.Equal("test-api-key", console.Controller.To(Events)[0].Header("X-API-Key"));

        feed.Stop();
        Assert.Empty(feed.Active);
        hold.SetResult();
        await Task.Delay(200);
        Assert.Equal(2, connections); // stopped means stopped
    }

    [Fact]
    public async Task Event_socket_needs_a_configured_site()
    {
        await using var console = new FakeProtectConsole();
        var (service, site) = console.NewService();
        using var owned = service;
        site.ApiKey = "";
        Assert.Null(await service.ConnectEventSocketAsync());
    }

    /// <summary>The feed trusts exactly the certificate the camera list does.</summary>
    [Fact]
    public async Task Event_socket_refuses_a_certificate_other_than_the_pinned_one()
    {
        await using var console = new FakeProtectConsole { Override = r => r.Route == Events ? new FakeResponse(101) : null };
        var site = new AppSettings(new InMemoryPreferences(), new InMemorySecretStore()).Sites[0];
        site.IpAddress = console.Address;
        site.ApiKey = "test-api-key";
        var trust = new CertificateTrust(new InMemoryPreferences());
        PinSomethingElse(trust, console.Address);
        using var service = new ProtectService(site, trust);

        await Assert.ThrowsAnyAsync<WebSocketException>(() => service.ConnectEventSocketAsync());
        Assert.Empty(console.Controller.Requests); // the API key was never sent
        Assert.NotNull(service.CertificateChange);
    }

    private static void PinSomethingElse(CertificateTrust trust, string address)
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        using var other = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=other", key,
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.True(trust.Evaluate(ControllerAddress.Parse(address)!.PinKey, other,
            System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public async Task Hub_merges_the_feed_only_while_watching()
    {
        await using var console = new FakeProtectConsole { Override = r => r.Route == Events ? new FakeResponse(101) : null };
        var hold = new TaskCompletionSource();
        console.Controller.OnWebSocket = async (_, socket) =>
        {
            await Send(socket, Motion("e", "cam1"));
            await hold.Task;
        };
        var settings = new AppSettings(new InMemoryPreferences(), new InMemorySecretStore());
        settings.Sites[0].IpAddress = console.Address;
        settings.Sites[0].ApiKey = "test-api-key";
        using var hub = new ProtectHub(settings, s => new ProtectService(s, new CertificateTrust(new InMemoryPreferences())));
        Assert.Empty(console.Controller.To(Events));

        hub.WatchActivity(true);
        await FakeProtectConsole.WaitUntil(hub, () => hub.Activity.ContainsKey("cam1"));
        hub.WatchActivity(false);
        Assert.Empty(hub.Activity);
        hold.SetResult();
    }
}
