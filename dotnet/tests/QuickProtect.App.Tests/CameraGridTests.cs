using System.Collections.Concurrent;
using QuickProtect.App.Video;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;
using Xunit.Abstractions;
using static QuickProtect.App.Tests.ViewModelHarness;

namespace QuickProtect.App.Tests;

/// <summary>
/// The camera overview in the panel's view model: where tiles go in each
/// layout, how the panel is shaped after them, which quality they stream at,
/// and that all of it follows the settings while the panel is open.
/// </summary>
public class CameraGridTests(ITestOutputHelper output)
{
    private static string Cameras(int count)
        => CameraList(Enumerable.Range(1, count).Select(i => ($"cam{i}", $"Camera {i}", "CONNECTED")).ToArray());

    private static CameraTileViewModel Tile(MainViewModel vm, string id) => vm.Tiles.Single(t => t.Camera.Id == id);
    private static double Area(CameraTileViewModel t) => t.TileWidth * t.TileHeight;

    private static void AssertAllVisible(MainViewModel vm, double width, double height)
    {
        Assert.False(vm.GridScrolls);
        Assert.All(vm.Tiles, t =>
        {
            Assert.True(t.TileWidth > 0 && t.TileHeight > 0);
            Assert.True(t.TileX >= 0 && t.TileX + t.TileWidth <= width + 0.01, $"{t.Name} leaves the grid sideways");
            Assert.True(t.TileY >= 0 && t.TileY + t.TileHeight <= height + 0.01, $"{t.Name} leaves the grid at the bottom");
        });
    }

    /// <summary>The report this feature came from: four cameras, no setup, all of them large.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(12)]
    public void By_default_every_camera_is_visible(int count) => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(count));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        Assert.Equal(GridMode.Fit, vm.GridMode);
        foreach (var (width, height) in new[] { (760.0, 467.0), (1920.0, 1080.0), (1080.0, 1920.0) })
        {
            vm.SetGridViewport(width, height, 1);
            AssertAllVisible(vm, width, height);
        }
        if (count != 4) return;
        vm.SetGridViewport(1920, 1080, 1);
        Assert.True(vm.Tiles.Sum(Area) > 0.95 * 1920 * 1080);
    });

    [Fact]
    public void A_layout_change_reaches_the_open_grid() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(4));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.SetGridViewport(1200, 800, 1);
        var shapeChanges = 0;
        vm.GridShapeChanged += (_, _) => shapeChanges++;

        h.Settings.SetGridMode(GridMode.Featured); // as the settings window does
        PumpUntil(() => vm.GridMode == GridMode.Featured);
        Assert.Equal("cam1", vm.LargeCameraId);
        Assert.All(vm.Tiles.Skip(1), t => Assert.True(Area(Tile(vm, "cam1")) > Area(t)));
        Assert.True(shapeChanges > 0);

        vm.ShowAsLargeCamera(Tile(vm, "cam3"));
        PumpUntil(() => vm.LargeCameraId == "cam3");
        Assert.All(vm.Tiles.Where(t => t.Camera.Id != "cam3"), t => Assert.True(Area(Tile(vm, "cam3")) > Area(t)));

        vm.SetGridMode(GridMode.Custom);
        PumpUntil(() => vm.GridMode == GridMode.Custom);
        Assert.Null(vm.LargeCameraId);
        var before = Tile(vm, "cam2").TileWidth;
        vm.SetTileSize(Tile(vm, "cam2"), AppSettings.CameraSize.Large);
        PumpUntil(() => Tile(vm, "cam2").TileWidth > before * 1.9);
    });

    [Fact]
    public void A_learned_picture_shape_moves_the_tiles_and_a_hidden_camera_makes_room() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(2));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.SetGridViewport(1000, 600, 1);

        h.Settings.CacheVideoDimensions(1200, 1600, "cam2"); // a doorbell
        PumpUntil(() => Tile(vm, "cam2").TileHeight > Tile(vm, "cam2").TileWidth);
        AssertAllVisible(vm, 1000, 600);

        h.Settings.SetHidden(true, "cam2"); // from the settings window
        PumpUntil(() => vm.Tiles.Count == 1);
        Assert.Equal(1000, Tile(vm, "cam1").TileWidth, tolerance: 6);
    });

    [Fact]
    public void Dragging_onto_the_large_camera_trades_places_with_it() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(4));
        h.Settings.SetGridMode(GridMode.Featured);
        using var vm = new MainViewModel(h.Hub, h.Settings);
        Pump(Task.CompletedTask);

        vm.MoveTile(Tile(vm, "cam3"), Tile(vm, "cam1"));
        PumpUntil(() => vm.LargeCameraId == "cam3");
        vm.MoveTile(Tile(vm, "cam3"), Tile(vm, "cam2")); // away from the large place
        PumpUntil(() => vm.LargeCameraId == "cam2");
        Assert.Equal(new[] { "cam1", "cam2", "cam3", "cam4" }, vm.Tiles.Select(t => t.Camera.Id));
    });

    [Fact]
    public void A_search_result_fills_the_grid_but_keeps_the_panel_and_the_layout() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(9));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.SetGridViewport(1200, 700, 1);
        var panel = vm.ShapedPanelSize(new GridSize(1200, 753), 53, new GridSize(400, 300));
        var before = Area(Tile(vm, "cam5"));

        vm.SearchQuery = "camera 5";
        Assert.True(Area(Tile(vm, "cam5")) > before * 4);
        Assert.Equal(0, Tile(vm, "cam1").TileWidth);
        Assert.Equal(panel, vm.ShapedPanelSize(new GridSize(1200, 753), 53, new GridSize(400, 300)));

        // Out of sight in fullscreen, where a filter would look like missing cameras.
        vm.IsFullscreen = true;
        Assert.Equal("", vm.SearchQuery);
        Assert.Equal(before, Area(Tile(vm, "cam1")), precision: 3);
    });

    [Fact]
    public void The_panel_takes_the_shape_of_the_grid_unless_turned_off() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(4));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        var (requested, minimum) = (new GridSize(1000, 900), new GridSize(400, 300));

        var shaped = vm.ShapedPanelSize(requested, 53, minimum);
        Assert.Equal(1000, shaped.Width, tolerance: 1);
        Assert.Equal(53 + 1000 * 9 / 16.0, shaped.Height, tolerance: 8);
        // Never larger than asked, and stable.
        Assert.Equal(shaped, vm.ShapedPanelSize(shaped, 53, minimum));

        h.Settings.ShapePanelToGrid = false;
        Assert.Equal(requested, vm.ShapedPanelSize(requested, 53, minimum));
        h.Settings.ShapePanelToGrid = true;
        h.Settings.SetGridMode(GridMode.Custom);
        Assert.Equal(requested, vm.ShapedPanelSize(requested, 53, minimum));
    });

    [Fact]
    public void A_profile_switch_brings_its_own_layout() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(4));
        h.Settings.SetGridMode(GridMode.Featured);
        using var vm = new MainViewModel(h.Hub, h.Settings);
        vm.IsFullscreen = true;
        vm.SaveCurrentViewAsProfile("Second");
        PumpUntil(() => vm.ProfileNames.Count == 2);
        vm.SetGridMode(GridMode.Fit);
        PumpUntil(() => vm.GridMode == GridMode.Fit);

        vm.SelectedProfileIndex = 0;
        PumpUntil(() => vm.GridMode == GridMode.Featured);
        Assert.True(vm.IsFullscreen);
    });

    [Fact]
    public void The_fullscreen_header_hides_until_it_is_asked_for() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(1));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        Assert.True(vm.HeaderVisible);
        vm.IsFullscreen = true;
        Assert.False(vm.HeaderVisible);
        vm.FullscreenHeaderVisible = true;
        Assert.True(vm.HeaderVisible);
        vm.IsFullscreen = false;
        Assert.True(vm.HeaderVisible);
        vm.IsFullscreen = true;
        Assert.False(vm.HeaderVisible);
    });

    // MARK: - Quality

    private sealed class RecordingAllocator : IStreamAllocator
    {
        public readonly ConcurrentQueue<(string Call, long At)> Calls = new();
        public string[] Of(string cameraId) => Calls.Select(c => c.Call).Where(c => c.StartsWith(cameraId + " ")).ToArray();

        public Task<(string url, string quality)?> CreateRtspStreamUrlAsync(Camera camera, string quality)
        {
            Calls.Enqueue(($"{camera.Id} {quality}", Environment.TickCount64));
            return Task.FromResult<(string url, string quality)?>(($"rtsps://console/{camera.Id}-{quality}", quality));
        }
        public Task<(string url, string quality)?> CreatePinnedStreamUrlAsync(Camera camera, string quality)
            => CreateRtspStreamUrlAsync(camera, quality);
        public void ReleaseStream(string cameraId, string quality) => Calls.Enqueue(($"{cameraId} -{quality}", Environment.TickCount64));
        public void ReleasePinnedStream(string cameraId, string quality) => ReleaseStream(cameraId, quality);
    }

    /// <summary>Runs <paramref name="body"/> with quick quality switches, if this machine has the video libraries.</summary>
    private void WithStreams(int cameras, Action<ViewModelHarness, MainViewModel, RecordingAllocator> body) => UiThread.Run(() =>
    {
        FfmpegEngine.Initialize();
        if (!FfmpegEngine.IsAvailable)
        {
            output.WriteLine("Skipped: tiles only start with the FFmpeg libraries present.");
            return;
        }
        var (delay, interval) = (CameraTileViewModel.SwitchDelay, CameraTileViewModel.SwitchInterval);
        var allocator = new RecordingAllocator();
        using var streams = StreamsFrom(allocator);
        CameraTileViewModel.SwitchDelay = TimeSpan.FromMilliseconds(100);
        CameraTileViewModel.SwitchInterval = TimeSpan.FromMilliseconds(100);
        try
        {
            using var h = new ViewModelHarness(Cameras(cameras));
            using var vm = new MainViewModel(h.Hub, h.Settings);
            PumpUntil(() => vm.Tiles.All(t => allocator.Of(t.Camera.Id).Contains($"{t.Camera.Id} low")));
            body(h, vm, allocator);
        }
        finally
        {
            (CameraTileViewModel.SwitchDelay, CameraTileViewModel.SwitchInterval) = (delay, interval);
        }
    });

    [Fact]
    public void Larger_tiles_switch_to_a_better_quality_one_after_the_other() => WithStreams(4, (h, vm, allocator) =>
    {
        vm.SetGridViewport(1920, 1080, 1);
        PumpUntil(() => allocator.Calls.Count(c => c.Call.EndsWith(" medium")) == 4);
        var times = allocator.Calls.Where(c => c.Call.EndsWith(" medium")).Select(c => c.At).ToList();
        Assert.All(times.Zip(times.Skip(1)), p => Assert.True(p.Second - p.First >= 40, $"only {p.Second - p.First} ms apart"));
        // Asked once each, and that is it.
        PumpFor(TimeSpan.FromMilliseconds(700));
        Assert.Equal(4, allocator.Calls.Count(c => c.Call.EndsWith(" medium")));
    });

    [Fact]
    public void A_size_that_changes_back_costs_no_request() => WithStreams(2, (h, vm, allocator) =>
    {
        vm.SetGridViewport(1920, 1080, 1);
        vm.SetGridViewport(760, 467, 1);
        PumpFor(TimeSpan.FromMilliseconds(600));
        Assert.DoesNotContain(allocator.Calls, c => c.Call.EndsWith(" medium"));
    });

    [Fact]
    public void A_look_at_one_camera_leaves_the_others_alone_and_returns_to_the_grid_quality() => WithStreams(4, (h, vm, allocator) =>
    {
        vm.Focus(Tile(vm, "cam2").Camera);
        PumpUntil(() => allocator.Of("cam2").Contains("cam2 high"));
        // The panel grows meanwhile (fullscreen); nobody sees the tiles.
        vm.SetGridViewport(1920, 1080, 1);
        PumpFor(TimeSpan.FromMilliseconds(600));
        Assert.All(new[] { "cam1", "cam3", "cam4" }, id => Assert.Equal(new[] { $"{id} low" }, allocator.Of(id)));

        vm.SetGridViewport(760, 467, 1);
        vm.ExitFocus();
        PumpUntil(() => allocator.Of("cam2").Contains("cam2 -high"));
        PumpFor(TimeSpan.FromMilliseconds(400));
        Assert.All(new[] { "cam1", "cam3", "cam4" }, id => Assert.Equal(new[] { $"{id} low" }, allocator.Of(id)));
        Assert.Equal("cam2 low", allocator.Of("cam2").Last(c => !c.Contains('-')));
    });

    /// <summary>The panel grew for good while a camera was enlarged: every tile switches, in turns.</summary>
    [Fact]
    public void Leaving_a_camera_does_not_switch_all_tiles_at_once() => WithStreams(4, (h, vm, allocator) =>
    {
        vm.Focus(Tile(vm, "cam1").Camera);
        vm.SetGridViewport(1920, 1080, 1);
        PumpFor(TimeSpan.FromMilliseconds(400));
        vm.ExitFocus();
        bool Medium(string id) => allocator.Of(id).Contains($"{id} medium");
        PumpUntil(() => Medium("cam2") && Medium("cam3") && Medium("cam4"));
        var times = allocator.Calls.Where(c => c.Call.EndsWith(" medium") && !c.Call.StartsWith("cam1")).Select(c => c.At).ToList();
        Assert.All(times.Zip(times.Skip(1)), p => Assert.True(p.Second - p.First >= 40, $"only {p.Second - p.First} ms apart"));
    });

    /// <summary>A panel closed on an enlarged camera reopens there; the grid behind it was never started.</summary>
    [Fact]
    public void Leaving_a_camera_the_panel_reopened_with_starts_the_grid() => WithStreams(3, (h, vm, allocator) =>
    {
        vm.Focus(Tile(vm, "cam1").Camera);
        vm.PanelHidden();
        vm.StopAll(); // the keep-alive ran out
        vm.PanelShown();
        Assert.All(vm.Tiles, t => Assert.False(t.IsStarted));
        vm.ExitFocus(); // Esc, or the wall monitor taking over
        PumpUntil(() => vm.Tiles.All(t => t.IsStarted));
    });

    /// <summary>…and its own tile takes over the running stream instead of stopping it and asking for a new one.</summary>
    [Fact]
    public void The_camera_left_keeps_its_stream() => WithStreams(3, (h, vm, allocator) =>
    {
        h.Settings.SetStreamQuality(StreamQuality.High, "cam3"); // enlarged or not
        vm.Focus(Tile(vm, "cam3").Camera);
        PumpUntil(() => allocator.Of("cam3").Contains("cam3 -low")); // the switch is through
        vm.PanelHidden();
        vm.StopAll();
        vm.PanelShown();
        PumpUntil(() => allocator.Of("cam3").LastOrDefault() == "cam3 high");
        var before = allocator.Of("cam3").ToList();
        vm.ExitFocus();
        PumpUntil(() => vm.Tiles.All(t => t.IsStarted));
        PumpFor(TimeSpan.FromMilliseconds(400));
        Assert.Equal(before, allocator.Of("cam3"));
    });

    /// <summary>The console takes 10 requests a second.</summary>
    [Fact]
    public void A_full_grid_does_not_start_all_at_once() => WithStreams(8, (_, _, allocator) =>
    {
        var times = allocator.Calls.Where(c => c.Call.EndsWith(" low")).Select(c => c.At).ToList();
        Assert.Equal(8, times.Count);
        Assert.True(times[^1] - times[0] >= 400, $"8 requests within {times[^1] - times[0]} ms");
    });

    [Fact]
    public void An_explicit_quality_ignores_the_tile_size() => WithStreams(1, (h, vm, allocator) =>
    {
        h.Settings.SetStreamQuality(StreamQuality.Low, "cam1");
        vm.SetGridViewport(1920, 1080, 1);
        PumpFor(TimeSpan.FromMilliseconds(500));
        Assert.Equal(new[] { "cam1 low" }, allocator.Of("cam1"));
    });

    // MARK: - Motion

    /// <summary>Tiles glide to another arrangement, but follow the panel's edge without delay.</summary>
    [Fact]
    public void Only_another_arrangement_glides() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(4));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        PumpFor(TimeSpan.FromMilliseconds(50));
        var placed = new List<bool>();
        vm.TilesPlaced += placed.Add;

        vm.SetGridViewport(900, 600, 1);
        Assert.Equal([false], placed);

        placed.Clear();
        vm.SetGridMode(GridMode.Featured);
        PumpUntil(() => placed.Contains(true));

        placed.Clear();
        vm.ShowAsLargeCamera(Tile(vm, "cam3"));
        PumpUntil(() => placed.Contains(true));

        placed.Clear();
        vm.SearchQuery = Tile(vm, "cam2").Name;
        Assert.Equal([true], placed);

        placed.Clear();
        vm.SetGridViewport(700, 600, 1);
        Assert.Equal([false], placed);
    });

    /// <summary>Moving an entry of the list the view shows would rebuild its video surface, in the middle of a drag.</summary>
    [Fact]
    public void Reordering_keeps_the_views() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(4));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        var changes = 0;
        vm.TileViews.CollectionChanged += (_, _) => changes++;
        vm.MoveTile(Tile(vm, "cam1"), Tile(vm, "cam3"));
        PumpFor(TimeSpan.FromMilliseconds(100));
        Assert.Equal(["cam2", "cam3", "cam1", "cam4"], vm.Tiles.Select(t => t.Camera.Id));
        Assert.Equal(0, changes);

        h.Settings.SetHidden(true, "cam2");
        PumpUntil(() => vm.Tiles.Count == 3);
        Assert.Equal(vm.Tiles.Select(t => t.Camera.Id).Order(), vm.TileViews.Select(t => t.Camera.Id).Order());
        h.Settings.SetHidden(false, "cam2");
        PumpUntil(() => vm.Tiles.Count == 4);
        Assert.Equal(vm.Tiles.Select(t => t.Camera.Id).Order(), vm.TileViews.Select(t => t.Camera.Id).Order());
    });

    // MARK: - Activity

    [Theory]
    [InlineData(ActivityKind.Ring, "Doorbell ring")]
    [InlineData(ActivityKind.Person, "Person detected")]
    [InlineData(ActivityKind.Vehicle, "Vehicle detected")]
    [InlineData(ActivityKind.Animal, "Animal detected")]
    [InlineData(ActivityKind.Package, "Package detected")]
    [InlineData(ActivityKind.Motion, "Motion detected")]
    public void A_highlight_says_what_it_is_about(ActivityKind kind, string label) => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(1));
        using var vm = new MainViewModel(h.Hub, h.Settings);
        var tile = vm.Tiles[0];
        Assert.False(tile.HasActivity);
        Assert.Null(tile.ActivityLabel);
        tile.Activity = kind;
        Assert.True(tile.HasActivity);
        Assert.Equal(Localization.Loc.Get(label), tile.ActivityLabel);
        Assert.Equal(kind == ActivityKind.Ring, tile.IsRinging);
        Assert.Equal(kind == ActivityKind.Motion, tile.IsMotionOnly);
    });

    // MARK: - Settings window

    [Fact]
    public void The_settings_window_and_the_panel_agree_on_the_layout() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(3));
        var layout = new LayoutViewModel(h.Hub, h.Settings);
        Pump(Task.CompletedTask);
        Assert.True(layout.HasCameras);
        Assert.Equal(GridMode.Fit, MainViewModel.GridModes[layout.GridModeIndex]);
        Assert.All(layout.Rows, r => Assert.False(r.ShowsSize));

        layout.GridModeIndex = MainViewModel.GridModes.ToList().IndexOf(GridMode.Custom);
        Assert.Equal(GridMode.Custom, h.Settings.GridModeFor(h.Hub.Cameras));
        PumpUntil(() => layout.Rows.All(r => r.ShowsSize));

        h.Settings.SetGridMode(GridMode.Featured); // from the panel's menu
        PumpUntil(() => MainViewModel.GridModes[layout.GridModeIndex] == GridMode.Featured);
        Assert.All(layout.Rows, r => Assert.False(r.ShowsSize));
        Assert.Equal(GridMode.Featured, h.Settings.GridModeFor(h.Hub.Cameras));
    });

    [Fact]
    public void The_new_switches_are_on_by_default_and_stored() => UiThread.Run(() =>
    {
        using var h = new ViewModelHarness(Cameras(1));
        SettingsViewModel Window(AppSettings s) => new(h.Hub, s, h.Trust, new UpdateChecker("1.0"));
        var vm = Window(h.Settings);
        Assert.True(vm.ShapePanelToGrid);
        Assert.True(vm.HighlightActivity);
        vm.ShapePanelToGrid = false;
        vm.HighlightActivity = false;
        var next = Window(new AppSettings(h.Prefs, h.Secrets));
        Assert.False(next.ShapePanelToGrid);
        Assert.False(next.HighlightActivity);
    });
}
