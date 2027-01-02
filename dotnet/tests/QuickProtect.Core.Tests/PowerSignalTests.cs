using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.Core.Tests;

/// <summary>What everything that pauses for sleep relies on: the events come in pairs, each once.</summary>
public class PowerSignalTests
{
    private readonly List<string> _events = new();

    private PowerSignal Signal()
    {
        var signal = new PowerSignal();
        signal.Suspending += () => _events.Add($"suspending {signal.IsSuspended}");
        signal.Resumed += () => _events.Add($"resumed {signal.IsSuspended}");
        return signal;
    }

    [Fact]
    public void Sleeping_and_waking_are_told_once_each()
    {
        using var signal = Signal();
        signal.ReportSuspending();
        signal.ReportSuspending();
        signal.ReportResumed();
        Assert.Equal(new[] { "suspending True", "resumed False" }, _events);
    }

    /// <summary>The connections are just as dead, so whoever ends them before sleep has to do it now.</summary>
    [Fact]
    public void A_waking_without_notice_of_sleep_still_makes_a_pair()
    {
        using var signal = Signal();
        signal.ReportResumed();
        Assert.Equal(new[] { "suspending False", "resumed False" }, _events);
    }

    [Fact]
    public void A_failing_handler_does_not_keep_the_others_from_running()
    {
        using var signal = new PowerSignal();
        signal.Suspending += () => throw new InvalidOperationException("first");
        signal.Suspending += () => _events.Add("second");
        signal.ReportSuspending();
        Assert.Equal(new[] { "second" }, _events);
    }

    [Fact]
    public void Only_sleep_waits_for_its_handlers()
    {
        var waits = new List<bool>();
        using var signal = new PowerSignal((handlers, wait) =>
        {
            waits.Add(wait);
            handlers();
        });
        signal.ReportSuspending();
        signal.ReportResumed();
        Assert.Equal(new[] { true, false }, waits);
    }

    [Fact]
    public void Nothing_comes_after_dispose_and_the_source_ends_with_it()
    {
        var source = new Source();
        var signal = Signal();
        signal.Attach(source);
        signal.Dispose();
        Assert.True(source.Disposed);

        signal.ReportSuspending();
        signal.ReportResumed();
        Assert.Empty(_events);

        var late = new Source();
        signal.Attach(late);
        Assert.True(late.Disposed);
    }

    private sealed class Source : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
