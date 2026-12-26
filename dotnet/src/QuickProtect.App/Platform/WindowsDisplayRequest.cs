using System.Runtime.InteropServices;

namespace QuickProtect.App.Platform;

/// <summary>
/// Asks Windows to keep the display on, until <see cref="Stop"/>. The request
/// belongs to the thread that makes it and ends with that thread, so one thread
/// makes it, waits, and takes it back. <c>powercfg /requests</c> lists it.
/// </summary>
internal sealed class WindowsDisplayRequest
{
    internal const uint EsContinuous = 0x80000000;
    internal const uint EsDisplayRequired = 0x00000002;

    private readonly Func<uint, uint> _setExecutionState;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private (Thread Thread, ManualResetEventSlim Ended)? _current;

    public WindowsDisplayRequest(Action<string> log) : this(SetThreadExecutionState, log) { }

    /// <summary>Test seam: records the calls instead of making them.</summary>
    internal WindowsDisplayRequest(Func<uint, uint> setExecutionState, Action<string> log)
    {
        _setExecutionState = setExecutionState;
        _log = log;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_current != null) return;
            var ended = new ManualResetEventSlim(false);
            var thread = new Thread(() => Hold(ended)) { IsBackground = true, Name = "QP-DisplayAwake" };
            _current = (thread, ended);
            thread.Start();
        }
    }

    /// <summary>Returns once the request is taken back.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_current is not { } current) return;
            _current = null;
            current.Ended.Set();
            current.Thread.Join();
            current.Ended.Dispose();
        }
    }

    private void Hold(ManualResetEventSlim ended)
    {
        // The state before; 0 means the call failed.
        _log(_setExecutionState(EsContinuous | EsDisplayRequired) != 0
            ? "[WallMonitor] keeping the display awake"
            : "[WallMonitor] Windows refused to keep the display awake; it may go to sleep");
        ended.Wait();
        _ = _setExecutionState(EsContinuous);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
