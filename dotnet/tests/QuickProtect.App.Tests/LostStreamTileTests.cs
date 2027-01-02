using System.Collections.Concurrent;
using QuickProtect.App.Video;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using QuickProtect.Core.Tests;
using Xunit;
using Xunit.Abstractions;
using static QuickProtect.App.Tests.ViewModelHarness;
using static QuickProtect.Core.Tests.FakeProtectConsole;

namespace QuickProtect.App.Tests;

/// <summary>
/// What the user sees of a lost stream, and how panel, hub and streams come
/// back together after sleep: wired here as <c>App</c> does it.
/// </summary>
public class LostStreamTileTests(ITestOutputHelper output)
{
    /// <summary>A stream the test lets play, break or fall silent. One per camera, whatever shows it.</summary>
    private sealed class Stage : IDisposable
    {
        private readonly ManualClock _clock = new();
        private readonly ManualResetEventSlim _end = new(false);
        private volatile string _act = "play";

        public void Play() => _act = "play";
        public void Break() => _act = "break";
        public void FallSilent() => _act = "silent";

        public VideoStreamClient NewClient()
        {
            VideoStreamClient client = null!;
            client = new VideoStreamClient
            {
                Clock = _clock,
                WaitOverride = _ => Thread.Sleep(5),
                SessionOverride = _ =>
                {
                    if (_act == "play") client.PaintForTest();
                    while (!_end.IsSet && _act == "play" && client.State != VideoState.Idle) Thread.Sleep(2);
                    if (_act == "silent")
                    {
                        _clock.Advance(StreamSession.SilenceLimit);
                        VideoStreamClient.CurrentSession.CheckSilence();
                    }
                    return true;
                }
            };
            return client;
        }

        public void Dispose() => _end.Set();
    }

    private void OnUi(Action<Stage> body) => UiThread.Run(() =>
    {
        FfmpegEngine.Initialize();
        if (!FfmpegEngine.IsAvailable)
        {
            output.WriteLine("Skipped: tiles only start with the FFmpeg libraries present.");
            return;
        }
        using var stage = new Stage();
        body(stage);
    });

    private static readonly Camera Front = new() { Id = "cam1", Name = "Front", State = "CONNECTED" };

    [Fact]
    public void A_lost_picture_is_dimmed_and_a_reason_replaces_the_spinner() => OnUi(stage =>
    {
        using var h = new ViewModelHarness();
        using var streams = StreamsFrom(new VideoStreamCoordinatorTests.FakeAllocator(), stage.NewClient);
        using var tile = new CameraTileViewModel(Front, h.Hub, h.Settings);
        _ = tile.StartAsync();
        PumpUntil(() => tile.IsPlaying);
        Assert.False(tile.ShowsStill);

        stage.Break();
        PumpUntil(() => tile.IsStale);
        Assert.True(tile.ShowsStill);
        Assert.True(tile.ShowsStillSpinner);
        Assert.Null(tile.StreamFailure);

        stage.FallSilent();
        PumpUntil(() => tile.StreamFailure != null);
        Assert.Equal(Localization.Loc.Get(VideoStreamClient.SilentMessage), tile.StreamFailure);
        Assert.True(tile.ShowsStill);
        Assert.False(tile.ShowsStillSpinner);

        // Enlarging it shows the same at once.
        using var focused = new CameraTileViewModel(Front, h.Hub, h.Settings);
        focused.SetFocused(true);
        _ = focused.StartAsync();
        Assert.True(focused.ShowsStill);
        Assert.Equal(tile.StreamFailure, focused.StreamFailure);

        stage.Play();
        PumpUntil(() => tile.IsPlaying && focused.IsPlaying);
        Assert.False(tile.ShowsStill || focused.ShowsStill);
        Assert.Null(tile.StreamFailure);
    });

    /// <summary>It sends detections, so it is there, whatever the camera list said last.</summary>
    [Fact]
    public void The_tile_of_an_alert_plays_medium_also_for_a_camera_listed_as_offline() => OnUi(stage =>
    {
        using var h = new ViewModelHarness();
        var console = new VideoStreamCoordinatorTests.FakeAllocator();
        using var streams = StreamsFrom(console, stage.NewClient);
        var offline = new Camera { Id = "cam1", Name = "Front", State = "DISCONNECTED" };
        using var tile = new CameraTileViewModel(offline, h.Hub, h.Settings, pinned: true, alert: true);
        _ = tile.StartAsync();
        PumpUntil(() => tile.IsPlaying);
        tile.Stop();
        PumpUntil(() => console.Snapshot().Length >= 2);
        Assert.Equal(new[] { "create-pinned cam1 medium", "release-pinned cam1 medium" }, console.Snapshot());

        // The next alert: what is left of this one is dimmed at once.
        stage.Break();
        using var next = new CameraTileViewModel(offline, h.Hub, h.Settings, pinned: true, alert: true);
        _ = next.StartAsync();
        Assert.True(next.IsStale);
        stage.Play();
        PumpUntil(() => next.IsPlaying);
        Assert.False(next.IsStale);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_picture_from_last_time_is_dimmed_if_the_stream_does_not_start_soon(bool pinned) => OnUi(stage =>
    {
        using var h = new ViewModelHarness();
        using var streams = StreamsFrom(new VideoStreamCoordinatorTests.FakeAllocator(), stage.NewClient);
        using var tile = new CameraTileViewModel(Front, h.Hub, h.Settings, pinned);
        _ = tile.StartAsync();
        PumpUntil(() => tile.IsPlaying);
        tile.Stop();
        Assert.False(tile.ShowsStill);

        stage.Break();
        _ = tile.StartAsync();
        Assert.False(tile.ShowsStill); // most streams are there in a moment
        PumpUntil(() => tile.ShowsStill, 3000);
        stage.Play();
        PumpUntil(() => tile.IsPlaying);
        Assert.False(tile.ShowsStill);
    });

    [Fact]
    public void The_status_pill_leaves_out_lost_streams_until_they_are_back() => OnUi(stage =>
    {
        using var h = new ViewModelHarness(CameraList(("cam1", "Front", "CONNECTED"), ("cam2", "Yard", "CONNECTED"), ("cam3", "Shed", "DISCONNECTED")));
        using var streams = StreamsFrom(new VideoStreamCoordinatorTests.FakeAllocator(), stage.NewClient);
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.PanelShown();
        // Streams that only begin are no trouble.
        Assert.Equal((2, false), (vm.StreamCount, vm.HasTrouble));
        PumpUntil(() => vm.Tiles.Count(t => t.IsPlaying) == 2);
        Assert.Equal((2, false), (vm.StreamCount, vm.HasTrouble));

        stage.Break();
        PumpUntil(() => vm.StreamCount == 0);
        Assert.True(vm.HasTrouble);
        Assert.Contains("0", vm.StreamCountLabel);
        stage.FallSilent();
        PumpUntil(() => vm.Tiles.Count(t => t.StreamFailure != null) == 2);
        Assert.Equal((0, true), (vm.StreamCount, vm.HasTrouble));

        stage.Play();
        PumpUntil(() => vm.Tiles.Count(t => t.IsPlaying) == 2);
        Assert.Equal((2, false), (vm.StreamCount, vm.HasTrouble));
    });

    [Fact]
    public void A_stream_that_never_opens_is_lost_to_the_status_pill_too() => OnUi(stage =>
    {
        using var h = new ViewModelHarness();
        using var streams = StreamsFrom(new VideoStreamCoordinatorTests.FakeAllocator(), stage.NewClient);
        stage.Break(); // before the view model, which starts the streams
        using var vm = new MainViewModel(h.Hub, h.Settings);
        var cameras = vm.Tiles.Count;
        vm.PanelShown();
        PumpUntil(() => vm.StreamCount == 0);
        Assert.True(vm.HasTrouble);
        Assert.All(vm.Tiles, t => Assert.True(t.IsLoading)); // nothing to show but that it tries

        // Enlarging one doesn't make it look new.
        using var focused = new CameraTileViewModel(vm.Tiles[0].Camera, h.Hub, h.Settings);
        focused.SetFocused(true);
        _ = focused.StartAsync();
        Assert.True(focused.IsStreamLost);

        stage.Play();
        PumpUntil(() => vm.Tiles.All(t => t.IsPlaying));
        Assert.Equal((cameras, false), (vm.StreamCount, vm.HasTrouble));
    });

    [Fact]
    public void A_camera_that_comes_back_online_starts_by_itself() => OnUi(stage =>
    {
        using var h = new ViewModelHarness(CameraList(("cam1", "Front", "CONNECTED"), ("cam2", "Yard", "DISCONNECTED")));
        using var streams = StreamsFrom(new VideoStreamCoordinatorTests.FakeAllocator(), stage.NewClient);
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.PanelShown();
        var yard = vm.Tiles.Single(t => t.Camera.Id == "cam2");
        PumpUntil(() => vm.Tiles[0].IsPlaying);
        Assert.False(yard.IsStarted);
        h.Console.IntegrationBody = CameraList(("cam1", "Front", "CONNECTED"), ("cam2", "Yard", "CONNECTED"));
        h.Refetch();
        PumpUntil(() => yard.IsPlaying);

        // Not behind a closed panel.
        vm.PanelHidden();
        vm.StopAll();
        h.Console.IntegrationBody = CameraList(("cam1", "Front", "CONNECTED"), ("cam2", "Yard", "DISCONNECTED"));
        h.Refetch();
        h.Console.IntegrationBody = CameraList(("cam1", "Front", "CONNECTED"), ("cam2", "Yard", "CONNECTED"));
        h.Refetch();
        PumpFor(TimeSpan.FromMilliseconds(200));
        Assert.False(yard.IsStarted);
    });

    [Fact]
    public void The_panel_says_when_somebody_waits_for_cameras() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness();
        using var vm = new MainViewModel(h.Hub, h.Settings);
        Assert.False(h.Hub.IsPanelOpen);
        vm.PanelShown();
        Assert.True(h.Hub.IsPanelOpen);
        vm.PanelHidden();
        Assert.False(h.Hub.IsPanelOpen);
    });

    [Fact]
    public void After_sleep_grid_and_pinned_window_wait_for_the_console_and_start_again() => OnUi(stage =>
    {
        using var h = new ViewModelHarness();
        var allocator = new VideoStreamCoordinatorTests.FakeAllocator();
        using var streams = StreamsFrom(allocator, stage.NewClient, h.Hub.IsHeld);
        h.Hub.SiteReconnected += (_, id) => streams.Coordinator.Resume(id);
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.PanelShown();
        using var pin = new CameraTileViewModel(h.Hub.Cameras[0], h.Hub, h.Settings, pinned: true);
        h.Settings.SetPinned(pin.Camera.Id);
        _ = pin.StartAsync();
        PumpUntil(() => pin.IsPlaying && vm.Tiles.All(t => t.IsPlaying));

        int Creates() => allocator.Snapshot().Count(c => c.StartsWith("create"));
        int Releases() => allocator.Snapshot().Count(c => c.StartsWith("release"));
        var (started, cameras) = (Creates(), vm.Tiles.ToList());
        h.Hub.SuspendForSleep();
        streams.Coordinator.EndHeldStreams();
        Assert.Equal(started, Releases()); // every stream is given back
        PumpUntil(() => pin.IsStale && vm.Tiles.All(t => t.IsStale));

        // Awake, but the network isn't.
        h.Console.Override = _ => new FakeResponse(503);
        h.Hub.ResumeAfterWake();
        PumpFor(TimeSpan.FromMilliseconds(600));
        Assert.Equal(started, Creates());
        Assert.Equal(cameras, vm.Tiles);
        Assert.Null(vm.ErrorMessage);
        Assert.DoesNotContain(h.Console.Controller.Requests, r => r.Path.Contains("snapshot"));

        h.Console.Override = null;
        PumpUntil(() => pin.IsPlaying && vm.Tiles.All(t => t.IsPlaying));
        Assert.Equal(started * 2, Creates());
        Assert.False(pin.ShowsStill);
    });
}
