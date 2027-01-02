using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Threading;
using Microsoft.Win32.SafeHandles;
using QuickProtect.Core.Services;
using Tmds.DBus.Protocol;

namespace QuickProtect.App.Platform;

/// <summary>Creates this platform's <see cref="IPowerSignal"/>.</summary>
public static class PowerSignalFactory
{
    /// <summary>
    /// How long sleep waits for the handlers. Windows allows a callback about
    /// two seconds, logind five by default.
    /// </summary>
    private static readonly TimeSpan SuspendLimit = TimeSpan.FromSeconds(2);

    public static IPowerSignal Create()
    {
        var signal = new PowerSignal(RunOnUiThread);
        if (OperatingSystem.IsWindows()) signal.Attach(new WindowsPowerEvents(signal, Log.Line));
        else if (OperatingSystem.IsLinux()) signal.Attach(new LogindPowerEvents(signal, DBusAddress.System, Log.Line));
        return signal;
    }

    internal static void RunOnUiThread(Action handlers, bool wait)
    {
        // Both at one priority: a computer that sleeps again right after waking
        // must not have the two change places.
        if (!wait)
        {
            Dispatcher.UIThread.Post(handlers, DispatcherPriority.Send);
            return;
        }
        // Not disposed: after a timeout the handlers still set it.
        var done = new ManualResetEventSlim(false);
        Dispatcher.UIThread.Post(() =>
        {
            handlers();
            done.Set();
        }, DispatcherPriority.Send);
        if (!done.Wait(SuspendLimit)) Log.Line("[Power] going to sleep before every stream had ended");
    }
}

/// <summary>
/// Windows' suspend and resume notices. By callback, because the window message
/// (<c>WM_POWERBROADCAST</c>) needs a window, and the app often has none.
/// </summary>
internal sealed class WindowsPowerEvents : IDisposable
{
    internal const uint Suspend = 4;          // PBT_APMSUSPEND
    internal const uint ResumeSuspend = 7;    // PBT_APMRESUMESUSPEND: a user is there; follows ResumeAutomatic
    internal const uint ResumeAutomatic = 18; // PBT_APMRESUMEAUTOMATIC: sent on every resume
    private const uint NotifyCallback = 2;    // DEVICE_NOTIFY_CALLBACK

    private readonly PowerSignal _signal;
    // Windows keeps only the function pointer.
    private readonly PowerCallback _callback;
    private IntPtr _registration;

    [SupportedOSPlatform("windows")]
    public WindowsPowerEvents(PowerSignal signal, Action<string> log) : this(signal)
    {
        var recipient = new SubscribeParameters { Callback = Marshal.GetFunctionPointerForDelegate(_callback) };
        var error = PowerRegisterSuspendResumeNotification(NotifyCallback, ref recipient, out _registration);
        if (error != 0) log($"[Power] Windows won't announce sleep (error {error})");
    }

    /// <summary>Test seam: nothing registered.</summary>
    internal WindowsPowerEvents(PowerSignal signal)
    {
        _signal = signal;
        _callback = (_, type, _) =>
        {
            Handle(type);
            return 0;
        };
    }

    internal void Handle(uint type)
    {
        switch (type)
        {
            case Suspend:
                _signal.ReportSuspending();
                break;
            case ResumeAutomatic:
            // Only if the other one was missed: the two are one waking.
            case ResumeSuspend when _signal.IsSuspended:
                _signal.ReportResumed();
                break;
        }
    }

    public void Dispose()
    {
        if (_registration == IntPtr.Zero) return;
        if (OperatingSystem.IsWindows()) _ = PowerUnregisterSuspendResumeNotification(_registration);
        _registration = IntPtr.Zero;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint PowerCallback(IntPtr context, uint type, IntPtr setting);

    /// <summary><c>DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref SubscribeParameters recipient, out IntPtr registration);
    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);
}

/// <summary>
/// logind's <c>PrepareForSleep</c> on the system bus (systemd, and elogind
/// elsewhere). It announces sleep without waiting for anyone, unless someone
/// holds a "delay" inhibitor; this holds one while the computer is awake.
/// Without logind the log says so, and no events come.
/// </summary>
internal sealed class LogindPowerEvents : IDisposable
{
    private const string Service = "org.freedesktop.login1";
    private const string ServicePath = "/org/freedesktop/login1";
    private const string Manager = "org.freedesktop.login1.Manager";

    private readonly PowerSignal _signal;
    private readonly Action<string> _log;
    private readonly DBusConnection? _connection;
    private readonly object _gate = new();
    private SafeFileHandle? _inhibitor;
    private bool _disposed;

    public LogindPowerEvents(PowerSignal signal, string? busAddress, Action<string> log)
    {
        _signal = signal;
        _log = log;
        if (busAddress == null)
        {
            log("[Power] no system bus; sleep isn't announced");
            return;
        }
        _connection = new DBusConnection(busAddress);
        Started = StartAsync(_connection);
    }

    /// <summary>Completes once it listens (or can't), so tests can await it.</summary>
    internal Task Started { get; } = Task.CompletedTask;

    private async Task StartAsync(DBusConnection connection)
    {
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            await connection.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = Service,
                    Path = ServicePath,
                    Interface = Manager,
                    Member = "PrepareForSleep",
                },
                static (m, _) => m.GetBodyReader().ReadBool(),
                // Must not throw; see PortalGlobalHotkey.
                n =>
                {
                    if (n.HasValue) OnPrepareForSleep(connection, n.Value);
                },
                flags: ObserverFlags.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            if (!_disposed) _log($"[Power] can't reach the system bus; sleep isn't announced ({e.Message})");
            return;
        }
        await InhibitAsync(connection).ConfigureAwait(false);
    }

    private void OnPrepareForSleep(DBusConnection connection, bool sleeps)
    {
        if (sleeps)
        {
            _signal.ReportSuspending();
            Release(); // now it may sleep
        }
        else
        {
            _signal.ReportResumed();
            _ = InhibitAsync(connection);
        }
    }

    private async Task InhibitAsync(DBusConnection connection)
    {
        try
        {
            var handle = await connection.CallMethodAsync(InhibitMessage(connection),
                static (m, _) => m.GetBodyReader().ReadHandle<SafeFileHandle>()).ConfigureAwait(false);
            lock (_gate)
            {
                _inhibitor?.Dispose();
                _inhibitor = _disposed ? null : handle;
                if (_disposed) handle?.Dispose();
            }
        }
        catch (Exception e) when (e is DBusExceptionBase or IOException or ObjectDisposedException)
        {
            if (!_disposed) _log($"[Power] sleep won't wait for the streams to end ({e.Message})");
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            _inhibitor?.Dispose();
            _inhibitor = null;
        }
    }

    private static MessageBuffer InhibitMessage(DBusConnection connection)
    {
        using var w = connection.GetMessageWriter();
        w.WriteMethodCallHeader(destination: Service, path: ServicePath,
            @interface: Manager, member: "Inhibit", signature: "ssss");
        w.WriteString("sleep");
        w.WriteString("QuickProtect");
        w.WriteString("Ending the camera streams");
        w.WriteString("delay");
        return w.CreateMessage();
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Release();
        _connection?.Dispose();
    }
}
