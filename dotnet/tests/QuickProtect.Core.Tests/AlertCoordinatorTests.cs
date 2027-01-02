using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>
/// Which detections become an alert, fed through the same tracker the app uses
/// and with the time passed in. Port of the macOS <c>AlertCoordinatorTests</c>.
/// </summary>
public class AlertCoordinatorTests
{
    private readonly AppSettings _settings = new(new InMemoryPreferences(), new InMemorySecretStore());
    private readonly AlertCoordinator _coordinator;
    private readonly ActivityTracker _tracker = new();
    private readonly List<Camera> _cameras = new() { Cam("door"), Cam("yard"), Cam("quiet") };
    private readonly HashSet<string> _inView = new();
    /// <summary>"camera kind" per alert.</summary>
    private readonly List<string> _alerts = new();
    private readonly List<CameraAlert> _presented = new();
    /// <summary>What asking the sites for their cameras does.</summary>
    private Func<Task> _refresh = () => Task.CompletedTask;
    private int _refreshes;
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public AlertCoordinatorTests()
    {
        _coordinator = new AlertCoordinator(_settings, new AlertCoordinator.Surroundings(
            Camera: id => _cameras.FirstOrDefault(c => c.Id == id),
            RefreshCameras: () => { _refreshes++; return _refresh(); },
            IsInView: _inView.Contains,
            Present: (alert, mode) =>
            {
                Assert.Equal(AlertMode.Notification, mode);
                _alerts.Add($"{alert.Camera.Id} {alert.Kind.RawValue()}");
                _presented.Add(alert);
            }), () => _now);
        _settings.SetAlertMode(AlertMode.Notification, new[] { "door", "yard" });
    }

    private static Camera Cam(string id) => new() { Id = id, Name = id, State = "CONNECTED" };

    private void Send(string id, string? type = "smartDetectZone", string detected = "", string? camera = "door", bool ended = false)
        => Send(new ProtectEvent(id, type, camera, ended) { Detected = detected.Split(',', StringSplitOptions.RemoveEmptyEntries) });

    private void Send(ProtectEvent e)
    {
        if (_tracker.Apply(e, _now) is { } detection) _coordinator.Handle(detection);
    }

    private void AssertAlerts(params string[] expected) => Assert.Equal(expected, _alerts);

    [Fact]
    public void One_alert_per_detection()
    {
        Send("e1"); // announced, not classified yet
        AssertAlerts();
        Send("e1", detected: "person");
        Send("e1", detected: "person,package");
        Send("e1", type: null, camera: null, ended: true);
        AssertAlerts("door person");
        Send("e2", detected: "person"); // somebody else
        AssertAlerts("door person", "door person");
    }

    [Fact]
    public void A_partial_update_that_only_names_the_type_alerts()
    {
        Send("e1");
        Send("e1", type: null, detected: "person", camera: null);
        AssertAlerts("door person");
    }

    [Fact]
    public void An_unclassified_detection_is_not_motion()
    {
        _settings.SetAlertKinds(new[] { ActivityKind.Motion }, "door");
        Send("e1");
        Send("e1", detected: "somethingNew");
        AssertAlerts();
        Send("m1", "motion");
        AssertAlerts("door motion");
    }

    [Fact]
    public void A_chosen_type_named_later_still_alerts()
    {
        _settings.SetAlertKinds(new[] { ActivityKind.Vehicle }, "door");
        Send("e1", detected: "person");
        AssertAlerts();
        Send("e1", detected: "person,licensePlate");
        AssertAlerts("door vehicle");
    }

    [Fact]
    public void Ring_sound_and_package()
    {
        _settings.SetAlertKinds(new[] { ActivityKind.Ring, ActivityKind.Sound, ActivityKind.Package }, "door");
        Send("r", "ring", ended: true); // a ring ends as it starts
        Send("s", "smartAudioDetect", "alrmSmoke");
        Send("p", detected: "package");
        AssertAlerts("door ring", "door sound", "door package");
        Assert.True(_settings.HasRung("door"));
        Assert.False(_settings.HasRung("yard"));
    }

    [Fact]
    public void The_most_urgent_chosen_type_names_the_alert()
    {
        _settings.SetAlertKinds(new[] { ActivityKind.Animal, ActivityKind.Vehicle }, "door");
        Send("e1", detected: "animal,person,vehicle");
        AssertAlerts("door vehicle");
    }

    [Fact]
    public void Cameras_that_are_off_stay_quiet()
    {
        Send("e1", detected: "person", camera: "quiet");
        _settings.SetAlertMode(AlertMode.Off, new[] { "door" });
        Send("e2", detected: "person");
        AssertAlerts();
    }

    [Fact]
    public void An_ended_detection_does_not_come_back()
    {
        Send("e1", detected: "person");
        Send("e1", detected: "person", ended: true);
        _now += TimeSpan.FromSeconds(60); // the tracker has forgotten it
        Send("e1", detected: "person", ended: true);
        Send("e1", detected: "person");
        AssertAlerts("door person");
    }

    [Fact]
    public void A_detection_outliving_the_tracker_stays_one_alert()
    {
        Send("e1", detected: "person");
        _now += ActivityTracker.MaximumDuration + TimeSpan.FromSeconds(1);
        Send("e1", detected: "person");
        AssertAlerts("door person");
    }

    [Fact]
    public void What_happened_while_paused_is_not_made_up_for()
    {
        _settings.AlertsPaused = true;
        Send("e1", detected: "person");
        _settings.AlertsPaused = false;
        Send("e1", detected: "person");
        AssertAlerts();
        Send("e2", detected: "person");
        AssertAlerts("door person");
    }

    /// <summary>
    /// With the panel closed the feed doesn't even run during the pause, so the
    /// first thing heard of the detection is an update after it.
    /// </summary>
    [Fact]
    public void What_began_before_the_feed_ran_is_not_made_up_for()
    {
        _tracker.FeedStart = _now;
        var old = new ProtectEvent("e1", "smartDetectZone", "door") { Detected = new[] { "person" }, StartedAt = _now.AddSeconds(-20) };
        Send(old);
        Send(old with { Ended = true });
        AssertAlerts();
        var began = _now.AddSeconds(1);
        _now = _now.AddSeconds(2);
        Send(new ProtectEvent("e2", "smartDetectZone", "door") { Detected = new[] { "person" }, StartedAt = began });
        AssertAlerts("door person");
        Assert.Equal(began, _presented[0].StartedAt); // where the recording is opened
    }

    [Fact]
    public void A_tile_in_view_is_enough()
    {
        _inView.Add("door");
        Send("e1", detected: "person");
        Send("e2", detected: "person", camera: "yard");
        _inView.Clear(); // closing the panel is no news
        Send("e1", detected: "person");
        AssertAlerts("yard person");
    }

    /// <summary>Like the UI thread: whatever was awaited resumes here, one at a time and in order.</summary>
    private sealed class OneThread : SynchronizationContext
    {
        private readonly Queue<Action> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue(() => d(state));

        public void Run(Action body)
        {
            var outer = Current;
            SetSynchronizationContext(this);
            try
            {
                body();
                while (_queue.TryDequeue(out var next)) next();
            }
            finally
            {
                SetSynchronizationContext(outer);
            }
        }
    }

    [Fact]
    public void An_unknown_camera_is_looked_up_and_alerts_once()
    {
        var thread = new OneThread();
        _settings.SetAlertMode(AlertMode.Notification, new[] { "late" });
        var answer = new TaskCompletionSource();
        _refresh = () => answer.Task;
        thread.Run(() =>
        {
            Send("e1", detected: "person", camera: "late");
            Send("e1", detected: "person", camera: "late");
        });
        AssertAlerts();
        _cameras.Add(Cam("late"));
        thread.Run(answer.SetResult);
        AssertAlerts("late person");
        Assert.Equal(1, _refreshes);
    }

    [Fact]
    public void A_stream_of_events_is_no_stream_of_requests()
    {
        _settings.SetAlertMode(AlertMode.Notification, new[] { "gone" });
        foreach (var id in new[] { "e1", "e2", "e3" }) Send(id, detected: "person", camera: "gone");
        Assert.Equal(1, _refreshes);
        _now += TimeSpan.FromSeconds(31);
        Send("e4", detected: "person", camera: "gone");
        Assert.Equal(2, _refreshes);
        AssertAlerts();
    }

    /// <summary>A search that fails must not take anything down, and the next one still runs.</summary>
    [Fact]
    public void A_failing_search_is_survived()
    {
        _settings.SetAlertMode(AlertMode.Notification, new[] { "gone" });
        _refresh = () => Task.FromException(new InvalidOperationException("no network"));
        Send("e1", detected: "person", camera: "gone");
        Send("e2", detected: "person");
        AssertAlerts("door person");
    }
}
