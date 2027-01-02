using System.Net.WebSockets;
using System.Text;

namespace QuickProtect.Core.Services;

/// <summary>
/// Listens to one console's event feed while something shows the grid or a
/// camera has alerts on, publishes the active cameras and hands on every
/// detection. Reconnects with backoff. A console that doesn't offer the feed
/// only costs a retry a minute: highlights are a bonus and never surface an
/// error.
/// </summary>
public sealed class ActivityFeed : IDisposable
{
    private static readonly TimeSpan RetryInitial = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryMax = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryMaxAtFirst = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AtFirst = TimeSpan.FromMinutes(5);
    /// <summary>A connection that lasted this long answered a ping, even if nothing happened meanwhile.</summary>
    private static readonly TimeSpan ProvenAfter = ProtectService.EventPingInterval + ProtectService.EventPingTimeout;
    /// <summary>Events are a few hundred bytes; anything this big isn't one.</summary>
    private const int MaxMessageBytes = 1 << 20;

    private readonly object _lock = new();
    private readonly ActivityTracker _tracker = new();
    private readonly Func<CancellationToken, Task<WebSocket?>> _connect;
    private readonly Timer _expiry;
    private CancellationTokenSource? _running;
    /// <summary>Ends the pause before the next connection attempt.</summary>
    private TaskCompletionSource? _retryWait;
    private bool _disposed;
    /// <summary>Message shapes already in the debug log (see <see cref="Note"/>). Under the lock.</summary>
    private readonly HashSet<string> _notedSignatures = new();
    private IReadOnlyDictionary<string, ActivityKind> _active = new Dictionary<string, ActivityKind>();

    /// <summary>First wait after a failed connection (tests shorten it).</summary>
    internal TimeSpan InitialDelay { get; init; } = RetryInitial;

    /// <summary>The pause before the next attempt, from the backoff and the time since the start (tests replace it).</summary>
    internal Func<TimeSpan, TimeSpan, TimeSpan> RetryDelay { get; init; } = DefaultRetryDelay;

    /// <summary>
    /// Started on waking, a feed is usually ahead of the network; what happens
    /// until the next attempt goes unheard, so they stay close for a while.
    /// </summary>
    internal static TimeSpan DefaultRetryDelay(TimeSpan backoff, TimeSpan sinceStart)
        => sinceStart < AtFirst && backoff > RetryMaxAtFirst ? RetryMaxAtFirst : backoff;

    /// <param name="connect">Opens the console's event socket; null while the site isn't configured.</param>
    public ActivityFeed(Func<CancellationToken, Task<WebSocket?>> connect)
    {
        _connect = connect;
        _expiry = new Timer(_ => OnExpiry());
    }

    /// <summary>Raised on whatever thread noticed the change.</summary>
    public event Action? Changed;

    /// <summary>
    /// Every message about a camera event, merged with the earlier ones, in the
    /// order the console sent them. Raised on the feed's thread.
    /// </summary>
    public event Action<CameraDetection>? Detected;

    public IReadOnlyDictionary<string, ActivityKind> Active { get { lock (_lock) return _active; } }

    public bool IsRunning { get { lock (_lock) return _running != null; } }

    /// <param name="now">What began before this moment isn't news (see <see cref="CameraDetection.PredatesFeed"/>).</param>
    public void Start(DateTime? now = null)
    {
        CancellationToken token;
        var startedAt = now ?? DateTime.UtcNow;
        lock (_lock)
        {
            if (_running != null || _disposed) return;
            _tracker.FeedStart = startedAt;
            _running = new CancellationTokenSource();
            token = _running.Token;
        }
        _ = Task.Run(() => RunAsync(startedAt, token));
    }

    /// <summary>The console has just answered something else: no need to wait any longer.</summary>
    public void RetryNow()
    {
        lock (_lock) _retryWait?.TrySetResult();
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

    private async Task RunAsync(DateTime startedAt, CancellationToken token)
    {
        var backoff = InitialDelay;
        while (!token.IsCancellationRequested)
        {
            if (await ListenAsync(token).ConfigureAwait(false)) backoff = InitialDelay;
            if (!await WaitToRetryAsync(RetryDelay(backoff, DateTime.UtcNow - startedAt), token).ConfigureAwait(false)) return;
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, RetryMax.Ticks));
        }
    }

    /// <summary>False when the feed was stopped meanwhile.</summary>
    private async Task<bool> WaitToRetryAsync(TimeSpan delay, CancellationToken token)
    {
        var cutShort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _retryWait = cutShort;
        using (var timer = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            await Task.WhenAny(Task.Delay(delay, timer.Token), cutShort.Task).ConfigureAwait(false);
            timer.Cancel();
        }
        return !token.IsCancellationRequested;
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
                var raw = message.ToArray();
                if (ProtectEvent.Parse(raw) is { } e)
                {
                    Note(e, raw);
                    Apply(e, DateTime.UtcNow, token);
                }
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
        CameraDetection? detection;
        lock (_lock)
        {
            if (token.IsCancellationRequested || (token.CanBeCanceled && _running == null)) return;
            detection = _tracker.Apply(e, now);
            changed = Publish(now);
        }
        if (changed) Changed?.Invoke();
        if (detection != null) Detected?.Invoke(detection);
    }

    /// <summary>
    /// Some event types were never seen from real hardware, so the debug log
    /// keeps the first message of every shape in full.
    /// </summary>
    private void Note(ProtectEvent e, byte[] raw)
    {
        if (!Log.IsVerbose) return;
        lock (_lock)
            if (_notedSignatures.Count >= 200 || !_notedSignatures.Add(e.Signature)) return;
        var meaning = e is { Type: not null, Kind: null }
            ? "not a camera detection" : string.Join(", ", e.Kinds.Order().Select(k => k.RawValue()));
        var text = Encoding.UTF8.GetString(raw);
        Log.Line($"[Events] first {e.Signature} ({meaning}): {(text.Length > 1500 ? text[..1500] : text)}");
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
