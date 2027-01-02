using Avalonia.Media.Imaging;
using Avalonia.Platform;
using QuickProtect.Core.Services;
using Tmds.DBus.Protocol;

namespace QuickProtect.App.Platform;

/// <summary>
/// Alerts through <c>org.freedesktop.Notifications</c>, which every desktop's
/// notification service answers (GNOME, KDE, mako, dunst, Omarchy's shell).
/// The tarball and the AUR package are the same to it: no identity is needed,
/// only an app's name and, for the icon, its desktop entry.
/// A click reaches the app only while it runs.
/// </summary>
internal sealed class LinuxNotifications : IAlertNotifier
{
    private const string Service = "org.freedesktop.Notifications";
    private const string ServicePath = "/org/freedesktop/Notifications";
    /// <summary>The freedesktop name for "the notification itself was clicked".</summary>
    private const string DefaultAction = "default";
    private const string RecordingAction = "recording";
    /// <summary>Notifications can stay in the desktop's list, so their clicks are kept for long.</summary>
    private const int RememberedClicks = 200;
    private const int ImageWidth = 480;

    private readonly string? _busAddress;
    private readonly Action<string> _log;
    private readonly Action _playSound;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<uint, AlertLink> _posted = new();
    private readonly Queue<uint> _order = new();
    private DBusConnection? _connection;
    private HashSet<string> _capabilities = new();
    private bool _disposed;

    public LinuxNotifications(Action<string> log) : this(DBusAddress.Session, log, AlertSound.Play) { }

    /// <summary>Test seam: a private bus, a log and a sound to assert on.</summary>
    internal LinuxNotifications(string? busAddress, Action<string> log, Action playSound)
    {
        _busAddress = busAddress;
        _log = log;
        _playSound = playSound;
    }

    public NotificationAccess Access { get; private set; }
    public event Action? AccessChanged;
    public event Action<AlertLink>? Clicked;

    /// <summary>Every desktop keeps this elsewhere, and most don't tell an app that it is switched off.</summary>
    public bool HasSystemSettings => false;
    public void OpenSystemSettings() { }

    public async Task RefreshAccessAsync()
    {
        // The connection kept since the last notification may have died in the meantime.
        if (!await AskAsync(again: IsConnected).ConfigureAwait(false)) await AskAsync(again: false).ConfigureAwait(false);
    }

    private bool IsConnected
    {
        get
        {
            lock (_gate) return _connection != null;
        }
    }

    /// <summary>Whether that settled it; false only when the connection was lost and asking <paramref name="again"/> makes sense.</summary>
    private async Task<bool> AskAsync(bool again)
    {
        try
        {
            var connection = await ConnectAsync().ConfigureAwait(false);
            if (connection == null)
            {
                SetAccess(NotificationAccess.Unavailable);
                return true;
            }
            var capabilities = await connection.CallMethodAsync(Call(connection, "GetCapabilities"),
                static (m, _) => m.GetBodyReader().ReadArrayOfString()).ConfigureAwait(false);
            _capabilities = capabilities.ToHashSet();
            SetAccess(NotificationAccess.Allowed);
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            if (again && e is not DBusErrorReplyException)
            {
                _log($"[Alerts] connecting to the session bus again ({e.Message})");
                Drop();
                return false;
            }
            Unreachable(e);
        }
        return true;
    }

    /// <summary>The images travel with the notifications; the app keeps none.</summary>
    public Task ForgetAsync() => Task.CompletedTask;

    public async Task PostAsync(AlertNotice notice)
    {
        // What the service can do: a button nobody draws would be a promise, and
        // it may have been replaced since the last notification.
        await RefreshAccessAsync().ConfigureAwait(false);
        if (Access != NotificationAccess.Allowed)
        {
            _log("[Alerts] not shown: no notification service answers");
            return;
        }
        try
        {
            if (await ConnectAsync().ConfigureAwait(false) is not { } connection) return;
            var image = notice.Jpeg is { } jpeg ? Decode(jpeg) : null;
            var id = await connection.CallMethodAsync(NotifyMessage(connection, notice, _capabilities, image),
                static (m, _) => m.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
            Remember(id, new AlertLink(notice.CameraId, notice.StartedAt, OpensRecording: false));
            if (notice.Sound && !_capabilities.Contains("sound")) _playSound();
        }
        catch (Exception e) when (IsBusFailure(e))
        {
            Unreachable(e);
        }
    }

    // MARK: - The bus

    private static bool IsBusFailure(Exception e)
        => e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException or ObjectDisposedException;

    private void Unreachable(Exception e)
    {
        if (_disposed) return;
        _log($"[Alerts] no notification service ({e.Message})");
        // A call the service refused leaves the connection as it is.
        if (e is not DBusErrorReplyException) Drop();
        SetAccess(NotificationAccess.Unavailable);
    }

    private void SetAccess(NotificationAccess access)
    {
        if (_disposed || Access == access) return;
        Access = access;
        AccessChanged?.Invoke();
    }

    private void Drop()
    {
        DBusConnection? connection;
        lock (_gate)
        {
            (connection, _connection) = (_connection, null);
            _posted.Clear();
            _order.Clear();
        }
        // Outside the lock: it waits for a signal just being handled, and that
        // one takes the lock.
        connection?.Dispose();
    }

    /// <summary>The connection, listening for clicks; null without a session bus.</summary>
    private async Task<DBusConnection?> ConnectAsync()
    {
        if (_busAddress == null) return null;
        await _connecting.WaitAsync().ConfigureAwait(false);
        DBusConnection? fresh = null;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_connection != null) return _connection;
            }
            fresh = new DBusConnection(_busAddress);
            await fresh.ConnectAsync().ConfigureAwait(false);
            await ListenAsync(fresh).ConfigureAwait(false);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _connection = fresh;
                fresh = null;
                return _connection;
            }
        }
        finally
        {
            fresh?.Dispose();
            _connecting.Release();
        }
    }

    private async Task ListenAsync(DBusConnection connection)
    {
        await connection.AddMatchAsync(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = Service,
                Path = ServicePath,
                Interface = Service,
                Member = "ActionInvoked",
            },
            static (m, _) =>
            {
                var r = m.GetBodyReader();
                return (Id: r.ReadUInt32(), Action: r.ReadString());
            },
            // Must not throw; see PortalGlobalHotkey.
            n =>
            {
                if (n.HasValue) OnAction(n.Value.Id, n.Value.Action);
            },
            emitOnCapturedContext: false, flags: ObserverFlags.None).ConfigureAwait(false);
        // Another service numbers its notifications from the start again: an old
        // number would then be somebody else's.
        await connection.AddMatchAsync(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = "org.freedesktop.DBus",
                Interface = "org.freedesktop.DBus",
                Member = "NameOwnerChanged",
                Arg0 = Service,
            },
            static (m, _) => true,
            n =>
            {
                if (!n.HasValue) return;
                lock (_gate)
                {
                    _posted.Clear();
                    _order.Clear();
                }
                _ = RefreshAccessAsync();
            },
            emitOnCapturedContext: false, flags: ObserverFlags.None).ConfigureAwait(false);
    }

    private void Remember(uint id, AlertLink link)
    {
        lock (_gate)
        {
            if (_posted.TryAdd(id, link)) _order.Enqueue(id);
            else _posted[id] = link;
            while (_order.Count > RememberedClicks) _posted.Remove(_order.Dequeue());
        }
    }

    private void OnAction(uint id, string action)
    {
        AlertLink? link;
        lock (_gate) link = _posted.GetValueOrDefault(id);
        if (link == null) return; // another app's
        if (action == RecordingAction) Clicked?.Invoke(link with { OpensRecording = true });
        else if (action == DefaultAction) Clicked?.Invoke(link);
    }

    // MARK: - Messages

    private static MessageBuffer Call(DBusConnection connection, string member)
    {
        using var w = connection.GetMessageWriter();
        w.WriteMethodCallHeader(destination: Service, path: ServicePath, @interface: Service, member: member);
        return w.CreateMessage();
    }

    /// <summary>The image as the specification wants it: rows of red, green and blue.</summary>
    internal sealed record Pixels(int Width, int Height, byte[] Rgb);

    private static MessageBuffer NotifyMessage(DBusConnection connection, AlertNotice notice,
        HashSet<string> capabilities, Pixels? image)
    {
        using var w = connection.GetMessageWriter();
        w.WriteMethodCallHeader(destination: Service, path: ServicePath, @interface: Service,
            member: "Notify", signature: "susssasa{sv}i");
        w.WriteString("QuickProtect");
        w.WriteUInt32(0); // replaces nothing
        w.WriteString("quickprotect"); // the icon
        w.WriteString(notice.Title);
        w.WriteString(Body(notice, capabilities));
        w.WriteArray(capabilities.Contains("actions")
            ? new[] { DefaultAction, Localization.Loc.Get("Show in the camera panel"), RecordingAction, Localization.Loc.Get("Open Recording") }
            : []);
        var hints = w.WriteDictionaryStart();
        w.WriteDictionaryEntryStart();
        w.WriteString("desktop-entry");
        w.WriteVariantString("quickprotect");
        w.WriteDictionaryEntryStart();
        if (notice.Sound && capabilities.Contains("sound"))
        {
            w.WriteString("sound-name");
            w.WriteVariantString("message-new-instant");
        }
        else
        {
            // Also where the app plays its own: some services play one without saying so.
            w.WriteString("suppress-sound");
            w.WriteVariantBool(true);
        }
        if (image != null)
        {
            w.WriteDictionaryEntryStart();
            w.WriteString("image-data");
            w.WriteSignature("(iiibiiay)");
            w.WriteStructureStart();
            w.WriteInt32(image.Width);
            w.WriteInt32(image.Height);
            w.WriteInt32(image.Width * 3); // bytes per row
            w.WriteBool(false); // no alpha
            w.WriteInt32(8); // bits per sample
            w.WriteInt32(3); // channels
            w.WriteArray(image.Rgb);
        }
        w.WriteDictionaryEnd(hints);
        w.WriteInt32(-1); // as long as the desktop likes
        return w.CreateMessage();
    }

    /// <summary>Where the service reads markup, a site called "A &amp; B" has to be escaped.</summary>
    private static string Body(AlertNotice notice, HashSet<string> capabilities)
    {
        if (notice.Body is not { } body || !capabilities.Contains("body")) return "";
        return capabilities.Contains("body-markup")
            ? body.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            : body;
    }

    /// <summary>Null, and the notification without an image, when it isn't one.</summary>
    private Pixels? Decode(byte[] jpeg)
    {
        try
        {
            using var stream = new MemoryStream(jpeg);
            using var bitmap = WriteableBitmap.DecodeToWidth(stream, ImageWidth);
            using var locked = bitmap.Lock();
            return ToRgb(locked);
        }
        catch (Exception e)
        {
            _log($"[Alerts] still image not attached: {e.Message}");
            return null;
        }
    }

    private static unsafe Pixels ToRgb(ILockedFramebuffer source)
    {
        var (width, height) = (source.Size.Width, source.Size.Height);
        // Skia hands out 32 bits per pixel, blue or red first.
        var redFirst = source.Format == PixelFormats.Rgba8888;
        if (!redFirst && source.Format != PixelFormats.Bgra8888) throw new NotSupportedException($"pixel format {source.Format}");
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            var row = (byte*)source.Address + y * source.RowBytes;
            var target = y * width * 3;
            for (var x = 0; x < width; x++, row += 4, target += 3)
            {
                rgb[target] = row[redFirst ? 0 : 2];
                rgb[target + 1] = row[1];
                rgb[target + 2] = row[redFirst ? 2 : 0];
            }
        }
        return new Pixels(width, height, rgb);
    }

    public void Dispose()
    {
        _disposed = true;
        Drop();
    }
}
