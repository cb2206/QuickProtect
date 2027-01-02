using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Platform;

/// <summary>
/// Hyprland integration, so the tray panel works on a tiling compositor.
///
/// The panel is a popover that hides when it loses focus. Hyprland (Omarchy's
/// default) focuses whatever window the pointer is over (<c>follow_mouse = 1</c>),
/// so the pointer crossing a tiled window on its way from the bar to the panel
/// already counts as leaving it, and the panel hides before it can be clicked.
/// Neither the app nor the compositor's event socket can tell that hover apart
/// from a real click elsewhere, so on Hyprland the panel becomes an overlay
/// instead, the way Omarchy presents 1Password: a floating, centered window
/// that stays up until it is dismissed on purpose (tray icon, hotkey, Escape,
/// its close button, SUPER+W) or the user switches workspace.
///
/// The app runs through XWayland (Avalonia 12 has no production Wayland
/// backend, and none with layer-shell), so it cannot become a real shell popup.
/// Marking its windows as X11 utility windows makes Hyprland float them without
/// any user window rule; the compositor's IPC socket supplies the focused
/// monitor, pinning and workspace events.
/// </summary>
internal static class Hyprland
{
    private static readonly Lazy<string?> SocketDirectory = new(FindSocketDirectory);

    /// <summary>True inside a Hyprland session with a reachable IPC socket directory.</summary>
    public static bool IsRunning => SocketDirectory.Value != null;

    private static string? FindSocketDirectory()
    {
        if (!OperatingSystem.IsLinux()) return null;
        var signature = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(runtime)) return null;
        var dir = Path.Combine(runtime, "hypr", signature);
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// Makes Hyprland float <paramref name="window"/> instead of tiling it: it
    /// floats XWayland windows of the utility type on its own. Must run before
    /// the window is first shown, while the type can still steer the mapping.
    /// </summary>
    public static void FloatWindow(Window window) =>
        X11Properties.SetNetWmWindowType(window, X11NetWmWindowType.Utility);

    /// <summary>
    /// Sends one request over the command socket (<c>hyprctl</c>'s protocol:
    /// <c>j/monitors</c>, <c>dispatch …</c>) and returns the reply, or null when
    /// Hyprland is unreachable.
    /// </summary>
    public static string? Request(string command)
    {
        if (SocketDirectory.Value is not { } dir) return null;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.SendTimeout = 500;
            socket.ReceiveTimeout = 500;
            socket.Connect(new UnixDomainSocketEndPoint(Path.Combine(dir, ".socket.sock")));
            socket.Send(Encoding.UTF8.GetBytes(command));
            using var reply = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = socket.Receive(buffer)) > 0) reply.Write(buffer, 0, read);
            return Encoding.UTF8.GetString(reply.ToArray());
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            Log.Line($"[Hyprland] request \"{command}\" failed: {e.Message}");
            return null;
        }
    }

    /// <summary>A monitor as <c>hyprctl monitors</c> reports it, in its own (physical) pixels.</summary>
    internal sealed record Monitor(string Name, int Width, int Height, double Scale,
        int ReservedLeft, int ReservedTop, int ReservedRight, int ReservedBottom, bool Focused = false, int Workspace = 0, int Id = -1);

    /// <summary>The monitor with keyboard focus — where the user is looking.</summary>
    public static Monitor? FocusedMonitor() => Monitors().FirstOrDefault(m => m.Focused);

    /// <summary>Every connected monitor; empty when Hyprland is unreachable.</summary>
    public static IReadOnlyList<Monitor> Monitors()
    {
        var json = Request("j/monitors");
        if (json == null) return [];
        try
        {
            return ParseMonitors(json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Log.Line($"[Hyprland] unreadable monitor list: {e.Message}");
            return [];
        }
    }

    /// <summary>
    /// X11 screen pixels per Hyprland logical pixel for a screen showing
    /// <paramref name="monitor"/>: the monitor scale when XWayland runs unscaled
    /// (<c>force_zero_scaling</c>, Omarchy's default), else 1.
    /// </summary>
    public static double PixelsPerLogical(Avalonia.PixelRect screenBounds, Monitor monitor) =>
        monitor.Width > 0 ? screenBounds.Width / (monitor.Width / monitor.Scale) : 1;

    /// <summary>
    /// X11 apps get a display's real pixels and have to scale themselves
    /// (<c>force_zero_scaling</c>); otherwise Hyprland enlarges what they draw.
    /// </summary>
    public static bool LeavesXWaylandUnscaled()
    {
        var json = Request("j/getoption xwayland:force_zero_scaling");
        if (json == null) return false;
        try
        {
            return ParseSwitch(json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Log.Line($"[Hyprland] unreadable option: {e.Message}");
            return false;
        }
    }

    /// <summary>An on/off option: a bool, an int in older versions.</summary>
    internal static bool ParseSwitch(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("bool", out var on) ? on.GetBoolean()
            : doc.RootElement.GetProperty("int").GetInt32() != 0;
    }

    /// <summary>
    /// The pointer in Hyprland's global logical coordinates. Unlike positions an
    /// X11 client reports relative to its own window, it stays exact while that
    /// window is being moved underneath the pointer.
    /// </summary>
    public static Avalonia.Point? CursorPosition()
    {
        var json = Request("j/cursorpos");
        if (json == null) return null;
        try
        {
            return ParseCursorPosition(json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Log.Line($"[Hyprland] unreadable cursor position: {e.Message}");
            return null;
        }
    }

    internal static Avalonia.Point ParseCursorPosition(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new Avalonia.Point(doc.RootElement.GetProperty("x").GetDouble(),
            doc.RootElement.GetProperty("y").GetDouble());
    }

    internal static Monitor? ParseFocusedMonitor(string json) => ParseMonitors(json).FirstOrDefault(m => m.Focused);

    internal static IReadOnlyList<Monitor> ParseMonitors(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var monitors = new List<Monitor>();
        foreach (var m in doc.RootElement.EnumerateArray())
        {
            // reserved: [left, top, right, bottom] in logical pixels (the bar's strip).
            var reserved = m.TryGetProperty("reserved", out var r)
                ? r.EnumerateArray().Select(v => v.GetInt32()).ToArray()
                : [];
            int At(int i) => i < reserved.Length ? reserved[i] : 0;
            // Hyprland gives the size before the monitor is turned; odd transforms are a quarter turn.
            var turned = m.TryGetProperty("transform", out var t) && t.GetInt32() % 2 == 1;
            monitors.Add(new Monitor(m.GetProperty("name").GetString() ?? "",
                m.GetProperty(turned ? "height" : "width").GetInt32(), m.GetProperty(turned ? "width" : "height").GetInt32(),
                m.GetProperty("scale").GetDouble(), At(0), At(1), At(2), At(3),
                m.TryGetProperty("focused", out var focused) && focused.GetBoolean(),
                m.TryGetProperty("activeWorkspace", out var ws) && ws.TryGetProperty("id", out var wsId) ? wsId.GetInt32() : 0,
                m.TryGetProperty("id", out var id) ? id.GetInt32() : -1));
        }
        return monitors;
    }

    /// <summary>
    /// Shows this process's window titled <paramref name="title"/> on every
    /// workspace (Hyprland's <c>pin</c>) — the macOS "all Spaces" behavior of
    /// pinned camera windows. <c>pin</c> toggles, so an already pinned window is
    /// left alone.
    /// </summary>
    public static void PinWindow(string title)
    {
        if (OwnWindow(title) is { Pinned: false } client)
            Dispatch($"hl.dsp.window.pin({{ window = \"address:{client.Address}\" }})",
                $"pin address:{client.Address}");
    }

    /// <summary>
    /// Gives this process's window titled <paramref name="title"/> keyboard
    /// focus. Hyprland ignores an X11 client's own activation request, so a
    /// panel opened from the tray or hotkey would otherwise leave focus (and
    /// Escape) with the window underneath until the pointer wanders over it.
    /// Returns false while the window isn't mapped yet.
    /// </summary>
    public static bool FocusWindow(string title)
    {
        if (OwnWindow(title) is not { } client) return false;
        Dispatch($"hl.dsp.focus({{ window = \"address:{client.Address}\" }})",
            $"focuswindow address:{client.Address}");
        return true;
    }

    /// <summary>
    /// Focuses a monitor, unless it has the focus already: Hyprland opens new
    /// windows on the focused one, whatever position they ask for.
    /// </summary>
    public static void FocusMonitor(string monitorName)
    {
        // Safe to quote: the name is one Hyprland just gave for a monitor.
        if (Monitors().FirstOrDefault(m => m.Name == monitorName) is { Focused: false } monitor)
            Dispatch($"hl.dsp.focus({{ monitor = \"{monitor.Name}\" }})", $"focusmonitor {monitor.Name}");
    }

    /// <summary>Whether this process's window titled <paramref name="title"/> is on that monitor.</summary>
    public static bool IsOnMonitor(string title, string monitorName)
        => MonitorOf(title)?.Name == monitorName;

    /// <summary>The monitor this process's window titled <paramref name="title"/> is on; null while it isn't mapped.</summary>
    public static Monitor? MonitorOf(string title)
        => OwnWindow(title) is { } client ? Monitors().FirstOrDefault(m => m.Id == client.MonitorId) : null;

    /// <summary>
    /// Moves this process's window titled <paramref name="title"/> to a monitor,
    /// without taking the keyboard focus along. An X11 client can't do that
    /// itself when the monitors' scales differ: Hyprland converts the position
    /// it asks for with the scale and origin of the monitor it is still on.
    /// Returns false while the window isn't mapped yet or the monitor is unknown.
    /// </summary>
    public static bool MoveToMonitor(string title, string monitorName)
    {
        if (OwnWindow(title) is not { } client) return false;
        if (Monitors().FirstOrDefault(m => m.Name == monitorName) is not { } monitor) return false;
        // Safe to quote: the name is one Hyprland just gave for a monitor.
        Dispatch($"hl.dsp.window.move({{ monitor = \"{monitor.Name}\", follow = false, window = \"address:{client.Address}\" }})",
            $"movetoworkspacesilent {monitor.Workspace},address:{client.Address}");
        return true;
    }

    /// <summary>This process's window of that title as Hyprland sees it; null while it isn't mapped.</summary>
    public static Client? OwnWindow(string title)
    {
        var json = Request("j/clients");
        if (json == null) return null;
        try
        {
            return FindClient(json, Environment.ProcessId, title);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Log.Line($"[Hyprland] unreadable client list: {e.Message}");
            return null;
        }
    }

    /// <summary>Whether the user can see this process's window of that title; false when Hyprland doesn't say.</summary>
    public static bool IsInSight(string title)
    {
        // An older Hyprland doesn't know the request.
        if (Request("j/locked") is { } locked && locked.Contains("true", StringComparison.Ordinal)) return false;
        if (Request("j/clients") is not { } clients || Request("j/monitors") is not { } monitors) return false;
        try
        {
            return IsInSight(clients, monitors, Environment.ProcessId, title);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Line($"[Hyprland] unexpected reply: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// On a display that is on, pinned or on the workspace shown there, and not
    /// behind another window's fullscreen. (Hyprland's own "visible" is also
    /// true on a workspace nobody sees.)
    /// </summary>
    internal static bool IsInSight(string clientsJson, string monitorsJson, int pid, string title)
    {
        using var clients = JsonDocument.Parse(clientsJson);
        using var monitors = JsonDocument.Parse(monitorsJson);
        static string Name(JsonElement owner, string workspace)
            => owner.TryGetProperty(workspace, out var w) && w.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        static bool Is(JsonElement owner, string flag) => owner.TryGetProperty(flag, out var f) && f.ValueKind == JsonValueKind.True;
        static int Number(JsonElement owner, string field)
            => owner.TryGetProperty(field, out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : -1;

        // A release before 0.42 has a flag here and the kind beside it.
        static bool CoversDisplay(JsonElement client)
            => Is(client, "fullscreen") ? Number(client, "fullscreenMode") != 1 : (Math.Max(Number(client, "fullscreen"), 0) & 2) != 0;

        var all = clients.RootElement.EnumerateArray().ToList();
        var own = all.FindIndex(c => Number(c, "pid") == pid && c.TryGetProperty("title", out var t) && t.GetString() == title);
        if (own < 0 || Is(all[own], "hidden")) return false;
        foreach (var monitor in monitors.RootElement.EnumerateArray())
        {
            if (Number(monitor, "id") != Number(all[own], "monitor")) continue;
            if (monitor.TryGetProperty("dpmsStatus", out var on) && on.ValueKind == JsonValueKind.False) return false;
            var (shown, special) = (Name(monitor, "activeWorkspace"), Name(monitor, "specialWorkspace"));
            bool IsShown(JsonElement client) => Name(client, "workspace") is { Length: > 0 } name && (name == shown || name == special);
            if (!Is(all[own], "pinned") && !IsShown(all[own])) return false;
            return !all.Where((c, i) => i != own && Number(c, "monitor") == Number(monitor, "id")
                                        && CoversDisplay(c) && IsShown(c)).Any();
        }
        return false;
    }

    /// <summary>
    /// Runs a dispatcher. Hyprland 0.56+ configured in Lua only takes the Lua
    /// form (<c>hl.dsp…</c>); older releases only the classic one — the same
    /// fallback Omarchy's own scripts use.
    /// </summary>
    private static void Dispatch(string lua, string classic)
    {
        if (Request($"dispatch {lua}") is "ok") return;
        if (Request($"dispatch {classic}") is not "ok")
            Log.Line($"[Hyprland] dispatcher failed: {classic}");
    }

    internal sealed record Client(string Address, bool Pinned, bool Fullscreen = false, int MonitorId = -1);

    internal static Client? FindClient(string json, int pid, string title)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            if (c.GetProperty("pid").GetInt32() != pid || c.GetProperty("title").GetString() != title) continue;
            return new Client(c.GetProperty("address").GetString() ?? "",
                c.TryGetProperty("pinned", out var p) && p.GetBoolean(),
                // 0 none, 1 maximized, 2 fullscreen (3 both).
                c.TryGetProperty("fullscreen", out var f) && f.ValueKind == JsonValueKind.Number && (f.GetInt32() & 2) != 0,
                c.TryGetProperty("monitor", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : -1);
        }
        return null;
    }

    /// <summary>Splits one event-socket line, <c>EVENT&gt;&gt;DATA</c>.</summary>
    internal static bool TryParseEvent(string line, out string name, out string data)
    {
        var split = line.IndexOf(">>", StringComparison.Ordinal);
        if (split <= 0)
        {
            name = data = "";
            return false;
        }
        name = line[..split];
        data = line[(split + 2)..];
        return true;
    }

    /// <summary>
    /// Subscribes to the event socket (<c>.socket2.sock</c>). The callback runs
    /// on a background thread with each event's name and data; dispose to stop.
    /// Null outside Hyprland.
    /// </summary>
    public static IDisposable? Subscribe(Action<string, string> onEvent)
    {
        if (SocketDirectory.Value is not { } dir) return null;
        var cts = new CancellationTokenSource();
        _ = ListenAsync(Path.Combine(dir, ".socket2.sock"), onEvent, cts.Token);
        return cts;
    }

    private static async Task ListenAsync(string path, Action<string, string> onEvent, CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
            using var reader = new StreamReader(new NetworkStream(socket, ownsSocket: false), Encoding.UTF8);
            while (await reader.ReadLineAsync(ct) is { } line)
                if (TryParseEvent(line, out var name, out var data))
                    onEvent(name, data);
        }
        catch (OperationCanceledException)
        {
            // Disposed: the subscriber is gone.
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            Log.Line($"[Hyprland] event socket closed: {e.Message}");
        }
    }
}
