using QuickProtect.Core.Services;
using Tmds.DBus.Protocol;

namespace QuickProtect.App.Platform;

/// <summary>
/// Whether the screen is locked, as systemd-logind's <c>LockedHint</c> has it.
/// GNOME and KDE set it; where nobody does, it stays false. Hyprland is asked
/// directly (<see cref="Hyprland.IsInSight"/>).
/// </summary>
internal sealed class LinuxScreenLock : IDisposable
{
    private const string Service = "org.freedesktop.login1";
    private const string Session = "org.freedesktop.login1.Session";
    private const string Properties = "org.freedesktop.DBus.Properties";

    private readonly DBusConnection? _connection;
    private volatile bool _isLocked;
    private volatile bool _disposed;

    public LinuxScreenLock() : this(DBusAddress.System) { }

    /// <summary>Test seam: a private bus.</summary>
    internal LinuxScreenLock(string? busAddress)
    {
        if (busAddress == null) return;
        _connection = new DBusConnection(busAddress);
        Started = StartAsync(_connection);
    }

    public bool IsLocked => _isLocked;

    /// <summary>Completes once it follows the session (or can't), so tests can await it.</summary>
    internal Task Started { get; } = Task.CompletedTask;

    private async Task StartAsync(DBusConnection connection)
    {
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            // "auto" is the user's graphical session when the app runs outside of any.
            var session = await connection.CallMethodAsync(Call(connection, "/org/freedesktop/login1", "org.freedesktop.login1.Manager", "GetSession", "auto"),
                static (m, _) => m.GetBodyReader().ReadObjectPathAsString()).ConfigureAwait(false);
            await connection.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Sender = Service,
                    Path = session,
                    Interface = Properties,
                    Member = "PropertiesChanged",
                },
                static (m, _) => true,
                // Must not throw; see PortalGlobalHotkey.
                n =>
                {
                    if (n.HasValue) _ = ReadAsync(connection, session);
                },
                emitOnCapturedContext: false, flags: ObserverFlags.None).ConfigureAwait(false);
            await ReadAsync(connection, session).ConfigureAwait(false);
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            if (!_disposed) Log.Line($"[Alerts] can't tell whether the screen is locked ({e.Message})");
        }
    }

    private async Task ReadAsync(DBusConnection connection, string session)
    {
        try
        {
            _isLocked = await connection.CallMethodAsync(Call(connection, session, Properties, "Get", Session, "LockedHint"),
                static (m, _) => m.GetBodyReader().ReadVariantValue()).ConfigureAwait(false) is { Type: VariantValueType.Bool } locked && locked.GetBool();
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            // Better a notification too many than one that is missing.
            _isLocked = false;
            if (!_disposed) Log.Line($"[Alerts] can't tell whether the screen is locked ({e.Message})");
        }
    }

    private static bool IsBusFailure(Exception e)
        => e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException or ObjectDisposedException;

    private static MessageBuffer Call(DBusConnection connection, string path, string @interface, string member, params string[] arguments)
    {
        using var w = connection.GetMessageWriter();
        w.WriteMethodCallHeader(destination: Service, path: path, @interface: @interface, member: member,
            signature: new string('s', arguments.Length));
        foreach (var argument in arguments) w.WriteString(argument);
        return w.CreateMessage();
    }

    public void Dispose()
    {
        _disposed = true;
        _connection?.Dispose();
    }
}
