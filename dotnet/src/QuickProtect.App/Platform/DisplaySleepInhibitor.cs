using QuickProtect.Core.Services;
using Tmds.DBus.Protocol;

namespace QuickProtect.App.Platform;

/// <summary>
/// Keeps the displays awake while the wall monitor is up, the way video players
/// do: <c>org.freedesktop.ScreenSaver.Inhibit</c>, which GNOME, KDE, hypridle
/// and Omarchy's shell all answer. The desktop drops the request by itself
/// when this process leaves the bus, however it ends. On Windows see
/// <see cref="WindowsDisplayRequest"/>.
/// </summary>
internal sealed class DisplaySleepInhibitor : IDisposable
{
    private const string Service = "org.freedesktop.ScreenSaver";
    private const string ServicePath = "/org/freedesktop/ScreenSaver";

    private readonly string? _busAddress;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private DBusConnection? _connection;
    private readonly WindowsDisplayRequest? _windows;

    public DisplaySleepInhibitor() : this(null, Log.Line) { }

    /// <summary>Test seam: a private bus and a log to assert on.</summary>
    internal DisplaySleepInhibitor(string? busAddress, Action<string> log)
    {
        _busAddress = busAddress;
        _log = log;
        if (OperatingSystem.IsWindows()) _windows = new WindowsDisplayRequest(log);
    }

    /// <summary>The latest request, so tests can await it.</summary>
    internal Task LastRequest { get; private set; } = Task.CompletedTask;

    public void Start()
    {
        _windows?.Start();
        if (!OperatingSystem.IsLinux()) return;
        if ((_busAddress ?? DBusAddress.Session) is not { } address)
        {
            _log("[WallMonitor] no session bus; the display may go to sleep");
            return;
        }
        DBusConnection connection;
        lock (_gate)
        {
            if (_connection != null) return;
            // A connection of its own: closing it is what ends the request.
            _connection = connection = new DBusConnection(address);
        }
        LastRequest = InhibitAsync(connection);
    }

    public void Stop()
    {
        _windows?.Stop();
        DBusConnection? connection;
        lock (_gate) (connection, _connection) = (_connection, null);
        // Outside the lock: it waits for a signal just being handled, and that
        // one takes the lock.
        connection?.Dispose();
    }

    private async Task InhibitAsync(DBusConnection connection)
    {
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            // The desktop's idle service restarts with its shell and forgets
            // every request; ask the new one again.
            await connection.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = "org.freedesktop.DBus",
                    Interface = "org.freedesktop.DBus",
                    Member = "NameOwnerChanged",
                    Arg0 = Service,
                },
                static (m, _) =>
                {
                    var r = m.GetBodyReader();
                    r.ReadString();
                    r.ReadString();
                    return r.ReadString(); // the new owner, "" when it left
                },
                n =>
                {
                    if (n.HasValue && n.Value.Length > 0) LastRequest = RequestAsync(connection);
                },
                flags: ObserverFlags.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            if (IsCurrent(connection)) _log($"[WallMonitor] can't reach the session bus; the display may go to sleep ({e.Message})");
            return;
        }
        await RequestAsync(connection).ConfigureAwait(false);
    }

    private async Task RequestAsync(DBusConnection connection)
    {
        try
        {
            await connection.CallMethodAsync(InhibitMessage(connection)).ConfigureAwait(false);
            _log("[WallMonitor] keeping the display awake");
        }
        catch (Exception e) when (e is DBusExceptionBase or IOException or ObjectDisposedException)
        {
            if (IsCurrent(connection)) _log($"[WallMonitor] this desktop has no screen saver service; the display may go to sleep ({e.Message})");
        }
    }

    /// <summary>False once stopped: errors from the closing connection are expected.</summary>
    private bool IsCurrent(DBusConnection connection)
    {
        lock (_gate) return ReferenceEquals(_connection, connection);
    }

    private static MessageBuffer InhibitMessage(DBusConnection connection)
    {
        using var w = connection.GetMessageWriter();
        w.WriteMethodCallHeader(destination: Service, path: ServicePath,
            @interface: Service, member: "Inhibit", signature: "ss");
        w.WriteString("QuickProtect");
        w.WriteString("Wall monitor");
        return w.CreateMessage();
    }

    public void Dispose() => Stop();
}
