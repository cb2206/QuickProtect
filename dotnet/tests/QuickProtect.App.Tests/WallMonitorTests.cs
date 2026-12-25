using System.Collections.Concurrent;
using Avalonia;
using QuickProtect.App.Platform;
using QuickProtect.App.Services;
using Tmds.DBus.Protocol;
using Xunit;
using Xunit.Abstractions;
using static QuickProtect.App.Services.WallMonitorController;

namespace QuickProtect.App.Tests;

/// <summary>What the wall monitor does as displays come and go, and how it keeps its display awake.</summary>
public class WallMonitorTests(ITestOutputHelper output)
{
    private static readonly Display One = new("DP-1", "DP-1", new PixelRect(0, 0, 2560, 1440));
    private static readonly Display Two = new("HDMI-A-1", "HDMI-A-1", new PixelRect(2560, 0, 1920, 1080));

    [Fact]
    public void Off_means_nothing_happens()
        => Assert.Equal((Step.Nothing, null), Next(null, [One, Two], active: false, current: null));

    [Fact]
    public void It_opens_at_launch_and_when_its_display_returns()
        => Assert.Equal((Step.Open, Two), Next("HDMI-A-1", [One, Two], active: false, current: null));

    [Fact]
    public void Without_its_display_it_suspends_and_waits()
    {
        Assert.Equal((Step.Suspend, null), Next("HDMI-A-1", [One], active: true, current: Two.Bounds));
        // Never on some other display instead.
        Assert.Equal((Step.Nothing, null), Next("HDMI-A-1", [One], active: false, current: null));
    }

    [Fact]
    public void It_follows_its_display_to_another_place_or_resolution()
    {
        Assert.Equal((Step.Nothing, Two), Next("HDMI-A-1", [One, Two], active: true, current: Two.Bounds));
        var moved = Two with { Bounds = new PixelRect(0, 0, 3840, 2160) };
        Assert.Equal((Step.Move, moved), Next("HDMI-A-1", [moved], active: true, current: Two.Bounds));
    }

    [Fact]
    public void Displays_get_distinct_names()
    {
        var bounds = new PixelRect(0, 0, 1920, 1080);
        Assert.Equal(new[] { "DELL", "DELL (2)", "1920 × 1080" },
            Name([("DELL", bounds), ("DELL", bounds), (null, bounds)]).Select(d => d.Id));
    }

    [Fact]
    public async Task The_display_is_kept_awake_while_it_is_up_also_by_a_restarted_service()
    {
        if (!OperatingSystem.IsLinux() || PrivateBus.FindDaemon() is not { } daemon)
        {
            output.WriteLine("Skipped: needs Linux and dbus-daemon.");
            return;
        }
        using var bus = await PrivateBus.StartAsync(daemon);
        var log = new ConcurrentQueue<string>();
        using var awake = new DisplaySleepInhibitor(bus.Address, log.Enqueue);

        // No service: said once, no failure.
        awake.Start();
        await awake.LastRequest.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("no screen saver service", Assert.Single(log));

        // One appears (a desktop shell that starts later, or restarts).
        using (var first = await FakeScreenSaver.StartAsync(bus.Address))
            await WaitUntil(() => first.Requests.Contains("QuickProtect"));
        using var second = await FakeScreenSaver.StartAsync(bus.Address);
        await WaitUntil(() => second.Requests.Count == 1);

        // Leaving the bus is what ends the request.
        var client = second.Sender!;
        Assert.True(await second.IsOnBusAsync(client));
        awake.Stop();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await second.IsOnBusAsync(client))
        {
            Assert.True(DateTime.UtcNow < deadline, "the request is still held");
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met");
            await Task.Delay(20);
        }
    }

    private sealed class FakeScreenSaver(DBusConnection connection) : IPathMethodHandler, IDisposable
    {
        public string Path => "/org/freedesktop/ScreenSaver";
        public bool HandlesChildPaths => false;
        public ConcurrentQueue<string> Requests { get; } = new();
        public string? Sender { get; private set; }

        public static async Task<FakeScreenSaver> StartAsync(string address)
        {
            var connection = new DBusConnection(address);
            await connection.ConnectAsync();
            var service = new FakeScreenSaver(connection);
            connection.AddMethodHandler(service);
            await connection.RequestNameAsync("org.freedesktop.ScreenSaver");
            return service;
        }

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.MemberAsString != "Inhibit") return ValueTask.CompletedTask;
            Sender = context.Request.SenderAsString;
            Requests.Enqueue(context.Request.GetBodyReader().ReadString());
            using var w = context.CreateReplyWriter("u");
            w.WriteUInt32(1);
            context.Reply(w.CreateMessage());
            return ValueTask.CompletedTask;
        }

        public Task<bool> IsOnBusAsync(string name)
        {
            MessageBuffer message;
            using (var w = connection.GetMessageWriter())
            {
                w.WriteMethodCallHeader(destination: "org.freedesktop.DBus", path: "/org/freedesktop/DBus",
                    @interface: "org.freedesktop.DBus", member: "NameHasOwner", signature: "s");
                w.WriteString(name);
                message = w.CreateMessage();
            }
            return connection.CallMethodAsync(message, static (m, _) => m.GetBodyReader().ReadBool());
        }

        public void Dispose() => connection.Dispose();
    }
}
