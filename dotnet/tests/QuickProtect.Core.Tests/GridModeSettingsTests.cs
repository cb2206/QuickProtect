using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;
using static QuickProtect.Core.Services.AppSettings;

namespace QuickProtect.Core.Tests;

/// <summary>Layout modes per profile and their migration (port of the macOS <c>AppSettingsTests</c> grid-mode section).</summary>
public class GridModeSettingsTests
{
    private readonly InMemoryPreferences _prefs = new();
    private AppSettings Make() => new(_prefs, new InMemorySecretStore());
    private static Camera[] Cameras(params string[] ids) => ids.Select(id => new Camera { Id = id, Name = id }).ToArray();

    [Fact]
    public void Fresh_layouts_fit() => Assert.Equal(GridMode.Fit, Make().GridModeFor(Cameras("a", "b")));

    /// <summary>
    /// The reported case: every camera set to Small (or all to Medium) while
    /// looking for a size that fits must not lock the profile out of Fit.
    /// </summary>
    [Fact]
    public void Uniform_sizes_migrate_to_fit()
    {
        var s = Make();
        s.SetSize(CameraSize.Small, "a");
        s.SetSize(CameraSize.Small, "b");
        s.SeedGridModesIfNeeded(new[] { "a", "b" });
        Assert.Equal(GridMode.Fit, s.GridModeFor(Cameras("a", "b")));
    }

    [Fact]
    public void Mixed_sizes_keep_their_arrangement()
    {
        var s = Make();
        s.SetSize(CameraSize.Large, "a");
        Assert.Equal(GridMode.Custom, s.GridModeFor(Cameras("a", "b")));
        s.SeedGridModesIfNeeded(new[] { "a", "b" });
        // Settled: hiding one doesn't flip the mode any more.
        Assert.Equal(GridMode.Custom, s.GridModeFor(Cameras("b")));
        Assert.Equal(GridMode.Custom, Make().GridModeFor(Cameras("a", "b")));
    }

    /// <summary>A profile written by the released version, which knows no modes.</summary>
    [Fact]
    public void Profiles_stored_before_modes_existed_are_settled_one_by_one()
    {
        _prefs.SetJson("unifi.profiles", new[]
        {
            new Dictionary<string, string> { ["id"] = "default", ["name"] = "Default" },
            new Dictionary<string, string> { ["id"] = "p2", ["name"] = "Doors" }
        });
        _prefs.SetJson("unifi.profileLayout", new Dictionary<string, object>
        {
            ["default"] = new { order = new[] { "a", "b" }, sizes = new { a = 4 }, hidden = Array.Empty<string>() },
            ["p2"] = new { order = Array.Empty<string>(), sizes = new { a = 4 }, hidden = new[] { "b" } }
        });
        var s = Make();
        s.SeedGridModesIfNeeded(new[] { "a", "b" });

        Assert.Equal(GridMode.Custom, s.GridModeFor(Cameras("a", "b")));
        Assert.Equal(new[] { "a", "b" }, s.CameraOrder()); // the rest of the profile survives
        Assert.Equal(CameraSize.Large, s.SizeFor("a"));
        s.SwitchProfile("p2"); // its only visible camera has one size
        Assert.Equal(GridMode.Fit, s.GridModeFor(Cameras("a")));
        Assert.True(s.IsHidden("b"));
    }

    [Fact]
    public void Seeding_leaves_a_chosen_mode_alone_and_needs_cameras()
    {
        var s = Make();
        s.SeedGridModesIfNeeded(Array.Empty<string>());
        s.SetSize(CameraSize.Large, "a");
        Assert.Equal(GridMode.Custom, s.GridModeFor(Cameras("a", "b")));
        s.SetGridMode(GridMode.Fit);
        s.SeedGridModesIfNeeded(new[] { "a", "b" });
        Assert.Equal(GridMode.Fit, s.GridModeFor(Cameras("a", "b")));
    }

    [Fact]
    public void Featured_camera_belongs_to_the_profile()
    {
        var s = Make();
        var first = s.ActiveProfileId;
        s.CreateProfile("Doors");
        s.SetFeaturedCamera("b");
        var all = Cameras("a", "b", "c");
        Assert.Equal(GridMode.Featured, s.GridModeFor(all));
        Assert.Equal("b", s.GridLayoutFor(all, new GridSize(1200, 700)).Frames.MaxBy(f => f.Value.Height).Key);
        s.SwitchProfile(first);
        Assert.Null(s.FeaturedCameraId());
        Assert.Equal(GridMode.Fit, s.GridModeFor(all));
    }

    [Fact]
    public void Grid_preferences_default_on_and_persist()
    {
        var s = Make();
        Assert.True(s.ShapePanelToGrid);
        Assert.True(s.HighlightActivity);
        Assert.Null(s.WallMonitorDisplay);
        s.ShapePanelToGrid = false;
        s.HighlightActivity = false;
        s.WallMonitorDisplay = "DP-1";
        var reloaded = Make();
        Assert.False(reloaded.ShapePanelToGrid);
        Assert.False(reloaded.HighlightActivity);
        Assert.Equal("DP-1", reloaded.WallMonitorDisplay);
        reloaded.WallMonitorDisplay = null;
        Assert.Null(Make().WallMonitorDisplay);
    }

    /// <summary>The grid follows these events; a change that raises none would leave it stale.</summary>
    [Fact]
    public void Everything_the_grid_is_built_from_announces_its_changes()
    {
        var s = Make();
        var raised = new List<string?>();
        s.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        s.SetGridMode(GridMode.Custom);
        s.SetSize(CameraSize.Small, "a");
        s.SetCameraOrder(new[] { "b", "a" });
        s.CacheVideoDimensions(1200, 1600, "a");
        Assert.Equal(new[] { nameof(s.GridModeFor), nameof(s.SizeFor), nameof(s.CameraOrder), nameof(s.CachedAspectRatio) }, raised);
        raised.Clear();
        s.CacheVideoDimensions(600, 802, "a"); // another tier of the same picture
        Assert.Empty(raised);
    }

    // MARK: - Hub: when the mode is settled

    private const string List = """{"data":[{"id":"ID","name":"n","state":"CONNECTED"}]}""";

    private static bool ModeStored(IPreferences prefs)
        => prefs.GetJson<Dictionary<string, Dictionary<string, object?>>>("unifi.profileLayout") is { } all
           && all.TryGetValue("default", out var c) && c.TryGetValue("mode", out var mode) && mode != null;

    /// <summary>
    /// While Cabin is down (or still loading) only equal sizes are in sight.
    /// Settling on Fit then would drop the arrangement that shows once it is back.
    /// </summary>
    [Fact]
    public async Task A_partial_camera_list_does_not_settle_the_mode()
    {
        await using var home = new FakeProtectConsole { IntegrationBody = List.Replace("ID", "h1") };
        await using var cabin = new FakeProtectConsole { IntegrationBody = List.Replace("ID", "b1") };
        cabin.Override = r => r.Route == FakeProtectConsole.IntegrationCameras ? new FakeResponse(500, "down") : null;
        var s = Make();
        s.SetSize(CameraSize.Large, "b1");
        s.Sites[0].IpAddress = home.Address;
        s.Sites[0].ApiKey = "k";
        var second = s.AddSite("Cabin");
        second.IpAddress = cabin.Address;
        second.ApiKey = "k";
        s.MarkSiteSeeded(second.Id);
        using var hub = new ProtectHub(s, site => new ProtectService(site, new CertificateTrust(new InMemoryPreferences())));

        // Only the first site was asked so far: nothing loads, nothing failed.
        await hub.ServiceForSite(s.Sites[0].Id)!.FetchCamerasAsync(forced: true);
        hub.Recompute();
        Assert.Single(hub.Cameras);
        Assert.False(ModeStored(_prefs));

        await hub.FetchCamerasAsync(forced: true);
        Assert.NotEmpty(hub.SiteIssues);
        Assert.False(ModeStored(_prefs));

        cabin.Override = null;
        await hub.FetchCamerasAsync(forced: true);
        Assert.True(ModeStored(_prefs));
        Assert.Equal(GridMode.Custom, s.GridModeFor(hub.Cameras));
    }
}
