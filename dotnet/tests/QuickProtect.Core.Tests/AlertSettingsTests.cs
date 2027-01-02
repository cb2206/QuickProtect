using System.Text.Json;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>What is stored about alerts, and what a camera offers to alert for. Ported from the macOS tests.</summary>
public class AlertSettingsTests
{
    private readonly InMemoryPreferences _prefs = new();
    private AppSettings Settings() => new(_prefs, new InMemorySecretStore());

    private static Camera Cam(string flags = "")
        => JsonSerializer.Deserialize<Camera>("""{"id":"c","name":"C","state":"CONNECTED" """
            + (flags.Length > 0 ? $",\"featureFlags\":{flags}" : "") + "}")!;

    private static string Names(IEnumerable<ActivityKind> kinds) => string.Join(",", kinds.Order().Select(k => k.RawValue()));

    [Fact]
    public void Alert_choices_persist_and_survive_being_turned_off()
    {
        var camera = Cam();
        var settings = Settings();
        Assert.Equal(AlertMode.Off, settings.AlertModeFor("c"));
        Assert.Empty(settings.AlertingCameraIds);
        Assert.False(settings.AlertsPaused);
        Assert.True(settings.AlertSound);
        Assert.Equal(AlertCorner.BottomRight, settings.AlertCorner);

        settings.SetAlertMode(AlertMode.LiveVideo, new[] { "c", "b" });
        settings.SetAlertKinds(new[] { ActivityKind.Sound, ActivityKind.Vehicle }, "c");
        settings.SetAlertMode(AlertMode.Off, new[] { "b" });
        settings.AlertsPaused = true;
        settings.AlertSound = false;
        settings.AlertCorner = AlertCorner.TopLeft;
        settings.AlertWindowWidth = 520;

        var reloaded = Settings();
        Assert.Equal(new[] { "c" }, reloaded.AlertingCameraIds);
        Assert.True(reloaded.UsesAlertMode(AlertMode.LiveVideo));
        Assert.False(reloaded.UsesAlertMode(AlertMode.Notification));
        Assert.Equal("vehicle,sound", Names(reloaded.AlertKindsFor(camera)));
        Assert.True(reloaded.AlertsPaused);
        Assert.False(reloaded.AlertSound);
        Assert.Equal(AlertCorner.TopLeft, reloaded.AlertCorner);
        Assert.Equal(520, reloaded.AlertWindowWidth);
        reloaded.SetAlertMode(AlertMode.Off, new[] { "c" });
        Assert.Equal("vehicle,sound", Names(reloaded.AlertKindsFor(camera)));
    }

    /// <summary>A choice made by a newer version counts as off, not as a notification.</summary>
    [Fact]
    public void An_unknown_alert_mode_is_off()
    {
        _prefs.SetJson("unifi.alertModes", new Dictionary<string, string> { ["a"] = "somethingNew" });
        _prefs.SetString("unifi.alertCorner", "middle");
        Assert.Equal(AlertMode.Off, Settings().AlertModeFor("a"));
        Assert.Empty(Settings().AlertingCameraIds);
        Assert.Equal(AlertCorner.BottomRight, Settings().AlertCorner);
    }

    [Theory]
    [InlineData("""{"smartDetectTypes":["person"]}""", "ring,person")]
    [InlineData("""{"smartDetectTypes":["person","vehicle","package"]}""", "ring,person,package")]
    [InlineData("""{"smartDetectTypes":["vehicle"]}""", "ring,vehicle")]
    [InlineData("""{"smartDetectTypes":[]}""", "ring,motion")]
    [InlineData("{}", "ring,person,package")] // unknown capabilities
    public void Default_alert_types_suit_the_camera(string flags, string expected)
        => Assert.Equal(expected, Names(Settings().AlertKindsFor(Cam(flags))));

    [Theory]
    [InlineData("""{"smartDetectTypes":["person","vehicle","animal","package"],"smartDetectAudioTypes":["alrmSpeak"]}""", false, "ring,person,vehicle,animal,package,sound,motion")]
    [InlineData("""{"smartDetectTypes":[],"smartDetectAudioTypes":[]}""", false, "motion")]
    [InlineData("""{"smartDetectTypes":[],"smartDetectAudioTypes":[]}""", true, "ring,motion")]
    [InlineData("", false, "ring,person,vehicle,animal,package,sound,motion")] // nothing said: offer everything
    public void Offered_detections_follow_the_cameras_capabilities(string flags, bool hasRung, string expected)
        => Assert.Equal(expected, string.Join(",", Cam(flags).SupportedActivity(hasRung).Select(k => k.RawValue())));

    /// <summary>The camera list only reports a change when something differs; what a camera detects counts.</summary>
    [Fact]
    public void Cameras_differ_in_what_they_detect()
    {
        var one = Cam("""{"smartDetectTypes":["person"]}""");
        Assert.True(one.DetectsSameAs(Cam("""{"smartDetectTypes":["person"]}""")));
        Assert.False(one.DetectsSameAs(Cam("""{"smartDetectTypes":["person","animal"]}""")));
        Assert.False(one.DetectsSameAs(Cam("{}")));
    }

    [Fact]
    public void A_burst_of_alert_images_is_spread_out_and_capped()
    {
        var pacer = new ControllerRequestPolicy.Pacer(TimeSpan.FromSeconds(0.25));
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var waits = Enumerable.Range(0, 15).Select(_ => pacer.Reserve(now)?.TotalSeconds).ToList();
        Assert.Equal(new double?[] { 0, 0.25, 0.5 }, waits.Take(3));
        Assert.Equal(12, waits.Count(w => w != null)); // later ones would miss the alert
        Assert.Equal(TimeSpan.Zero, pacer.Reserve(now.AddSeconds(60)));
    }
}
