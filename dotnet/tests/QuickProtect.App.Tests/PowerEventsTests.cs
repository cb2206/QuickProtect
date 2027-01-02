using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Avalonia.Threading;
using QuickProtect.App.Platform;
using QuickProtect.Core.Services;
using Tmds.DBus.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace QuickProtect.App.Tests;

/// <summary>
/// The platform sides of <see cref="IPowerSignal"/>. The logind ones need Linux
/// and dbus-daemon, like <see cref="PortalGlobalHotkeyTests"/>, and say so in
/// the test output where they are skipped.
/// </summary>
public sealed class PowerEventsTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<string> _events = new();

    private PowerSignal Signal()
    {
        var signal = new PowerSignal();
        signal.Suspending += () => _events.Enqueue("suspending");
        signal.Resumed += () => _events.Enqueue("resumed");
        return signal;
    }

    // MARK: - The UI thread

    [Fact]
    public void Waking_and_sleeping_again_at_once_reach_the_app_in_that_order() => UiThread.Run(() =>
    {
        Dispatcher.UIThread.RunJobs();
        using var signal = new PowerSignal(PowerSignalFactory.RunOnUiThread);
        signal.Suspending += () => _events.Enqueue("suspending");
        signal.Resumed += () => _events.Enqueue("resumed");
        ViewModelHarness.Pump(Task.Run(signal.ReportSuspending));

        // The UI thread is busy until both are waiting for it.
        Task.Run(signal.ReportResumed).Wait();
        var sleeps = Task.Run(signal.ReportSuspending);
        Assert.True(SpinWait.SpinUntil(() => signal.IsSuspended, Timeout));
        Thread.Sleep(50);
        ViewModelHarness.Pump(sleeps);
        Assert.Equal(new[] { "suspending", "resumed", "suspending" }, _events);
    });

    // MARK: - Windows

    [Fact]
    public void Windows_two_notices_of_one_waking_count_once()
    {
        using var signal = Signal();
        using var events = new WindowsPowerEvents(signal);
        events.Handle(WindowsPowerEvents.Suspend);
        events.Handle(WindowsPowerEvents.ResumeAutomatic);
        events.Handle(WindowsPowerEvents.ResumeSuspend); // the user is there
        Assert.Equal(new[] { "suspending", "resumed" }, _events);
    }

    [Fact]
    public void Windows_other_power_events_are_ignored()
    {
        using var signal = Signal();
        using var events = new WindowsPowerEvents(signal);
        events.Handle(10); // PBT_APMPOWERSTATUSCHANGE: plugged in
        Assert.Empty(_events);
    }

    /// <summary>Against the real API: a wrong signature or structure would fail or crash here.</summary>
    [Fact]
    public void Windows_accepts_the_registration()
    {
        if (!OperatingSystem.IsWindows()) return;
        var log = new ConcurrentQueue<string>();
        using var signal = Signal();
        using (new WindowsPowerEvents(signal, log.Enqueue)) { }
        Assert.Empty(log);
    }

    // MARK: - Linux

    [Fact]
    public async Task Logind_sleep_waits_until_the_handlers_are_done()
    {
        if (!await StartBusAsync()) return;
        using var bus = _bus!;
        using var logind = await FakeLogind.StartAsync(bus.Address, canInhibit: true);
        var log = new ConcurrentQueue<string>();
        using var signal = Signal();
        bool? heldDuringHandler = null;
        signal.Suspending += () => heldDuringHandler = logind.IsInhibited;
        signal.Attach(new LogindPowerEvents(signal, bus.Address, log.Enqueue));
        await WaitUntil(() => logind.IsInhibited, $"the inhibitor; log: {string.Join(" | ", log)}");
        Assert.Equal("sleep/delay", logind.Inhibition);

        logind.EmitPrepareForSleep(true);
        await WaitUntil(() => !logind.IsInhibited, "the inhibitor's release");
        Assert.True(heldDuringHandler);
        Assert.Equal(new[] { "suspending" }, _events);

        logind.EmitPrepareForSleep(false);
        await WaitUntil(() => _events.Count == 2, "the resume");
        Assert.Equal(new[] { "suspending", "resumed" }, _events);
        // For the next time.
        await WaitUntil(() => logind.IsInhibited, "another inhibitor");
        Assert.Empty(log);
    }

    [Fact]
    public async Task Logind_that_refuses_the_inhibitor_still_announces_sleep()
    {
        if (!await StartBusAsync()) return;
        using var bus = _bus!;
        using var logind = await FakeLogind.StartAsync(bus.Address, canInhibit: false);
        var log = new ConcurrentQueue<string>();
        using var signal = Signal();
        var events = new LogindPowerEvents(signal, bus.Address, log.Enqueue);
        signal.Attach(events);
        await events.Started.WaitAsync(Timeout);
        Assert.Contains(log, line => line.Contains("won't wait"));

        logind.EmitPrepareForSleep(true);
        logind.EmitPrepareForSleep(false);
        await WaitUntil(() => _events.Count == 2, "both events");
        Assert.Equal(new[] { "suspending", "resumed" }, _events);
    }

    /// <summary>A system without logind: the app runs as before, without the events.</summary>
    [Fact]
    public async Task Without_logind_nothing_happens()
    {
        if (!await StartBusAsync()) return;
        using var bus = _bus!;
        var log = new ConcurrentQueue<string>();
        using var signal = Signal();
        var events = new LogindPowerEvents(signal, bus.Address, log.Enqueue);
        signal.Attach(events);
        await events.Started.WaitAsync(Timeout);
        Assert.Single(log);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Without_a_system_bus_nothing_happens()
    {
        foreach (var address in new[] { null, "unix:path=/nonexistent/quickprotect-bus" })
        {
            var log = new ConcurrentQueue<string>();
            using var signal = Signal();
            var events = new LogindPowerEvents(signal, address, log.Enqueue);
            signal.Attach(events);
            await events.Started.WaitAsync(Timeout);
            Assert.Single(log);
        }
        Assert.Empty(_events);
    }

    private PrivateBus? _bus;

    private async Task<bool> StartBusAsync()
    {
        if (!OperatingSystem.IsLinux() || PrivateBus.FindDaemon() is not { } daemon)
        {
            output.WriteLine("Skipped: needs Linux and dbus-daemon.");
            return false;
        }
        _bus = await PrivateBus.StartAsync(daemon);
        return true;
    }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Timeout) Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    /// <summary>org.freedesktop.login1, as far as sleep goes: hands out a pipe per inhibitor, like the real one.</summary>
    private sealed class FakeLogind : IPathMethodHandler, IDisposable
    {
        private const string Interface = "org.freedesktop.login1.Manager";

        private readonly DBusConnection _connection;
        private readonly bool _canInhibit;
        private volatile bool _isInhibited;

        private FakeLogind(DBusConnection connection, bool canInhibit)
        {
            _connection = connection;
            _canInhibit = canInhibit;
        }

        public string Path => "/org/freedesktop/login1";
        public bool HandlesChildPaths => false;
        public bool IsInhibited => _isInhibited;
        public string? Inhibition { get; private set; }

        public static async Task<FakeLogind> StartAsync(string address, bool canInhibit)
        {
            var connection = new DBusConnection(address);
            try
            {
                await connection.ConnectAsync().AsTask().WaitAsync(Timeout);
                var logind = new FakeLogind(connection, canInhibit);
                connection.AddMethodHandler(logind);
                await connection.RequestNameAsync("org.freedesktop.login1").WaitAsync(Timeout);
                return logind;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.MemberAsString != "Inhibit")
            {
                context.ReplyUnknownMethodError();
                return default;
            }
            if (!_canInhibit)
            {
                context.ReplyError("org.freedesktop.DBus.Error.AccessDenied", "no");
                return default;
            }
            var reader = context.Request.GetBodyReader();
            var what = reader.ReadString();
            reader.ReadString();
            reader.ReadString();
            Inhibition = $"{what}/{reader.ReadString()}";

            var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            using (var writer = context.CreateReplyWriter("h"))
            {
                // Takes the handle over and closes it once sent.
                writer.WriteHandle(pipe.ClientSafePipeHandle);
                context.Reply(writer.CreateMessage());
            }
            _isInhibited = true;
            _ = Task.Run(() =>
            {
                using (pipe) _ = pipe.ReadByte(); // ends once the last copy is closed
                _isInhibited = false;
            });
            return default;
        }

        public void EmitPrepareForSleep(bool sleeps)
        {
            using var writer = _connection.GetMessageWriter();
            writer.WriteSignalHeader(path: Path, @interface: Interface, member: "PrepareForSleep", signature: "b");
            writer.WriteBool(sleeps);
            Assert.True(_connection.TrySendMessage(writer.CreateMessage()));
        }

        public void Dispose() => _connection.Dispose();
    }
}
