using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using QuickProtect.App.Platform;
using QuickProtect.App.Services;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using QuickProtect.Core.Tests;
using Xunit;
using static QuickProtect.App.Tests.ViewModelHarness;
using Loc = QuickProtect.App.Localization.Loc;

namespace QuickProtect.App.Tests;

/// <summary>Records what the app would have shown, and clicks on it.</summary>
internal sealed class FakeNotifier : IAlertNotifier
{
    public NotificationAccess Access { get; private set; } = NotificationAccess.Unknown;
    public event Action? AccessChanged;
    public event Action<AlertLink>? Clicked;
    public List<AlertNotice> Posted { get; } = new();
    public int Refreshes { get; private set; }
    public bool HasSystemSettings { get; init; }
    public int SettingsOpened { get; private set; }

    public void Report(NotificationAccess access)
    {
        Access = access;
        AccessChanged?.Invoke();
    }

    public void Click(AlertLink link) => Clicked?.Invoke(link);
    public int Forgotten { get; private set; }
    public Task RefreshAccessAsync() { Refreshes++; return Task.CompletedTask; }
    public Task ForgetAsync() { Forgotten++; return Task.CompletedTask; }
    public Task PostAsync(AlertNotice notice) { Posted.Add(notice); return Task.CompletedTask; }
    public void OpenSystemSettings() => SettingsOpened++;
    public void Dispose() { }
}

/// <summary>From a detection on the console's event feed to the notification, and from a click to where it leads.</summary>
public class AlertControllerTests
{
    private sealed class Setup : IDisposable
    {
        private const string Events = "GET /proxy/protect/integration/v1/subscribe/events";
        private readonly BlockingCollection<string> _messages = new();
        private readonly CancellationTokenSource _over = new();

        public Setup(Action<Setup>? before = null, bool fetch = true)
        {
            Harness = new ViewModelHarness(fetch: false);
            Harness.Console.Override = r => r.Route switch
            {
                Events => new FakeResponse(101),
                "GET /proxy/protect/integration/v1/cameras/cam1/snapshot" => new FakeResponse(200, "still", "image/jpeg"),
                _ => null
            };
            Harness.Console.Controller.OnWebSocket = async (_, socket) =>
            {
                // Ends with its connection: otherwise it would take the next one's first message.
                using var gone = CancellationTokenSource.CreateLinkedTokenSource(_over.Token);
                var reading = EndWithConnection(socket, gone);
                try
                {
                    while (true)
                        await socket.SendAsync(Encoding.UTF8.GetBytes(await Task.Run(() => _messages.Take(gone.Token))),
                            WebSocketMessageType.Text, true, CancellationToken.None);
                }
                catch (OperationCanceledException) { /* the connection or the test is over */ }
                await reading;
            };
            if (fetch) Harness.Refetch();
            before?.Invoke(this);
            Live = new LiveAlertManager(Harness.Settings, camera =>
            {
                Windows.Add(new FakeLiveWindow(camera));
                return Windows[^1];
            });
            Alerts = new AlertController(Harness.Settings, Harness.Hub, Notifier, Live,
                new AlertController.Surroundings(InView.Contains, Pinned.Contains, Opened.Add, Urls.Add, () => Sounds++));
        }

        public ViewModelHarness Harness { get; }
        public AppSettings Settings => Harness.Settings;
        public FakeNotifier Notifier { get; } = new();
        public AlertController Alerts { get; }
        public LiveAlertManager Live { get; }
        public List<FakeLiveWindow> Windows { get; } = new();
        public int Sounds { get; private set; }
        public HashSet<string> InView { get; } = new();
        public HashSet<string> Pinned { get; } = new();
        public List<string> Opened { get; } = new();
        public List<string> Urls { get; } = new();

        private static async Task EndWithConnection(WebSocket socket, CancellationTokenSource gone)
        {
            var buffer = new byte[256];
            try
            {
                while ((await socket.ReceiveAsync(buffer, gone.Token)).MessageType != WebSocketMessageType.Close) { }
            }
            catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException) { /* gone as well */ }
            gone.Cancel();
        }

        public void Detect(string camera, string id, string kind = "person")
            => _messages.Add($$"""{"type":"add","item":{"id":"{{id}}","type":"smartDetectZone","device":"{{camera}}","smartDetectTypes":["{{kind}}"]} }""");

        public void End(string camera, string id)
            => _messages.Add($$"""{"type":"update","item":{"id":"{{id}}","type":"smartDetectZone","device":"{{camera}}","smartDetectTypes":["person"],"end":1} }""");

        public void Dispose()
        {
            _over.Cancel();
            Alerts.Dispose();
            Harness.Dispose();
        }
    }

    private static void Watch(Setup s) => s.Settings.SetAlertMode(AlertMode.LiveVideo, ["cam1", "cam2"]);

    [Fact]
    public void A_detection_opens_a_live_window_with_a_sound_and_a_still_image() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        Assert.Equal(0, s.Notifier.Refreshes); // no notifications, so no permission for them
        s.Detect("cam1", "e1");
        PumpUntil(() => s.Windows is [{ Still: not null }]);
        s.Detect("cam1", "e2");
        PumpUntil(() => s.Windows[0].Captions.Count == 2);
        Assert.Equal($"{Loc.Get("Person detected")} · Drive", s.Windows[0].Captions[0]);
        Assert.Equal("still", Encoding.UTF8.GetString(s.Windows[0].Still!));
        Assert.Single(s.Windows);
        Assert.Equal(1, s.Sounds);
        Assert.Empty(s.Notifier.Posted);
    });

    [Fact]
    public void A_camera_on_screen_already_gets_no_live_window() => UiThread.Run(() =>
    {
        using var s = new Setup(s => s.Settings.SetAlertMode(AlertMode.LiveVideo, ["cam1", "cam2", "cam3"]));
        s.Pinned.Add("cam1");
        s.InView.Add("cam2");
        s.Detect("cam1", "a");
        s.Detect("cam2", "b");
        s.Detect("cam3", "c"); // nobody sees this one; once it shows, the others have been through
        PumpUntil(() => s.Windows.Count > 0);
        Assert.Equal("cam3", s.Windows.Single().Camera.Id);
        Assert.Equal(1, s.Sounds);
    });

    private static void OpenLive(Setup s, params string[] cameras)
    {
        foreach (var camera in cameras) s.Detect(camera, $"event of {camera}");
        PumpUntil(() => s.Live.OpenCameras.Count == cameras.Length);
    }

    [Fact]
    public void Live_windows_close_when_switched_off_or_paused() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        OpenLive(s, "cam1", "cam2");
        s.Settings.SetAlertMode(AlertMode.Notification, ["cam1"]);
        Assert.Equal(new[] { "cam2" }, s.Live.OpenCameras);
        s.Settings.AlertsPaused = true;
        Assert.Empty(s.Live.OpenCameras);
        Assert.All(s.Windows, w => Assert.True(w.IsClosed));
    });

    [Fact]
    public void The_button_of_a_live_window_shows_the_camera_in_the_panel() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        OpenLive(s, "cam2");
        s.Windows[0].AskForPanel();
        Assert.Empty(s.Live.OpenCameras);
        Assert.Equal(new[] { "cam2" }, s.Opened);
    });

    [Fact]
    public void A_removed_site_takes_its_live_windows_along() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        OpenLive(s, "cam1");
        s.Settings.AddSite("Cabin");
        s.Settings.RemoveSite(s.Settings.Sites[0].Id);
        PumpUntil(() => s.Windows[0].IsClosed);
        Assert.Empty(s.Live.OpenCameras);
    });

    /// <summary>The camera stays listed and keeps its choice, as it is another site's, too.</summary>
    [Fact]
    public void A_removed_sites_window_closes_also_if_another_site_has_the_camera() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        var twin = s.Settings.AddSite("Twin");
        twin.IpAddress = s.Harness.Site.IpAddress;
        twin.ApiKey = s.Harness.Site.ApiKey;
        s.Harness.Refetch();
        OpenLive(s, "cam1");
        var shown = s.Windows[0].Camera.SiteId;
        s.Settings.RemoveSite(shown);
        PumpUntil(() => s.Windows[0].IsClosed);
        Assert.Equal(AlertMode.LiveVideo, s.Settings.AlertModeFor("cam1"));
    });

    /// <summary>After sleep the streams of a site wait until its console has answered.</summary>
    [Fact]
    public void A_live_window_after_sleep_gets_its_site_asked_with_the_panel_closed() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        var site = s.Harness.Site.Id;
        s.Harness.Hub.SuspendForSleep();
        s.Harness.Hub.ResumeAfterWake();
        PumpFor(TimeSpan.FromMilliseconds(300));
        Assert.True(s.Harness.Hub.IsHeld(site)); // nobody waits for it yet
        OpenLive(s, "cam1");
        PumpUntil(() => !s.Harness.Hub.IsHeld(site));
    });

    [Fact]
    public void The_end_of_a_detection_reaches_its_live_window() => UiThread.Run(() =>
    {
        using var s = new Setup(Watch);
        s.Detect("cam1", "e1");
        PumpUntil(() => s.Windows.Count == 1);
        Assert.Equal(LiveAlertTiming.Maximum, s.Live.StaysFor("cam1"));
        s.End("cam1", "e1");
        PumpUntil(() => s.Live.StaysFor("cam1") == LiveAlertTiming.Minimum);
    });

    private static void Notify(Setup s) => s.Settings.SetAlertMode(AlertMode.Notification, ["cam1"]);

    [Fact]
    public void A_detection_becomes_one_notification_with_a_still_image() => UiThread.Run(() =>
    {
        using var s = new Setup(Notify);
        Assert.Equal(1, s.Notifier.Refreshes);
        s.Detect("cam2", "off"); // alerts are off for it
        s.Detect("cam1", "e1");
        s.Detect("cam1", "e1"); // the same event again
        // One after the other: each alert waits for a picture of its own.
        PumpUntil(() => s.Notifier.Posted.Count >= 1);
        s.Detect("cam1", "e2", "package");
        PumpUntil(() => s.Notifier.Posted.Count >= 2);
        PumpFor(TimeSpan.FromMilliseconds(200));
        Assert.Equal(new[] { "e1", "e2" }, s.Notifier.Posted.Select(n => n.EventId));
        var first = s.Notifier.Posted[0];
        Assert.Equal($"{Loc.Get("Person detected")} · Drive", first.Title);
        Assert.Null(first.Body); // one site: nothing to tell apart
        Assert.True(first.Sound);
        Assert.Equal("still", Encoding.UTF8.GetString(first.Jpeg!));
    });

    [Fact]
    public void A_camera_in_plain_sight_is_not_announced() => UiThread.Run(() =>
    {
        using var s = new Setup(s => s.Settings.SetAlertMode(AlertMode.Notification, ["cam1", "cam2"]));
        s.InView.Add("cam1");
        s.Detect("cam1", "seen");
        s.Detect("cam2", "elsewhere"); // once this one is posted, the first has been through
        PumpUntil(() => s.Notifier.Posted.Count > 0);
        Assert.Equal("elsewhere", s.Notifier.Posted.Single().EventId);
        s.InView.Clear();
        s.Settings.AlertSound = false;
        s.Detect("cam1", "seen"); // still the same event
        s.Detect("cam1", "unseen");
        PumpUntil(() => s.Notifier.Posted.Count > 1);
        Assert.Equal(new[] { ("elsewhere", true), ("unseen", false) }, s.Notifier.Posted.Select(n => (n.EventId, n.Sound)));
    });

    [Fact]
    public void Feeds_run_for_alerts_alone_but_not_while_paused() => UiThread.Run(() =>
    {
        using var s = new Setup();
        void Follows(bool expected) => Assert.Equal(expected, s.Harness.Hub.FollowedSites.Count > 0);
        Follows(false);
        Assert.Equal(0, s.Notifier.Refreshes); // nobody uses notifications yet
        Notify(s);
        Follows(true);
        Assert.Equal(1, s.Notifier.Refreshes);
        s.Settings.AlertsPaused = true;
        Follows(false);
        s.Settings.AlertsPaused = false;
        Follows(true);
        s.Alerts.Dispose();
        s.Settings.SetAlertMode(AlertMode.Off, ["cam1"]);
        Follows(true); // no longer listening; the app is on its way out
    });

    /// <summary>Also at the start: what the last switching-off couldn't delete.</summary>
    [Fact]
    public void Without_a_notifying_camera_the_notifier_keeps_nothing() => UiThread.Run(() =>
    {
        using var s = new Setup();
        Assert.Equal((0, 1), (s.Notifier.Refreshes, s.Notifier.Forgotten));
        Notify(s);
        Assert.Equal((1, 1), (s.Notifier.Refreshes, s.Notifier.Forgotten));
        s.Settings.SetAlertMode(AlertMode.LiveVideo, ["cam1"]);
        Assert.Equal((1, 2), (s.Notifier.Refreshes, s.Notifier.Forgotten));
    });

    /// <summary>The still image takes a moment; what the user decides meanwhile counts.</summary>
    [Fact]
    public void Pausing_while_the_image_is_fetched_stops_the_notification() => UiThread.Run(() =>
    {
        using var s = new Setup(Notify);
        using var asked = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();
        var others = s.Harness.Console.Override!;
        s.Harness.Console.Override = r =>
        {
            if (!r.Path.EndsWith("/snapshot", StringComparison.Ordinal)) return others(r);
            asked.Set();
            answer.Wait(TimeSpan.FromSeconds(10));
            return new FakeResponse(200, "still", "image/jpeg");
        };
        s.Detect("cam1", "e1");
        PumpUntil(() => asked.IsSet);
        s.Settings.AlertsPaused = true;
        answer.Set();
        Pump(s.Alerts.LastNotification);
        Assert.Empty(s.Notifier.Posted);
    });

    // MARK: - Clicks

    private static readonly DateTime Start = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    [Fact]
    public void A_click_shows_the_camera_and_the_button_opens_the_recording() => UiThread.Run(() =>
    {
        using var s = new Setup();
        s.Notifier.Click(new AlertLink("cam1", Start, OpensRecording: false));
        s.Notifier.Click(new AlertLink("cam1", Start, OpensRecording: true));
        PumpUntil(() => s.Urls.Count > 0);
        Assert.Equal(new[] { "cam1" }, s.Opened);
        Assert.Equal(s.Settings.ProtectUrl(ProtectWebPage.Timeline("cam1", Start), s.Harness.Site), s.Urls.Single());
    });

    /// <summary>A click can start the app, and anything on the computer can send such a link.</summary>
    [Fact]
    public void A_recording_waits_for_the_cameras_and_an_unknown_one_opens_nothing() => UiThread.Run(() =>
    {
        using var s = new Setup(fetch: false);
        Assert.Empty(s.Harness.Hub.Cameras);
        Pump(s.Alerts.OpenRecordingAsync(new AlertLink("cam1", Start, true)));
        Assert.Single(s.Urls);
        Pump(s.Alerts.OpenRecordingAsync(new AlertLink("nobody's", Start, true)));
        Assert.Single(s.Urls);
    });
}

/// <summary>Settings > Alerts.</summary>
public class AlertsViewModelTests
{
    private const string Cameras = """
        {"data":[
          {"id":"cam1","name":"Drive","state":"CONNECTED","featureFlags":{"smartDetectTypes":["person","vehicle"],"smartDetectAudioTypes":["alrmSmoke"]}},
          {"id":"cam2","name":"Door","state":"CONNECTED","featureFlags":{"smartDetectTypes":[]}}
        ]}
        """;

    private static AlertCameraViewModel Row(AlertsViewModel vm, string id) => vm.Sites.SelectMany(s => s.Cameras).Single(c => c.Camera.Id == id);
    private static void Settle() => PumpFor(TimeSpan.FromMilliseconds(20));

    [Fact]
    public void A_camera_offers_what_it_detects_and_keeps_what_is_chosen() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras);
        var vm = new AlertsViewModel(h.Hub, h.Settings, null);
        var drive = Row(vm, "cam1");
        Assert.Equal(new[] { ActivityKind.Person, ActivityKind.Vehicle, ActivityKind.Sound, ActivityKind.Motion }, drive.Kinds.Select(k => k.Kind));
        Assert.Equal(0, drive.ModeIndex);
        Assert.False(drive.IsOn);

        drive.ModeIndex = 1;
        Settle();
        Assert.Equal(AlertMode.Notification, h.Settings.AlertModeFor("cam1"));
        Assert.True(drive.IsOn);
        Assert.False(drive.NeverAlerts);
        var person = drive.Kinds[0];
        Assert.True(person.IsChosen);
        foreach (var kind in drive.Kinds) kind.IsChosen = false;
        Settle();
        Assert.True(drive.NeverAlerts);
        person.IsChosen = true;
        Settle();
        Assert.False(drive.NeverAlerts);
        Assert.Contains(ActivityKind.Person, h.Settings.AlertKindsFor(drive.Camera));
        Assert.DoesNotContain(ActivityKind.Vehicle, h.Settings.AlertKindsFor(drive.Camera));
        Assert.Same(drive, Row(vm, "cam1")); // no row is replaced under the user's pointer

        drive.ModeIndex = -1; // a list being refilled
        Assert.Equal(AlertMode.Notification, h.Settings.AlertModeFor("cam1"));
    });

    [Fact]
    public void A_doorbell_offers_ringing_once_it_rang() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras);
        var vm = new AlertsViewModel(h.Hub, h.Settings, null);
        Assert.Equal(new[] { ActivityKind.Motion }, Row(vm, "cam2").Kinds.Select(k => k.Kind));
        h.Settings.NoteRing("cam2");
        Settle();
        Assert.Equal(new[] { ActivityKind.Ring, ActivityKind.Motion }, Row(vm, "cam2").Kinds.Select(k => k.Kind));
    });

    [Fact]
    public void All_cameras_shows_what_they_share_and_off_includes_those_of_a_site_that_is_down() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras);
        h.Settings.SetAlertMode(AlertMode.LiveVideo, ["not listed"]);
        var vm = new AlertsViewModel(h.Hub, h.Settings, null);
        Assert.Equal(-1, vm.CommonModeIndex);
        Assert.True(vm.UsesLiveVideo);
        vm.CommonModeIndex = 2;
        Settle();
        Assert.Equal(2, vm.CommonModeIndex);
        vm.CommonModeIndex = 1; // leaves the one that isn't listed alone
        Assert.Equal(AlertMode.LiveVideo, h.Settings.AlertModeFor("not listed"));
        Assert.Equal(-1, vm.CommonModeIndex);
        vm.CommonModeIndex = 0;
        Settle();
        Assert.Empty(h.Settings.AlertingCameraIds);
        Assert.Equal(0, vm.CommonModeIndex);
        Assert.False(vm.UsesLiveVideo);
    });

    [Fact]
    public void Pause_sound_and_corner_write_through_and_follow_the_tray() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras);
        var vm = new AlertsViewModel(h.Hub, h.Settings, null);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.Equal((false, true, 3), (vm.IsPaused, vm.PlaysSound, vm.CornerIndex));
        vm.CornerIndex = 0;
        vm.PlaysSound = false;
        Assert.Equal((AlertCorner.TopLeft, false), (h.Settings.AlertCorner, h.Settings.AlertSound));
        vm.CornerIndex = -1;
        Assert.Equal(AlertCorner.TopLeft, h.Settings.AlertCorner);
        h.Settings.AlertsPaused = true; // the tray item
        Settle();
        Assert.True(vm.IsPaused);
        Assert.Contains(nameof(vm.IsPaused), raised);
    });

    [Fact]
    public void Several_sites_get_a_card_each() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras);
        var vm = new AlertsViewModel(h.Hub, h.Settings, null);
        Assert.Equal(new[] { Loc.Get("Cameras") }, vm.Sites.Select(s => s.Title));
        h.Site.Name = "Home";
        h.Settings.AddSite("Cabin"); // nothing listed there yet
        PumpUntil(() => vm.Sites.Single().Title == "Home");
        Assert.Equal(2, vm.Sites.Single().Cameras.Count);
    });

    [Fact]
    public void It_says_when_no_notification_can_appear() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras);
        var notifier = new FakeNotifier { HasSystemSettings = true };
        var vm = new AlertsViewModel(h.Hub, h.Settings, notifier);
        notifier.Report(NotificationAccess.TurnedOff);
        Settle();
        Assert.False(vm.HasNotice); // nobody asked for notifications
        vm.RefreshAccess();
        Assert.Equal(0, notifier.Refreshes);

        h.Settings.SetAlertMode(AlertMode.Notification, ["cam1"]);
        Settle();
        Assert.Equal(Loc.Get("Notifications are turned off for QuickProtect, so none can appear."), vm.Notice);
        Assert.Equal(Loc.Get("Open Windows Settings"), vm.NoticeButton);
        vm.ResolveNoticeCommand.Execute(null);
        Assert.Equal((1, 0), (notifier.SettingsOpened, notifier.Refreshes));

        notifier.Report(NotificationAccess.Unavailable);
        Settle();
        Assert.True(vm.HasNotice);
        Assert.Equal(Loc.Get("Retry"), vm.NoticeButton);
        vm.ResolveNoticeCommand.Execute(null);
        Assert.Equal((1, 1), (notifier.SettingsOpened, notifier.Refreshes));

        notifier.Report(NotificationAccess.Allowed);
        Settle();
        Assert.False(vm.HasNotice);
    });
}
