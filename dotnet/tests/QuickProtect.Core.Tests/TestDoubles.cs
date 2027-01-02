using System.Text.Json;
using QuickProtect.Core.Services;

namespace QuickProtect.Core.Tests;

/// <summary>In-memory <see cref="IPreferences"/> so settings logic is testable without disk.</summary>
public sealed class InMemoryPreferences : IPreferences
{
    // As in the app's own store: consoles asked at the same time pin their keys from several threads.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement> _v = new();

    private JsonElement? Raw(string k) => _v.TryGetValue(k, out var e) ? e : null;

    public string? GetString(string k) => Raw(k) is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;
    public bool? GetBool(string k) => Raw(k) is { } e && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : null;
    public int? GetInt(string k) => Raw(k) is { ValueKind: JsonValueKind.Number } e && e.TryGetInt32(out var v) ? v : null;
    public double? GetDouble(string k) => Raw(k) is { ValueKind: JsonValueKind.Number } e && e.TryGetDouble(out var v) ? v : null;
    public T? GetJson<T>(string k) { if (Raw(k) is not { } e) return default; try { return e.Deserialize<T>(); } catch { return default; } }
    public bool Contains(string k) => _v.ContainsKey(k);
    public void Remove(string k) => _v.TryRemove(k, out _);
    public IReadOnlyCollection<string> Keys => _v.Keys.ToArray();

    public void SetString(string k, string? val) => Store(k, val);
    public void SetBool(string k, bool val) => Store(k, val);
    public void SetInt(string k, int val) => Store(k, val);
    public void SetDouble(string k, double val) => Store(k, val);
    public void SetJson<T>(string k, T? val) => Store(k, val);

    private void Store<T>(string k, T val)
    {
        if (val is null) { Remove(k); return; }
        _v[k] = JsonSerializer.SerializeToElement(val);
    }
}

/// <summary>In-memory <see cref="ISecretStore"/>.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _v = new();
    public string? Get(string a) => _v.TryGetValue(a, out var s) ? s : null;
    public void Set(string a, string? val) { if (string.IsNullOrEmpty(val)) _v.Remove(a); else _v[a] = val; }
    public void Remove(string a) => _v.Remove(a);
}

/// <summary>A clock that only moves when the test says so, for time limits nobody wants to sit out.</summary>
public sealed class ManualClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<ManualTimer> _timers = new();
    private TimeSpan _elapsed;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_lock) return _elapsed.Ticks; }
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(GetTimestamp());

    /// <summary>How long until each pending timer fires, soonest first.</summary>
    public TimeSpan[] Pending
    {
        get { lock (_lock) return _timers.Select(t => t.Due - _elapsed).Order().ToArray(); }
    }

    /// <summary>Moves the time forward, firing the timers that come due on the way in their order.</summary>
    public void Advance(TimeSpan by)
    {
        var target = TimeSpan.FromTicks(GetTimestamp()) + by;
        while (true)
        {
            ManualTimer? next;
            lock (_lock)
            {
                next = _timers.Where(t => t.Due <= target).MinBy(t => t.Due);
                if (next == null) { _elapsed = target; return; }
                _elapsed = next.Due;
                _timers.Remove(next);
            }
            next.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan Due { get; private set; }
        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException("one-shot timers only");
            lock (clock._lock)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._elapsed + dueTime;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose() { lock (clock._lock) clock._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
