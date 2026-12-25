using System.Net.WebSockets;

namespace QuickProtect.Core.Services;

/// <summary>
/// Listens to one console's event feed while something shows the grid, and
/// publishes the active cameras. Reconnects with backoff. A console that
/// doesn't offer the feed only costs a retry a minute: highlights are a bonus
/// and never surface an error.
/// </summary>
public sealed class ActivityFeed : IDisposable
{
    private static readonly TimeSpan RetryInitial = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryMax = TimeSpan.FromSeconds(60);
    /// <summary>A connection that lasted this long answered a ping, even if nothing happened meanwhile.</summary>
    private static readonly TimeSpan ProvenAfter = ProtectService.EventPingInterval + ProtectService.EventPingTimeout;
    /// <summary>Events are a few hundred bytes; anything this big isn't one.</summary>
    private const int MaxMessageBytes = 1 << 20;

    private readonly object _lock = new();
    private readonly ActivityTracker _tracker = new();
    private readonly Func<CancellationToken, Task<WebSocket?>> _connect;
    private readonly Timer _expiry;
    private CancellationTokenSource? _running;
    private bool _disposed;
    private IReadOnlyDictionary<string, ActivityKind> _active = new Dictionary<string, ActivityKind>();

    /// <summary>First wait after a failed connection (tests shorten it).</summary>
    internal TimeSpan InitialDelay { get; init; } = RetryInitial;

    /// <param name="connect">Opens the console's event socket; null while the site isn't configured.</param>
    public ActivityFeed(Func<CancellationToken, Task<WebSocket?>> connect)
    {
        _connect = connect;
        _expiry = new Timer(_ => OnExpiry());
    }

    /// <summary>Raised on whatever thread noticed the change.</summary>
    public event Action? Changed;

    public IReadOnlyDictionary<string, ActivityKind> Active { get { lock (_lock) return _active; } }

    public bool IsRunning { get { lock (_lock) return _running != null; } }

    public void Start()
    {
        CancellationToken token;
        lock (_lock)
        {
            if (_running != null || _disposed) return;
            _running = new CancellationTokenSource();
            token = _running.Token;
        }
        _ = Task.Run(() => RunAsync(token));
    }

    public void Stop()
    {
        CancellationTokenSource? running;
        bool changed;
        lock (_lock)
        {
            running = _running;
            _running = null;
            _tracker.Clear();
            changed = Publish(DateTime.UtcNow);
        }
        running?.Cancel();
        running?.Dispose();
        if (changed) Changed?.Invoke();
    }

    public void Dispose()
    {
        Stop();
        lock (_lock) _disposed = true;
        _expiry.Dispose();
    }

    private async Task RunAsync(CancellationToken token)
    {
        var delay = InitialDelay;
        while (!token.IsCancellationRequested)
        {
            if (await ListenAsync(token).ConfigureAwait(false)) delay = InitialDelay;
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // stopped
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RetryMax.Ticks));
        }
    }

    /// <summary>
    /// One connection, until it drops. True when it delivered anything (or
    /// lived through a ping), so the next attempt starts from the short delay.
    /// </summary>
    private async Task<bool> ListenAsync(CancellationToken token)
    {
        var delivered = false;
        var opened = DateTime.UtcNow;
        try
        {
            using var socket = await _connect(token).ConfigureAwait(false);
            if (socket == null) return false;
            opened = DateTime.UtcNow;
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + part.Count > MaxMessageBytes)
                {
                    Log.Line("[Events] message too large; reconnecting");
                    break;
                }
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                delivered = true;
                if (ProtectEvent.Parse(message.ToArray()) is { } e) Apply(e, DateTime.UtcNow, token);
                message.SetLength(0);
            }
            Log.Line("[Events] feed closed by the console");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return false; // stopped, whatever the socket made of it
        }
        catch (Exception ex)
        {
            Log.Line($"[Events] feed closed: {ex.Message}");
            return delivered || (ex is WebSocketException && DateTime.UtcNow - opened > ProvenAfter);
        }
        return delivered || DateTime.UtcNow - opened > ProvenAfter;
    }

    /// <param name="token">A feed stopped meanwhile ignores what its old socket still delivers.</param>
    internal void Apply(ProtectEvent e, DateTime now, CancellationToken token = default)
    {
        bool changed;
        lock (_lock)
        {
            if (token.IsCancellationRequested || (token.CanBeCanceled && _running == null)) return;
            _tracker.Apply(e, now);
            changed = Publish(now);
        }
        if (changed) Changed?.Invoke();
    }

    private void OnExpiry()
    {
        bool changed;
        lock (_lock) changed = Publish(DateTime.UtcNow);
        if (changed) Changed?.Invoke();
    }

    /// <summary>Refreshes <see cref="Active"/> and arms the timer for the next expiry. Under the lock.</summary>
    private bool Publish(DateTime now)
    {
        _tracker.Prune(now);
        var current = _tracker.Active(now);
        var changed = !current.SameAs(_active);
        if (changed) _active = current;
        if (_disposed) return changed;
        _expiry.Change(_tracker.NextExpiry(now) is { } next
            ? (next - now) + TimeSpan.FromMilliseconds(50) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        return changed;
    }
}
