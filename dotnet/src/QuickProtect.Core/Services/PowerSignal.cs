namespace QuickProtect.Core.Services;

/// <summary>
/// Tells when the computer goes to sleep and when it is awake again. Where the
/// system doesn't say (no logind, for example) the events just never come, so
/// nothing may depend on them for more than being prompt.
/// </summary>
public interface IPowerSignal : IDisposable
{
    /// <summary>From <see cref="Suspending"/> until <see cref="Resumed"/>.</summary>
    bool IsSuspended { get; }

    /// <summary>
    /// The computer is about to sleep and waits for the handlers, but only about
    /// two seconds in all: enough to say goodbye to a console, not to wait for
    /// one that doesn't answer. Raised on the UI thread.
    /// </summary>
    event Action? Suspending;

    /// <summary>
    /// The computer is awake. The network usually isn't yet, and every
    /// connection from before is dead even if it doesn't look it. Always follows
    /// a <see cref="Suspending"/>, also when the system announced only the
    /// waking. Raised on the UI thread.
    /// </summary>
    event Action? Resumed;
}

/// <summary>
/// The rules every platform's <see cref="IPowerSignal"/> shares: the two events
/// come in pairs, whatever the system reports, and one failing handler doesn't
/// keep the others from running. The platform side reports to it; tests use it
/// as it is.
/// </summary>
public sealed class PowerSignal : IPowerSignal
{
    private readonly Action<Action, bool> _run;
    private readonly object _gate = new();
    private volatile bool _isSuspended;
    private IDisposable? _source;
    private bool _disposed;

    /// <param name="run">
    /// Runs handlers on the thread they belong on, in the order given. True: the
    /// computer waits for them, so return only once they are done, or after a
    /// time limit. Null runs them directly.
    /// </param>
    public PowerSignal(Action<Action, bool>? run = null) => _run = run ?? (static (handlers, _) => handlers());

    public bool IsSuspended => _isSuspended;
    public event Action? Suspending;
    public event Action? Resumed;

    /// <summary>What listens to the system on this signal's behalf, and ends with it.</summary>
    public void Attach(IDisposable source)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _source = source;
                return;
            }
        }
        source.Dispose();
    }

    /// <summary>The system is about to sleep. Returns when it may.</summary>
    public void ReportSuspending()
    {
        lock (_gate)
        {
            if (_disposed || _isSuspended) return;
            _isSuspended = true;
        }
        _run(() => Raise(Suspending), true);
    }

    /// <summary>The system is awake.</summary>
    public void ReportResumed()
    {
        bool announced;
        lock (_gate)
        {
            if (_disposed) return;
            announced = _isSuspended;
            _isSuspended = false;
        }
        _run(() =>
        {
            if (!announced) Raise(Suspending);
            Raise(Resumed);
        }, false);
    }

    private static void Raise(Action? handlers)
    {
        foreach (var handler in handlers?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                Log.Line($"[Power] a handler failed: {ex}");
            }
        }
    }

    public void Dispose()
    {
        IDisposable? source;
        lock (_gate)
        {
            _disposed = true;
            source = _source;
            _source = null;
        }
        source?.Dispose();
    }
}
