using System.Collections.Concurrent;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>
/// Reaching consoles again: after sleep, when the app starts before the
/// network, and when a console was away. Port of the macOS <c>ProtectHubTests</c>
/// ("Sleep" and "Reconnecting"). The test ends each wait between two attempts.
/// </summary>
public class HubReconnectTests
{
    /// <summary>The waits between attempts, in the order they were asked for.</summary>
    private sealed class Waits
    {
        private readonly object _lock = new();
        private readonly List<double> _delays = new();
        private TaskCompletionSource? _current;

        public double[] Delays { get { lock (_lock) return _delays.ToArray(); } }

        public Task Wait(TimeSpan delay, CancellationToken token)
        {
            lock (_lock)
            {
                _delays.Add(delay.TotalSeconds);
                _current = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _current.Task.WaitAsync(token);
            }
        }

        public void Finish()
        {
            lock (_lock) _current?.TrySetResult();
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public FakeProtectConsole Home { get; } = new() { IntegrationBody = List("i1") };
        public FakeProtectConsole Cabin { get; } = new() { IntegrationBody = List("b1") };
        public AppSettings Settings { get; } = new(new InMemoryPreferences(), new InMemorySecretStore());
        public ProtectHub Hub { get; }
        public Waits Waits { get; } = new();
        public ControllerSite Site => Settings.Sites[0];
        public List<string> Reconnected { get; } = new();

        public Rig(bool twoSites = false)
        {
            Site.IpAddress = Home.Address;
            Site.ApiKey = "home-key";
            if (twoSites)
            {
                var cabin = Settings.AddSite("Cabin");
                cabin.IpAddress = Cabin.Address;
                cabin.ApiKey = "cabin-key";
            }
            var trust = new CertificateTrust(new InMemoryPreferences());
            Hub = new ProtectHub(Settings, site => new ProtectService(site, trust)) { ReconnectWait = Waits.Wait };
            Hub.SiteReconnected += (_, id) => { lock (Reconnected) Reconnected.Add(id); };
        }

        public static string List(params string[] ids)
            => "{\"data\":[" + string.Join(",", ids.Select(id => $"{{\"id\":\"{id}\",\"name\":\"{id}\",\"state\":\"CONNECTED\"}}")) + "]}";

        public static void Offline(FakeProtectConsole console) => Status(console, 503);
        public static void Status(FakeProtectConsole console, int status)
            => console.Override = _ => new FakeResponse(status, """{"error":"no"}""");
        public static void Online(FakeProtectConsole console) => console.Override = null;

        public static int Asked(FakeProtectConsole console) => console.Controller.To(FakeProtectConsole.IntegrationCameras).Count;
        public string[] Cameras => Hub.Cameras.Select(c => c.Id).ToArray();

        /// <summary>A hub whose cameras are on screen.</summary>
        public static async Task<Rig> Streaming(bool twoSites = false)
        {
            var rig = new Rig(twoSites);
            await rig.Hub.FetchCamerasAsync(forced: true);
            Assert.NotEmpty(rig.Hub.Cameras);
            return rig;
        }

        /// <summary>A hub that has tried its console once and not reached it.</summary>
        public static async Task<Rig> Unreached(bool panelOpen)
        {
            var rig = new Rig();
            Offline(rig.Home);
            rig.Hub.IsPanelOpen = panelOpen;
            await rig.Hub.FetchCamerasAsync();
            return rig;
        }

        public async Task Until(string what, Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, $"timed out: {what}; waits: {string.Join(", ", Waits.Delays)}");
                await Task.Delay(5);
            }
        }

        public Task WaitNumber(int n) => Until($"wait {n}", () => Waits.Delays.Length == n);

        /// <summary>For checks that something does not happen.</summary>
        public static Task Settle() => Task.Delay(100);

        public async ValueTask DisposeAsync()
        {
            Hub.Dispose();
            await Home.DisposeAsync();
            await Cabin.DisposeAsync();
        }
    }

    // MARK: - Sleep

    [Fact]
    public async Task After_sleep_the_tiles_stay_until_the_network_is_back()
    {
        await using var rig = await Rig.Streaming();
        rig.Hub.IsPanelOpen = true;
        rig.Hub.SuspendForSleep();
        Assert.True(rig.Hub.IsHeld(rig.Hub.Cameras[0]));
        Rig.Offline(rig.Home);
        rig.Hub.ResumeAfterWake();

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await rig.WaitNumber(attempt);
            await rig.Until("notice", () => rig.Hub.SiteIssues.Count == (attempt < ProtectHub.QuietReconnects ? 0 : 1));
            Assert.Equal(new[] { "i1" }, rig.Cameras);
            Assert.True(rig.Hub.IsHeld(rig.Site.Id));
            if (attempt < 5) rig.Waits.Finish();
        }
        Assert.Equal(new double[] { 1, 2, 4, 8, 10 }, rig.Waits.Delays);
        Assert.Empty(rig.Reconnected);

        Rig.Online(rig.Home);
        rig.Waits.Finish();
        await rig.Until("release", () => rig.Reconnected.Count > 0);
        Assert.Equal(new[] { rig.Site.Id }, rig.Reconnected);
        Assert.False(rig.Hub.IsHeld(rig.Site.Id));
        Assert.Empty(rig.Hub.SiteIssues);
        Assert.Equal(new[] { "i1" }, rig.Cameras);
        await Rig.Settle();
        Assert.Equal(5, rig.Waits.Delays.Length);
    }

    /// <summary>Everybody who listens to the hub, not only who looks at it afterwards.</summary>
    [Fact]
    public async Task The_answer_after_sleep_never_takes_the_cameras_away_for_a_moment()
    {
        await using var rig = await Rig.Streaming();
        rig.Hub.IsPanelOpen = true;
        rig.Hub.SuspendForSleep();
        Rig.Offline(rig.Home);
        rig.Hub.ResumeAfterWake();
        await rig.WaitNumber(1); // the error of this attempt is still set when the next one is answered

        var seen = new ConcurrentQueue<string>();
        void Note(string what) => seen.Enqueue($"{what}: {rig.Hub.Cameras.Count} cameras, {rig.Hub.SiteIssues.Count} issues");
        rig.Hub.PropertyChanged += (_, e) => Note(e.PropertyName ?? "");
        rig.Hub.SiteReconnected += (_, _) => Note("reconnected");
        Rig.Online(rig.Home);
        rig.Waits.Finish();
        await rig.Until("release", () => seen.Any(s => s.StartsWith("reconnected", StringComparison.Ordinal)));
        await Rig.Settle();
        Assert.All(seen, s => Assert.EndsWith(": 1 cameras, 0 issues", s));
    }

    [Fact]
    public async Task Any_answered_fetch_ends_the_wait()
    {
        await using var rig = await Rig.Streaming();
        rig.Hub.IsPanelOpen = true;
        rig.Hub.SuspendForSleep();
        Rig.Offline(rig.Home);
        rig.Hub.ResumeAfterWake();
        await rig.WaitNumber(1);

        Rig.Online(rig.Home);
        await rig.Hub.FetchCamerasAsync(forced: true); // the Retry button
        await rig.Until("release", () => !rig.Hub.IsHeld(rig.Site.Id));
        await Rig.Settle();
        Assert.Equal(new double[] { 1 }, rig.Waits.Delays);
        Assert.Single(rig.Reconnected);
    }

    [Fact]
    public async Task An_answer_from_before_sleep_does_not_end_the_wait()
    {
        await using var rig = await Rig.Streaming(); // just now: the fetch throttle would answer for it
        rig.Hub.IsPanelOpen = true;
        rig.Hub.SuspendForSleep();
        Rig.Offline(rig.Home);
        rig.Hub.ResumeAfterWake();
        await rig.WaitNumber(1);
        Assert.True(rig.Hub.IsHeld(rig.Site.Id));
        Assert.Empty(rig.Reconnected);
    }

    [Fact]
    public async Task After_sleep_a_rejection_ends_the_wait_and_shows_the_reason()
    {
        await using var rig = await Rig.Streaming();
        rig.Hub.IsPanelOpen = true;
        rig.Hub.SuspendForSleep();
        Rig.Status(rig.Home, 401);
        rig.Hub.ResumeAfterWake();
        await rig.Until("release", () => !rig.Hub.IsHeld(rig.Site.Id));
        await rig.Until("reason", () => rig.Hub.SiteIssues.Count == 1);
        Assert.Equal(ControllerErrors.ApiKeyRejected, rig.Hub.SiteIssues[0].Message);
        Assert.Empty(rig.Cameras);
        Assert.Empty(rig.Waits.Delays);
    }

    [Fact]
    public async Task After_sleep_nobody_asks_with_the_panel_closed()
    {
        await using var rig = await Rig.Streaming();
        rig.Hub.SuspendForSleep();
        var before = Rig.Asked(rig.Home);
        rig.Hub.ResumeAfterWake();
        await Rig.Settle();
        Assert.Equal(before, Rig.Asked(rig.Home));
        Assert.True(rig.Hub.IsHeld(rig.Site.Id));

        Rig.Offline(rig.Home);
        rig.Hub.IsPanelOpen = true;
        await rig.WaitNumber(1);
        rig.Hub.IsPanelOpen = false;
        var asked = Rig.Asked(rig.Home);
        rig.Waits.Finish();
        await Rig.Settle();
        Assert.Equal(asked, Rig.Asked(rig.Home));

        Rig.Online(rig.Home);
        rig.Hub.IsPanelOpen = true;
        await rig.Until("release", () => !rig.Hub.IsHeld(rig.Site.Id));
    }

    [Fact]
    public async Task Asleep_nothing_is_asked_even_with_the_panel_open()
    {
        await using var rig = await Rig.Streaming();
        rig.Hub.SuspendForSleep();
        var before = Rig.Asked(rig.Home);
        rig.Hub.IsPanelOpen = true;
        rig.Hub.RecheckBackgroundNeeds();
        await Rig.Settle();
        Assert.Equal(before, Rig.Asked(rig.Home));
        Assert.True(rig.Hub.IsHeld(rig.Site.Id));
    }

    [Fact]
    public async Task A_pinned_window_gets_its_site_back_with_the_panel_closed()
    {
        await using var rig = await Rig.Streaming(twoSites: true);
        rig.Settings.SetPinned("b1");
        rig.Hub.SuspendForSleep();
        var (home, cabin) = (Rig.Asked(rig.Home), Rig.Asked(rig.Cabin));
        rig.Hub.ResumeAfterWake();
        await rig.Until("release", () => rig.Reconnected.Count > 0);
        await Rig.Settle();
        Assert.Equal(new[] { rig.Settings.Sites[1].Id }, rig.Reconnected);
        Assert.Equal(cabin + 1, Rig.Asked(rig.Cabin));
        Assert.Equal(home, Rig.Asked(rig.Home)); // no window of that site is open
    }

    [Fact]
    public async Task Event_feeds_rest_during_sleep_and_until_the_console_answers()
    {
        await using var rig = new Rig();
        var sockets = 0;
        rig.Home.Override = r =>
        {
            if (r.Header("Upgrade") == null) return null;
            Interlocked.Increment(ref sockets);
            return new FakeResponse(503);
        };
        await rig.Hub.FetchCamerasAsync();
        rig.Hub.WatchActivity(true);
        await rig.Until("feed", () => Volatile.Read(ref sockets) > 0);

        rig.Hub.SuspendForSleep();
        await Rig.Settle();
        var before = Volatile.Read(ref sockets);
        rig.Hub.WatchActivity(false);
        rig.Hub.WatchActivity(true); // a panel opened too early
        rig.Hub.ResumeAfterWake();
        await Rig.Settle();
        Assert.Equal(before, Volatile.Read(ref sockets));

        rig.Hub.IsPanelOpen = true;
        await rig.Until("feed again", () => Volatile.Read(ref sockets) > before);
        Assert.False(rig.Hub.IsHeld(rig.Site.Id));
    }

    /// <summary>Somebody at the door minutes after waking shouldn't depend on the panel being opened.</summary>
    [Fact]
    public async Task After_sleep_the_feed_of_an_alerting_camera_does_not_wait_for_the_console()
    {
        await using var rig = new Rig();
        await rig.Hub.FetchCamerasAsync();
        rig.Hub.WatchForAlerts(new HashSet<string> { rig.Cameras.Single() });
        rig.Hub.WatchActivity(true);
        rig.Hub.SuspendForSleep();
        Assert.Empty(rig.Hub.FollowedSites);

        rig.Hub.ResumeAfterWake();
        Assert.True(rig.Hub.IsHeld(rig.Site.Id));
        Assert.Equal(new[] { rig.Site.Id }, rig.Hub.FollowedSites);
        rig.Hub.WatchForAlerts(new HashSet<string>()); // the highlights alone do wait
        Assert.Empty(rig.Hub.FollowedSites);
    }

    // MARK: - Never reached

    [Fact]
    public async Task The_error_clears_by_itself_once_the_network_is_up()
    {
        await using var rig = await Rig.Unreached(panelOpen: true);
        await rig.WaitNumber(1);
        Assert.Single(rig.Hub.SiteIssues);

        // The error must not blink with every attempt.
        var changes = new List<string?>();
        rig.Hub.PropertyChanged += (_, e) => { lock (changes) changes.Add(e.PropertyName); };
        for (var attempt = 2; attempt <= 6; attempt++)
        {
            rig.Waits.Finish();
            await rig.WaitNumber(attempt);
        }
        Assert.Equal(new double[] { 1, 2, 4, 8, 16, 30 }, rig.Waits.Delays);
        lock (changes)
        {
            Assert.DoesNotContain(nameof(ProtectHub.IsLoading), changes);
            Assert.DoesNotContain(nameof(ProtectHub.SiteIssues), changes);
        }

        Rig.Online(rig.Home);
        rig.Waits.Finish();
        await rig.Until("cameras", () => rig.Hub.Cameras.Count == 1);
        await rig.Until("no issue", () => rig.Hub.SiteIssues.Count == 0);
        await Rig.Settle();
        Assert.Equal(6, rig.Waits.Delays.Length);
        Assert.Empty(rig.Reconnected); // nothing was held
    }

    [Fact]
    public async Task Retry_during_a_quiet_attempt_shows_the_spinner()
    {
        await using var rig = await Rig.Unreached(panelOpen: true);
        await rig.WaitNumber(1);
        var asked = Rig.Asked(rig.Home);
        using var gate = new ManualResetEventSlim(false);
        var arrived = 0;
        rig.Home.Override = _ => { Interlocked.Increment(ref arrived); gate.Wait(); return null; };
        rig.Waits.Finish();
        await rig.Until("quiet attempt", () => Volatile.Read(ref arrived) == 1);
        Assert.False(rig.Hub.IsLoading);

        var retry = rig.Hub.FetchCamerasAsync(forced: true);
        await rig.Until("spinner", () => rig.Hub.IsLoading);
        gate.Set();
        await retry;
        Assert.False(rig.Hub.IsLoading);
        Assert.Equal(asked + 1, Rig.Asked(rig.Home)); // joined, not asked again
        Assert.Equal(new[] { "i1" }, rig.Cameras);
    }

    [Fact]
    public async Task Opening_the_panel_does_not_sit_out_a_long_wait()
    {
        await using var rig = await Rig.Unreached(panelOpen: false);
        rig.Hub.NeedCamerasInBackground(id => id == rig.Site.Id);
        for (var n = 1; n <= 4; n++)
        {
            await rig.WaitNumber(n);
            if (n < 4) rig.Waits.Finish();
        }
        rig.Hub.IsPanelOpen = true;
        await rig.WaitNumber(5);
        Assert.Equal(new double[] { 1, 2, 4, 8, 1 }, rig.Waits.Delays);
    }

    [Fact]
    public async Task With_the_panel_closed_only_somebody_who_needs_cameras_keeps_asking()
    {
        await using var rig = await Rig.Unreached(panelOpen: false);
        await Rig.Settle();
        Assert.Empty(rig.Waits.Delays);

        var needed = true;
        rig.Hub.NeedCamerasInBackground(_ => Volatile.Read(ref needed));
        await rig.WaitNumber(1);
        Volatile.Write(ref needed, false);
        rig.Hub.RecheckBackgroundNeeds();
        var asked = Rig.Asked(rig.Home);
        rig.Waits.Finish();
        await Rig.Settle();
        Assert.Equal(asked, Rig.Asked(rig.Home));

        Volatile.Write(ref needed, true);
        rig.Hub.RecheckBackgroundNeeds();
        await rig.WaitNumber(2);
        Rig.Online(rig.Home);
        rig.Waits.Finish();
        await rig.Until("cameras", () => rig.Hub.Cameras.Count == 1);
    }

    /// <summary>An alert names its camera and needs its site, so the list can't wait for the panel.</summary>
    [Fact]
    public async Task An_alerting_camera_that_no_site_lists_yet_keeps_asking()
    {
        await using var rig = await Rig.Unreached(panelOpen: false);
        rig.Hub.WatchForAlerts(new HashSet<string> { "i1" });
        await rig.WaitNumber(1);
        rig.Hub.WatchForAlerts(new HashSet<string>()); // paused
        var asked = Rig.Asked(rig.Home);
        rig.Waits.Finish();
        await Rig.Settle();
        Assert.Equal(asked, Rig.Asked(rig.Home));

        rig.Hub.WatchForAlerts(new HashSet<string> { "i1" });
        await rig.WaitNumber(2);
        Rig.Online(rig.Home);
        rig.Waits.Finish();
        await rig.Until("cameras", () => rig.Hub.Cameras.Count == 1);
    }

    [Fact]
    public async Task A_pinned_window_that_no_site_lists_yet_keeps_asking()
    {
        await using var rig = new Rig();
        rig.Settings.SetPinned("i1");
        Rig.Offline(rig.Home);
        await rig.Hub.FetchCamerasAsync();
        await rig.WaitNumber(1);
        Rig.Online(rig.Home);
        rig.Waits.Finish();
        await rig.Until("cameras", () => rig.Hub.Cameras.Count == 1);
        await Rig.Settle();
        Assert.Single(rig.Waits.Delays);
    }

    [Fact]
    public async Task Closing_the_panel_ends_the_attempts()
    {
        await using var rig = await Rig.Unreached(panelOpen: true);
        await rig.WaitNumber(1);
        var asked = Rig.Asked(rig.Home);
        rig.Hub.IsPanelOpen = false;
        rig.Waits.Finish();
        await Rig.Settle();
        Assert.Equal(asked, Rig.Asked(rig.Home));
        Assert.Single(rig.Waits.Delays);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    public async Task A_rejection_is_not_repeated(int status)
    {
        await using var rig = new Rig();
        Rig.Status(rig.Home, status);
        rig.Hub.IsPanelOpen = true;
        await rig.Hub.FetchCamerasAsync();
        var asked = Rig.Asked(rig.Home);
        await Rig.Settle();
        Assert.Empty(rig.Waits.Delays);
        Assert.Equal(asked, Rig.Asked(rig.Home));
    }

    [Fact]
    public async Task One_site_is_tried_again_while_the_other_plays()
    {
        await using var rig = new Rig(twoSites: true);
        Rig.Offline(rig.Cabin);
        rig.Hub.IsPanelOpen = true;
        await rig.Hub.FetchCamerasAsync();
        await rig.WaitNumber(1);
        Assert.Equal(new[] { "i1" }, rig.Cameras);
        Assert.Equal("Cabin", Assert.Single(rig.Hub.SiteIssues).SiteName);

        Rig.Online(rig.Cabin);
        rig.Waits.Finish();
        await rig.Until("both", () => rig.Cameras.SequenceEqual(new[] { "i1", "b1" }));
        Assert.Equal(1, Rig.Asked(rig.Home));
    }

    [Fact]
    public async Task Without_sleep_an_unreachable_site_drops_out()
    {
        await using var rig = await Rig.Streaming();
        Rig.Offline(rig.Home);
        await rig.Hub.FetchCamerasAsync(forced: true);
        Assert.Empty(rig.Cameras);
        Assert.Single(rig.Hub.SiteIssues);
    }

    [Fact]
    public async Task A_removed_site_is_not_asked_again()
    {
        await using var rig = new Rig(twoSites: true);
        Rig.Offline(rig.Cabin);
        rig.Hub.IsPanelOpen = true;
        await rig.Hub.FetchCamerasAsync();
        await rig.WaitNumber(1);
        var asked = Rig.Asked(rig.Cabin);
        rig.Settings.RemoveSite(rig.Settings.Sites[1].Id);
        rig.Waits.Finish();
        await Rig.Settle();
        Assert.Equal(asked, Rig.Asked(rig.Cabin));
        Assert.Single(rig.Waits.Delays);
    }

    [Fact]
    public void The_waits_double_up_to_their_limit()
    {
        static double[] Delays(int n, int longest)
            => Enumerable.Range(1, n).Select(i => ProtectHub.ReconnectDelay(i, TimeSpan.FromSeconds(longest)).TotalSeconds).ToArray();
        Assert.Equal(new double[] { 1, 2, 4, 8, 10, 10 }, Delays(6, 10));
        Assert.Equal(new double[] { 1, 2, 4, 8, 16, 32, 60, 60 }, Delays(8, 60));
        Assert.Equal(60, ProtectHub.ReconnectDelay(1000, TimeSpan.FromSeconds(60)).TotalSeconds);
    }

    // MARK: - How a fetch ends

    [Theory]
    [InlineData(200, FetchOutcome.Succeeded)]
    [InlineData(503, FetchOutcome.Unreachable)]
    [InlineData(401, FetchOutcome.Rejected)]
    public async Task The_outcome_says_whether_asking_again_makes_sense(int status, FetchOutcome expected)
    {
        await using var console = new FakeProtectConsole();
        if (status != 200) Rig.Status(console, status);
        var (service, _) = console.NewService();
        using var owned = service;
        Assert.Null(service.LastFetchOutcome);
        await service.FetchCamerasAsync();
        Assert.Equal(expected, service.LastFetchOutcome);
    }

    [Fact]
    public async Task A_console_that_is_not_there_is_unreachable_and_one_not_set_up_is_not_asked()
    {
        var console = new FakeProtectConsole();
        var (service, site) = console.NewService();
        using var owned = service;
        await console.DisposeAsync(); // nothing listens there any more
        await service.FetchCamerasAsync();
        Assert.Equal(FetchOutcome.Unreachable, service.LastFetchOutcome);
        site.ApiKey = "";
        await service.FetchCamerasAsync();
        Assert.Equal(FetchOutcome.Rejected, service.LastFetchOutcome);
    }

    [Fact]
    public void Only_failures_of_the_network_or_a_busy_console_pass_by_themselves()
    {
        Assert.True(ControllerErrors.IsTransient(new HttpRequestException("no route")));
        Assert.True(ControllerErrors.IsTransient(new TaskCanceledException()));
        Assert.True(ControllerErrors.IsTransient(new ProtectService.ApiException(429, "")));
        Assert.True(ControllerErrors.IsTransient(new ProtectService.ApiException(502, "")));
        Assert.False(ControllerErrors.IsTransient(new ProtectService.ApiException(401, "")));
        Assert.False(ControllerErrors.IsTransient(new System.Text.Json.JsonException()));
    }
}
