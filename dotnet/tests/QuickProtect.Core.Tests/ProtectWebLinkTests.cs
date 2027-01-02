using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>
/// Links into the Protect web UI: reading the console ID out of what the user
/// pasted, the links per site for both targets, and how the ID is stored. Same
/// inputs as the macOS <c>ProtectWebLinkTests</c>, so both apps accept the same.
/// </summary>
public class ProtectWebLinkTests
{
    private const string SitesKey = "unifi.sites";

    private readonly InMemoryPreferences _prefs = new();
    private readonly InMemorySecretStore _secrets = new();

    private AppSettings NewSettings() => new(_prefs, _secrets);

    /// <summary>Two sites: Home at 10.0.0.1 and Cabin at 10.0.0.2, without console links.</summary>
    private (AppSettings Settings, ControllerSite Home, ControllerSite Cabin) TwoSites()
    {
        var settings = NewSettings();
        var home = settings.Sites[0];
        home.Name = "Home";
        home.IpAddress = "10.0.0.1";
        var cabin = settings.AddSite("Cabin");
        cabin.IpAddress = "10.0.0.2";
        return (settings, home, cabin);
    }

    private List<Dictionary<string, string>>? StoredList() => _prefs.GetJson<List<Dictionary<string, string>>>(SitesKey);

    private static ProtectWebPage Timeline(string id) => ProtectWebPage.Timeline(id);

    // MARK: - Parsing

    [Theory]
    [InlineData("https://unifi.ui.com/consoles/ABC123:98765")]
    [InlineData("https://unifi.ui.com/consoles/ABC123:98765/")]
    [InlineData("https://unifi.ui.com/consoles/ABC123:98765/protect/dashboard/all/sidepanel/device/cam1")]
    [InlineData("https://unifi.ui.com/consoles/ABC123:98765/network/default/dashboard?tab=1#top")]
    [InlineData("https://unifi.ui.com/consoles/ABC123:98765?from=consoles/other")]
    [InlineData("https://unifi.ui.com/consoles/ABC123%3A98765/protect")]
    [InlineData("  HTTPS://UniFi.UI.com/Consoles/ABC123:98765/protect \n")]
    [InlineData("unifi.ui.com/consoles/ABC123:98765/protect/has space")]
    public void Console_id_is_found_in_portal_links(string link)
        => Assert.Equal("ABC123:98765", UnifiPortal.ConsoleId(link));

    [Theory]
    [InlineData(" ABCDEF0123456789:98765\n", "ABCDEF0123456789:98765")]
    [InlineData("ABCDEF0123456789/", "ABCDEF0123456789")]
    [InlineData("00000000-1111-2222-3333-444444444444", "00000000-1111-2222-3333-444444444444")]
    public void Bare_console_id_is_accepted(string input, string id) => Assert.Equal(id, UnifiPortal.ConsoleId(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData(":")]
    [InlineData("--")]
    [InlineData("?x")]
    [InlineData("https://")]
    [InlineData("https://unifi.ui.com")]
    [InlineData("https://unifi.ui.com/")]
    [InlineData("unifi.ui.com")]
    [InlineData("https://unifi.ui.com/consoles")]
    [InlineData("https://unifi.ui.com/consoles/")]
    [InlineData("https://unifi.ui.com/consoles//")]
    [InlineData("https://unifi.ui.com/consoles/?a=b")]
    [InlineData("https://unifi.ui.com/settings/ABC123")]
    [InlineData("https://unifi.ui.com/consoles/ABC%2F..%2F123/protect")]
    [InlineData("https://unifi.ui.com/consoles/ABC 123/protect")]
    [InlineData("https://unifi.ui.com/consoles/ABC%/protect")]
    // Another website's ID would mean nothing at unifi.ui.com.
    [InlineData("https://example.com/consoles/ABC123")]
    [InlineData("https://unifi.ui.com.example.com/consoles/ABC123")]
    [InlineData("https://10.0.0.1/protect/dashboard")]
    [InlineData("10.0.0.1")]
    [InlineData("console.local")]
    [InlineData("two words")]
    [InlineData("ABCDEF0123456789/protect")]
    [InlineData("Künsole-0123456789")]
    // Host names, IPv6 addresses and links still being typed.
    [InlineData("localhost")]
    [InlineData("unifi")]
    [InlineData("udm:8443")]
    [InlineData("h")]
    [InlineData("https:")]
    [InlineData("dream-machine-at-home")]
    [InlineData("fd00::1")]
    [InlineData("2001:db8:1234:5678:9abc:def0:1234:5678")]
    public void Anything_else_holds_no_console_id(string? input) => Assert.Null(UnifiPortal.ConsoleId(input));

    // MARK: - Links

    [Fact]
    public void Local_links_are_the_default()
    {
        var (settings, home, _) = TwoSites();
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1";
        Assert.Equal(BrowserTarget.Local, settings.BrowserTarget);
        Assert.Equal("https://10.0.0.1/protect/timelapse/cam1", settings.ProtectUrl(Timeline("cam1"), home));
    }

    [Fact]
    public void Each_site_opens_on_its_own_console()
    {
        var (settings, home, cabin) = TwoSites();
        settings.BrowserTarget = BrowserTarget.UnifiPortal;
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1/protect/dashboard";
        cabin.ConsoleLink = "ABCDEF0123456789:2";
        Assert.Equal("https://unifi.ui.com/consoles/HOME1:1/protect/timelapse/cam1",
            settings.ProtectUrl(Timeline("cam1"), home));
        Assert.Equal("https://unifi.ui.com/consoles/ABCDEF0123456789:2/protect/timelapse/cam2",
            settings.ProtectUrl(Timeline("cam2"), cabin));
    }

    [Fact]
    public void Timeline_link_can_carry_a_start_time()
    {
        var (settings, home, _) = TwoSites();
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1";
        var page = ProtectWebPage.Timeline("cam1", DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_250));
        Assert.Equal("https://10.0.0.1/protect/timelapse/cam1?start=1700000000250", settings.ProtectUrl(page, home));
        settings.BrowserTarget = BrowserTarget.UnifiPortal;
        Assert.Equal("https://unifi.ui.com/consoles/HOME1:1/protect/timelapse/cam1?start=1700000000250",
            settings.ProtectUrl(page, home));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("  ", false)] // an empty field is not a mistake
    [InlineData("https://unifi.ui.com", true)]
    [InlineData("cabin-console", true)]
    [InlineData("https://example.com/consoles/ABC123", true)]
    public void A_site_without_a_usable_console_link_opens_locally(string link, bool mistake)
    {
        var (settings, home, cabin) = TwoSites();
        settings.BrowserTarget = BrowserTarget.UnifiPortal;
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1";
        cabin.ConsoleLink = link;
        Assert.Equal("https://10.0.0.2/protect/timelapse/cam2", settings.ProtectUrl(Timeline("cam2"), cabin));
        Assert.Equal(mistake, cabin.HasUnusableConsoleLink);
    }

    [Theory]
    [InlineData(" https://10.0.0.1:8443/protect/ ", "https://10.0.0.1:8443/protect/timelapse/cam1")]
    [InlineData("[fd00::1]", "https://[fd00::1]/protect/timelapse/cam1")]
    [InlineData("", null)]
    public void Local_links_normalise_the_address(string address, string? url)
    {
        var (settings, home, _) = TwoSites();
        home.IpAddress = address;
        Assert.Equal(url, settings.ProtectUrl(Timeline("cam1"), home));
    }

    [Fact]
    public void Camera_ids_stay_one_path_segment()
    {
        var (settings, home, _) = TwoSites();
        Assert.Equal("https://10.0.0.1/protect/timelapse/a%2Fb%3Fc%23d%20e", settings.ProtectUrl(Timeline("a/b?c#d e"), home));
    }

    // MARK: - Storage

    [Fact]
    public void Target_and_console_ids_survive_a_restart()
    {
        var (settings, home, cabin) = TwoSites();
        settings.BrowserTarget = BrowserTarget.UnifiPortal;
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1/protect/dashboard?x=1";
        cabin.ConsoleLink = "ABCDEF0123456789:2";

        var reloaded = NewSettings();
        Assert.Equal("unifiPortal", _prefs.GetString("unifi.browserTarget"));
        Assert.Equal(BrowserTarget.UnifiPortal, reloaded.BrowserTarget);
        Assert.Equal(["HOME1:1", "ABCDEF0123456789:2"], reloaded.Sites.Select(s => s.ConsoleId));
        Assert.Equal("HOME1:1", StoredList()![0]["consoleID"]); // only the ID is stored
        Assert.Equal("https://unifi.ui.com/consoles/HOME1:1", reloaded.Sites[0].ConsoleLink);

        reloaded.Sites[0].ConsoleLink = "";
        Assert.Equal([null, "ABCDEF0123456789:2"], NewSettings().Sites.Select(s => s.ConsoleId));
    }

    [Fact]
    public void Unknown_stored_target_falls_back_to_the_local_address()
    {
        _prefs.SetString("unifi.browserTarget", "somethingNewer");
        Assert.Equal(BrowserTarget.Local, NewSettings().BrowserTarget);
    }

    [Fact]
    public void A_list_stored_before_console_links_still_loads()
    {
        _prefs.SetJson(SitesKey, new[]
        {
            new Dictionary<string, string> { ["id"] = ControllerSite.LegacyId, ["name"] = "Home", ["address"] = "10.0.0.1" },
            new Dictionary<string, string> { ["id"] = "cabin", ["name"] = "Cabin", ["address"] = "10.0.0.2" }
        });
        var settings = NewSettings();
        Assert.Equal(["Home", "Cabin"], settings.Sites.Select(s => s.Name));
        Assert.All(settings.Sites, s => Assert.Equal("", s.ConsoleLink));
        Assert.All(settings.Sites, s => Assert.Null(s.ConsoleId));
    }

    /// <summary>
    /// A version without console links reads the list as string dictionaries
    /// with id, name and address, and writes back only those.
    /// </summary>
    [Fact]
    public void Stored_site_list_survives_a_downgrade_and_back()
    {
        var (_, home, cabin) = TwoSites();
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1";
        cabin.ConsoleLink = "not a console";

        var stored = StoredList();
        Assert.NotNull(stored); // the older version's reading must keep working
        Assert.Equal(new Dictionary<string, string>
        {
            ["id"] = ControllerSite.LegacyId,
            ["name"] = "Home",
            ["address"] = "10.0.0.1",
            ["consoleID"] = "HOME1:1"
        }, stored[0]);
        // Without a console ID the entry is exactly what older versions write.
        Assert.Equal(new Dictionary<string, string> { ["id"] = cabin.Id, ["name"] = "Cabin", ["address"] = "10.0.0.2" }, stored[1]);
        Assert.Equal("10.0.0.1", _prefs.GetString("unifi.ipAddress"));

        foreach (var entry in stored) entry.Remove("consoleID");
        _prefs.SetJson(SitesKey, stored);
        var upgradedAgain = NewSettings();
        Assert.Equal(["Home", "Cabin"], upgradedAgain.Sites.Select(s => s.DisplayName));
        Assert.All(upgradedAgain.Sites, s => Assert.Null(s.ConsoleId));
    }

    [Fact]
    public void Entering_a_console_link_does_not_reconnect_the_site()
    {
        var (_, home, _) = TwoSites();
        var reconnects = 0;
        home.ConnectionChanged += (_, _) => reconnects++;
        home.ConsoleLink = "https://unifi.ui.com/consoles/HOME1:1";
        Assert.Equal(0, reconnects);
    }
}
