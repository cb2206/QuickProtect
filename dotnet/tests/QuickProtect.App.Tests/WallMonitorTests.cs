using System.Collections.Concurrent;
using System.Runtime.InteropServices;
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
            Name([("DELL", bounds, null), ("DELL", bounds, null), (null, bounds, null)]).Select(d => d.Id));
    }

    [Fact]
    public void Equal_displays_stay_apart_when_one_is_unplugged()
    {
        const string left = @"\\?\DISPLAY#DEL1234#5&1&0&UID1#{x}", right = @"\\?\DISPLAY#DEL1234#5&1&0&UID2#{x}";
        var both = Name([("DELL", One.Bounds, left), ("DELL", Two.Bounds, right)]);
        Assert.Equal(new[] { "DELL", "DELL (2)" }, both.Select(d => d.Name));
        Assert.Equal(new[] { left, right }, both.Select(d => d.Id));

        // The other one is called "DELL" now, but the wall monitor waits.
        var rest = Name([("DELL", Two.Bounds, right)]);
        Assert.Equal("DELL", Assert.Single(rest).Name);
        Assert.Equal((Step.Suspend, null), Next(left, rest, active: true, current: One.Bounds));
        Assert.Equal((Step.Nothing, null), Next(left, rest, active: false, current: null));
        // And comes back with it, whatever the order.
        var back = Name([("DELL", Two.Bounds, right), ("DELL", One.Bounds, left)]);
        Assert.Equal((Step.Open, back[1]), Next(left, back, active: false, current: null));
    }

    [Fact]
    public void A_display_windows_cannot_identify_yet_is_looked_at_again()
    {
        const string path = @"\\?\DISPLAY#DEL1234#5&1&0&UID1#{x}";
        var known = Name([("DELL", One.Bounds, path)]);
        var unknown = Name([("DELL", One.Bounds, null)]);
        var other = Name([("DELL", Two.Bounds, @"\\?\DISPLAY#DEL1234#5&1&0&UID2#{x}")]);
        Assert.True(MayBeUnidentified(path, unknown));
        Assert.False(MayBeUnidentified(path, known));
        Assert.False(MayBeUnidentified(path, other)); // really gone: suspend
        Assert.False(MayBeUnidentified(null, unknown));
    }

    [Fact]
    public void The_display_structures_have_the_sizes_windows_expects()
    {
        Assert.Equal(72, Marshal.SizeOf<WindowsDisplays.PathInfo>());
        Assert.Equal(64, Marshal.SizeOf<WindowsDisplays.ModeInfo>());
        Assert.Equal(84, Marshal.SizeOf<WindowsDisplays.SourceName>());
        Assert.Equal(420, Marshal.SizeOf<WindowsDisplays.TargetName>());
        Assert.Equal(104, Marshal.SizeOf<WindowsDisplays.MonitorInfo>());
    }

    [Fact]
    public void Windows_names_every_active_display_by_its_device_path()
    {
        if (!OperatingSystem.IsWindows())
        {
            output.WriteLine("Skipped: needs Windows.");
            return;
        }
        // Empty where there is no desktop (a service session); never a failure.
        foreach (var (gdi, path) in WindowsDisplays.DevicePaths())
        {
            Assert.StartsWith(@"\\.\DISPLAY", gdi);
            Assert.StartsWith(@"\\?\", path);
        }
        Assert.Null(WindowsDisplays.DevicePath(IntPtr.Zero, new Dictionary<string, string>()));
    }

    [Fact]
    public void The_display_request_is_taken_back_on_the_thread_that_made_it()
    {
        var calls = new ConcurrentQueue<(uint Flags, int Thread)>();
        var log = new ConcurrentQueue<string>();
        var request = new WindowsDisplayRequest(
            flags => { calls.Enqueue((flags, Environment.CurrentManagedThreadId)); return 1; }, log.Enqueue);

        request.Stop(); // nothing to take back
        Assert.Empty(calls);
        for (var round = 0; round < 2; round++)
        {
            calls.Clear();
            request.Start();
            request.Start(); // already asked
            request.Stop();
            request.Stop();
            var made = calls.ToArray();
            Assert.Equal(new[] { 0x80000002u, 0x80000000u }, made.Select(c => c.Flags));
            Assert.Equal(made[0].Thread, made[1].Thread);
            Assert.NotEqual(Environment.CurrentManagedThreadId, made[0].Thread);
        }
        Assert.All(log, line => Assert.Contains("keeping the display awake", line));
    }

    [Fact]
    public void A_refused_display_request_is_logged()
    {
        var log = new ConcurrentQueue<string>();
        var request = new WindowsDisplayRequest(_ => 0, log.Enqueue);
        request.Start();
        request.Stop();
        Assert.Contains("refused", Assert.Single(log));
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
