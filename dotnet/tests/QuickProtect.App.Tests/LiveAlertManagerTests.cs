using Avalonia;
using QuickProtect.App.Services;
using QuickProtect.App.ViewModels;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using QuickProtect.Core.Tests;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>A window that only remembers what was asked of it.</summary>
internal sealed class FakeLiveWindow(Camera camera) : ILiveAlertWindow
{
    public Camera Camera { get; } = camera;
    public FreeArea Area { get; set; } = new(new PixelRect(0, 0, 1600, 900), 1);
    public PixelPoint Position { get; private set; }
    public PinnedWindowGeometry.Size Size { get; private set; }
    public double AspectRatio { get; private set; }
    public bool IsUnderPointer { get; set; }
    public bool IsSizeChosen { get; set; } = true;
    public bool IsShown { get; private set; }
    public bool IsClosed { get; private set; }
    public List<string> Captions { get; } = new();
    public byte[]? Still { get; private set; }
    public int Placed { get; private set; }

    public event Action? FrameChanged;
    public event Action? Settles;
    public event Action? DragBegun;
    public event Action? ScreensChanged;
    public event Action? Closed;
    public event Action? PanelRequested;

    public FreeArea FindArea() => Area;
    public void SetCaption(string caption) => Captions.Add(caption);
    public void SetStill(byte[] jpeg) => Still = jpeg;

    public void Show(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio)
    {
        Assert.False(IsShown);
        IsShown = true;
        Place(position, size, aspectRatio);
    }

    public void Place(PixelPoint position, PinnedWindowGeometry.Size size, double aspectRatio)
    {
        (Position, Size, AspectRatio) = (position, size, aspectRatio);
        Placed++;
        FrameChanged?.Invoke();
    }

    public void Close()
    {
        Assert.False(IsClosed);
        IsClosed = true;
    }

    /// <summary>With the mouse on the window itself, which the app notices.</summary>
    public void UserDrags(int x, int y) { DragBegun?.Invoke(); UserMoves(x, y); }
    /// <summary>It was mapped or moved itself, and the window manager answers with a place of its own.</summary>
    public void SettlesAt(int x, int y) { Settles?.Invoke(); UserMoves(x, y); }
    public void UserMoves(int x, int y) { Position = new PixelPoint(x, y); FrameChanged?.Invoke(); }
    public void UserResizes(double w, double h) { Size = new(w, h); FrameChanged?.Invoke(); }
    public void CloseButton() => Closed?.Invoke();
    public void AskForPanel() => PanelRequested?.Invoke();
    public void DisplayIs(FreeArea area)
    {
        Area = area;
        ScreensChanged?.Invoke();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }
}

/// <summary>The live windows of alerts: what opens, where, and when it closes again.</summary>
public class LiveAlertManagerTests
{
    private sealed class Setup
    {
        public Setup() => Manager = new LiveAlertManager(Settings, camera =>
        {
            Windows[camera.Id] = new FakeLiveWindow(camera) { Area = Area };
            return Windows[camera.Id];
        }, () => Now);

        public AppSettings Settings { get; } = new(new InMemoryPreferences(), new InMemorySecretStore()) { AlertWindowWidth = 320 };
        public LiveAlertManager Manager { get; }
        /// <summary>The latest window of each camera.</summary>
        public Dictionary<string, FakeLiveWindow> Windows { get; } = new();
        public FreeArea Area { get; set; } = new(new PixelRect(0, 0, 1600, 900), 1);
        public DateTime Now { get; private set; } = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        public bool Show(string camera, string id = "e", ActivityKind kind = ActivityKind.Person, string site = "home")
            => Manager.Show(new CameraAlert(id, new Camera { Id = camera, Name = camera, SiteId = site }, kind, Now));

        public void End(string camera, string id = "e")
            => Manager.Hear(new CameraDetection(id, camera, new HashSet<ActivityKind> { ActivityKind.Person }, DetectionPhase.Ended));

        public void Pass(double seconds)
        {
            Now += TimeSpan.FromSeconds(seconds);
            Manager.CloseExpired();
        }
    }

    private static void Run(Action<Setup> body) => UiThread.Run(() =>
    {
        var s = new Setup();
        try { body(s); }
        finally { s.Manager.Dispose(); }
    });

    [Fact]
    public void Opens_in_the_corner_and_closes_after_the_detection() => Run(s =>
    {
        Assert.True(s.Show("door"));
        var window = s.Windows["door"];
        Assert.True(window.IsShown);
        Assert.Equal(new PinnedWindowGeometry.Size(320, 180), window.Size);
        Assert.Equal(new PixelPoint(1600 - 320 - 16, 900 - 180 - 16), window.Position);
        Assert.Equal($"{CameraTileViewModel.LabelFor(ActivityKind.Person)} · door", window.Captions.Single());
        s.Pass(60);
        Assert.Equal(new[] { "door" }, s.Manager.OpenCameras);
        s.End("door");
        s.Pass(9);
        Assert.Equal(new[] { "door" }, s.Manager.OpenCameras);
        s.Pass(1);
        Assert.Empty(s.Manager.OpenCameras);
        Assert.True(window.IsClosed);
        Assert.Empty(s.Settings.PinnedCameras());
    });

    [Fact]
    public void Places_are_in_the_pixels_of_a_scaled_display() => Run(s =>
    {
        s.Area = new FreeArea(new PixelRect(1920, 40, 2560, 1560), 2);
        s.Show("a");
        s.Show("b");
        Assert.Equal(new PixelPoint(1920 + 2560 - 2 * (320 + 16), 40 + 1560 - 2 * (180 + 16)), s.Windows["a"].Position);
        Assert.Equal(s.Windows["a"].Position.Y - 2 * (180 + 10), s.Windows["b"].Position.Y);
    });

    [Fact]
    public void A_second_detection_keeps_the_window_instead_of_opening_another() => Run(s =>
    {
        Assert.True(s.Show("door", "e1"));
        s.End("door", "e1");
        s.Pass(15);
        Assert.False(s.Show("door", "e2", ActivityKind.Ring));
        Assert.Equal(2, s.Windows["door"].Captions.Count);
        s.Pass(19);
        Assert.Equal(new[] { "door" }, s.Manager.OpenCameras);
        s.Pass(1);
        Assert.Empty(s.Manager.OpenCameras);
    });

    [Fact]
    public void A_detection_whose_end_gets_lost_closes_after_the_maximum() => Run(s =>
    {
        s.Show("door");
        s.Pass(LiveAlertTiming.Maximum.TotalSeconds - 1);
        Assert.Single(s.Manager.OpenCameras);
        s.Pass(1);
        Assert.Empty(s.Manager.OpenCameras);
    });

    [Fact]
    public void The_pointer_holds_a_window_but_not_forever() => Run(s =>
    {
        s.Show("door");
        s.End("door");
        s.Windows["door"].IsUnderPointer = true;
        s.Pass((LiveAlertTiming.Minimum + LiveAlertTiming.PointerHold).TotalSeconds - 1);
        Assert.Single(s.Manager.OpenCameras);
        s.Pass(1);
        Assert.Empty(s.Manager.OpenCameras);
    });

    [Fact]
    public void An_alert_after_the_end_of_its_detection_closes_soon() => Run(s =>
    {
        s.End("door");
        s.Show("door");
        s.Pass(LiveAlertTiming.Minimum.TotalSeconds);
        Assert.Empty(s.Manager.OpenCameras);
    });

    [Fact]
    public void The_oldest_window_makes_room_unless_the_pointer_is_on_it() => Run(s =>
    {
        foreach (var camera in new[] { "a", "b", "c", "d" }) s.Show(camera);
        var corner = s.Windows["a"].Position;
        s.Show("e");
        Assert.Equal(new[] { "b", "c", "d", "e" }, s.Manager.OpenCameras);
        Assert.Equal(corner, s.Windows["b"].Position);
        s.Windows["b"].IsUnderPointer = true;
        s.Show("f");
        Assert.Equal(new[] { "b", "d", "e", "f" }, s.Manager.OpenCameras);
    });

    [Fact]
    public void Others_move_up_and_a_moved_window_stays_where_it_is() => Run(s =>
    {
        foreach (var camera in new[] { "a", "b", "c" }) s.Show(camera);
        var corner = s.Windows["a"].Position;
        s.Pass(2);
        s.Windows["b"].UserMoves(40, 200);
        s.Manager.Close("a");
        Assert.Equal(new PixelPoint(40, 200), s.Windows["b"].Position);
        Assert.Equal(corner, s.Windows["c"].Position);
        s.Settings.AlertCorner = AlertCorner.TopLeft;
        s.Manager.Arrange();
        Assert.Equal(new PixelPoint(40, 200), s.Windows["b"].Position);
        Assert.Equal(new PixelPoint(16, 16), s.Windows["c"].Position);
    });

    /// <summary>A window manager that puts a new window elsewhere isn't the user.</summary>
    [Fact]
    public void A_window_still_settling_stays_in_the_stack_and_is_not_fought_over() => Run(s =>
    {
        s.Show("a");
        s.Show("b");
        var (corner, second) = (s.Windows["a"].Position, s.Windows["b"]);
        second.UserMoves(0, 0);
        var placed = second.Placed;
        s.Manager.Arrange();
        Assert.Equal(placed, second.Placed);
        s.Manager.Close("a");
        Assert.Equal(corner, second.Position);
    });

    /// <summary>What it does later with the same frame isn't a move either.</summary>
    [Fact]
    public void Where_a_window_settles_is_not_where_the_user_put_it() => Run(s =>
    {
        s.Show("a");
        var a = s.Windows["a"];
        a.UserMoves(a.Position.X + 30, a.Position.Y + 30);
        s.Pass(2);
        a.UserMoves(a.Position.X, a.Position.Y);
        a.SettlesAt(a.Position.X - 50, a.Position.Y);
        s.Pass(2);
        a.UserResizes(a.Size.Width, a.Size.Height + 5); // the shape being corrected
        s.Show("b");
        Assert.Equal(900 - 2 * 180 - 16 - 10, s.Windows["b"].Position.Y); // above it, not in its corner
        s.Settings.AlertCorner = AlertCorner.TopLeft;
        s.Manager.Arrange();
        Assert.Equal(new PixelPoint(16, 16), a.Position);
        Assert.Equal(320, s.Settings.AlertWindowWidth);
    });

    [Fact]
    public void A_drag_counts_at_once() => Run(s =>
    {
        s.Show("a");
        s.Windows["a"].UserDrags(100, 100);
        s.Show("b");
        Assert.Equal(900 - 180 - 16, s.Windows["b"].Position.Y);
        s.Settings.AlertCorner = AlertCorner.TopLeft;
        s.Manager.Arrange();
        Assert.Equal(new PixelPoint(100, 100), s.Windows["a"].Position);
    });

    [Fact]
    public void A_window_on_a_display_that_goes_away_comes_back() => Run(s =>
    {
        s.Show("a");
        var (a, corner) = (s.Windows["a"], s.Windows["a"].Position);
        a.UserDrags(2400, 200);
        a.DisplayIs(s.Area); // the display the alerts are on stays as it is
        Assert.Equal(corner, a.Position);
    });

    [Fact]
    public void The_users_size_is_used_for_the_next_window() => Run(s =>
    {
        s.Show("door");
        s.Pass(2);
        s.Windows["door"].UserResizes(480, 270);
        s.Show("yard"); // not stored yet
        Assert.Equal(480, s.Windows["yard"].Size.Width);
        s.Manager.Close("door");
        Assert.Equal(480, s.Settings.AlertWindowWidth);
    });

    /// <summary>A move to a display at another scaling changes the size as well.</summary>
    [Fact]
    public void A_size_nobody_chose_is_not_used_for_the_next_window() => Run(s =>
    {
        s.Show("door");
        s.Pass(2);
        s.Windows["door"].IsSizeChosen = false;
        s.Windows["door"].UserDrags(2400, 200);
        s.Windows["door"].UserResizes(200, 113);
        s.Show("yard");
        Assert.Equal(new PixelPoint(2400, 200), s.Windows["door"].Position);
        Assert.Equal(320, s.Windows["yard"].Size.Width);
        s.Manager.Close("door");
        Assert.Equal(320, s.Settings.AlertWindowWidth);
    });

    [Fact]
    public void A_window_takes_the_shape_of_the_video_and_others_follow() => Run(s =>
    {
        s.Show("door");
        s.Show("yard");
        s.Settings.CacheVideoDimensions(1200, 1600, "door");
        s.Manager.FitToVideo();
        var (door, yard) = (s.Windows["door"], s.Windows["yard"]);
        Assert.Equal(0.75, door.AspectRatio);
        Assert.Equal(320, door.Size.Width);
        Assert.Equal(427, door.Size.Height);
        Assert.Equal(900 - 16 - 427, door.Position.Y);
        Assert.Equal(door.Position.Y - 10 - 180, yard.Position.Y);
    });

    [Fact]
    public void Windows_stay_on_their_display_until_the_displays_change() => Run(s =>
    {
        s.Show("door");
        var (door, place) = (s.Windows["door"], s.Windows["door"].Position);
        s.Area = new FreeArea(new PixelRect(1600, 0, 1600, 900), 1); // the focus went to another display
        s.Show("yard");
        Assert.Equal(place.X, s.Windows["yard"].Position.X);
        s.Pass(2);
        door.UserMoves(40, 200);
        door.DisplayIs(s.Area);
        s.Windows["yard"].DisplayIs(s.Area);
        Assert.Equal(new PixelPoint(3200 - 320 - 16, 900 - 180 - 16), door.Position);
        Assert.Equal(3200 - 320 - 16, s.Windows["yard"].Position.X);
    });

    [Fact]
    public void Closes_by_button_by_site_and_all_at_once() => Run(s =>
    {
        s.Show("a");
        s.Show("b", site: "cabin");
        s.Show("c");
        s.Windows["a"].CloseButton();
        Assert.Equal(new[] { "b", "c" }, s.Manager.OpenCameras);
        s.Manager.CloseSite("cabin");
        Assert.Equal(new[] { "c" }, s.Manager.OpenCameras);
        s.Manager.CloseAll();
        Assert.Empty(s.Manager.OpenCameras);
        Assert.All(s.Windows.Values, w => Assert.True(w.IsClosed));
    });
}
