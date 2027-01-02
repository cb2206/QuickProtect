using QuickProtect.App.Video;
using QuickProtect.Core.Services;
using QuickProtect.Core.Tests;
using Xunit;
using static QuickProtect.App.Tests.VideoStreamCoordinatorTests;

namespace QuickProtect.App.Tests;

/// <summary>
/// What the <see cref="VideoStreamCoordinator"/> asks the consoles for on its
/// own: never everything at once, never for a site that is held (the computer
/// slept), and with waits that only a stream that really works starts over.
/// The time is the test's.
/// </summary>
public class StreamHoldTests
{
    private static readonly TimeSpan Turn = VideoStreamCoordinator.Turn;
    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    private sealed class Rig : IDisposable
    {
        public FakeAllocator Service { get; } = new();
        public ManualClock Clock { get; } = new();
        public VideoStreamCoordinator Streams { get; }
        public volatile string? HeldSite;
        /// <summary>Runs each time the coordinator has asked whether a site is held, before it goes on.</summary>
        public volatile Action? AfterHeldCheck;
        private readonly ManualResetEventSlim _end = new(false);

        /// <param name="plays">Each stream shows one picture and stays connected; otherwise sessions just end.</param>
        public Rig(bool plays = false)
        {
            Streams = new VideoStreamCoordinator(Service)
            {
                Clock = Clock,
                IsHeld = camera =>
                {
                    var held = camera.SiteId == HeldSite;
                    AfterHeldCheck?.Invoke();
                    return held;
                },
                ClientFactory = () =>
                {
                    VideoStreamClient client = null!;
                    client = new VideoStreamClient
                    {
                        SwitchGrace = TimeSpan.Zero,
                        SessionOverride = _ =>
                        {
                            if (!plays) return false;
                            client.PaintForTest();
                            _end.Wait();
                            return true;
                        }
                    };
                    return client;
                }
            };
        }

        public int Count(string call) => Service.Snapshot().Count(c => c == call);

        public async Task Reaches(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + Seconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "timed out after: " + string.Join(", ", Service.Snapshot()));
                await Task.Delay(5);
            }
        }

        /// <summary>Lets whatever is under way settle, for checks that something does not happen.</summary>
        public static Task Settle() => Task.Delay(60);

        public void Dispose()
        {
            _end.Set();
            Streams.Dispose();
        }
    }

    // MARK: - Turns

    [Fact]
    public async Task Streams_that_fail_together_are_allocated_one_after_the_other()
    {
        using var rig = new Rig();
        var ids = new[] { "a", "b", "c", "d" };
        var handles = ids.Select(id => rig.Streams.Acquire(Cam(id), "medium")).ToList();
        // What the user does isn't held up.
        await rig.Reaches(() => ids.All(id => rig.Count($"create {id} medium") == 1));

        foreach (var h in handles) h.Client.RaiseAllocationLostForTest();
        for (var turn = 1; turn <= ids.Length; turn++)
        {
            await rig.Reaches(() => rig.Service.Calls.Count == ids.Length + turn);
            await Rig.Settle();
            Assert.Equal(ids.Length + turn, rig.Service.Calls.Count);
            rig.Clock.Advance(Turn);
        }
        await Rig.Settle();
        Assert.All(ids, id => Assert.Equal(2, rig.Count($"create {id} medium")));
    }

    [Fact]
    public async Task Retries_of_failed_allocations_take_turns_too()
    {
        using var rig = new Rig();
        rig.Service.Grants["medium"] = null;
        using var a = rig.Streams.Acquire(Cam("a"), "medium");
        using var b = rig.Streams.Acquire(Cam("b"), "medium");
        await rig.Reaches(() => rig.Clock.Pending.Length == 2);
        rig.Clock.Advance(Seconds(1));
        await rig.Reaches(() => rig.Service.Calls.Count == 3);
        await Rig.Settle();
        Assert.Equal(3, rig.Service.Calls.Count);
        rig.Clock.Advance(Turn);
        await rig.Reaches(() => rig.Service.Calls.Count == 4);
    }

    // MARK: - Waits between allocations

    [Fact]
    public async Task Only_a_recovered_stream_starts_the_waits_for_a_new_url_over()
    {
        using var rig = new Rig(plays: true);
        using var a = rig.Streams.Acquire(Cam("a"), "medium");
        await rig.Reaches(() => a.Client.State == VideoState.Playing);

        async Task Lost(int expected)
        {
            a.Client.RaiseAllocationLostForTest();
            await Rig.Settle();
            Assert.Equal(expected, rig.Count("create a medium"));
        }
        await Lost(2);
        await Lost(2); // within 5 s
        rig.Clock.Advance(Seconds(5));
        await Lost(3);
        rig.Clock.Advance(Seconds(5));
        await Lost(3); // now 10 s, though the stream is playing
        rig.Clock.Advance(Seconds(5));
        await Lost(4);
        a.Client.RaiseRecoveredForTest();
        rig.Clock.Advance(Turn);
        await Lost(5);
        rig.Clock.Advance(Seconds(5));
        await Lost(6); // 5 s again
    }

    // MARK: - Holds

    [Fact]
    public async Task Sleep_ends_every_stream_of_the_site_and_keeps_the_tiles_waiting()
    {
        using var rig = new Rig(plays: true);
        using var grid = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        using var pin = rig.Streams.Acquire(Cam("a", "s1"), "high", pinned: true);
        using var other = rig.Streams.Acquire(Cam("b", "s2"), "medium");
        var left = rig.Streams.Acquire(Cam("c", "s1"), "medium");
        await rig.Reaches(() => new[] { grid, pin, other, left }.All(h => h.Client.State == VideoState.Playing));
        left.Dispose();

        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();

        Assert.Equal(1, rig.Count("release a medium"));
        Assert.Equal(1, rig.Count("release-pinned a high"));
        Assert.Equal(1, rig.Count("release c medium"));
        Assert.Equal(0, rig.Count("release b medium"));
        Assert.Equal(VideoState.Connecting, grid.Client.State);
        Assert.Equal(VideoState.Connecting, pin.Client.State);
        Assert.Equal(VideoState.Playing, other.Client.State);
        Assert.Equal(VideoState.Idle, left.Client.State);
        Assert.True(grid.Client.HasFrame);
    }

    [Fact]
    public async Task A_held_site_is_asked_for_nothing_until_it_answers()
    {
        using var rig = new Rig(plays: true);
        using var a = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        await rig.Reaches(() => a.Client.State == VideoState.Playing);
        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();
        var before = rig.Service.Calls.Count;

        // Whatever happens meanwhile: a panel opened, a tile resized, a retry, a dead session's report.
        using var b = rig.Streams.Acquire(Cam("b", "s1"), "low");
        a.SetDesiredQuality("high");
        a.Client.RaiseAllocationLostForTest();
        rig.Streams.RetryFailedNow();
        rig.Clock.Advance(Seconds(120));
        await Rig.Settle();
        rig.Clock.Advance(Seconds(120));
        await Rig.Settle();
        Assert.Equal(before, rig.Service.Calls.Count);

        rig.HeldSite = null;
        rig.Streams.Resume("s2"); // another console
        await Rig.Settle();
        Assert.Equal(before, rig.Service.Calls.Count);
        rig.Streams.Resume("s1");
        await rig.Reaches(() => rig.Service.Calls.Count == before + 1);
        rig.Clock.Advance(Turn);
        await rig.Reaches(() => rig.Count("create a high") == 1 && rig.Count("create b low") == 1);
        await rig.Reaches(() => a.Client.State == VideoState.Playing && b.Client.State == VideoState.Playing);

        rig.Streams.Resume("s1"); // nothing left to start
        rig.Clock.Advance(Seconds(1));
        await Rig.Settle();
        Assert.Equal(before + 2, rig.Service.Calls.Count);
    }

    [Fact]
    public async Task An_allocation_answered_after_falling_asleep_is_given_back()
    {
        using var rig = new Rig(plays: true);
        rig.Service.Gate = new TaskCompletionSource();
        using var a = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        await rig.Reaches(() => rig.Count("create a medium") == 1);
        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();
        rig.Service.Gate.SetResult();

        await rig.Reaches(() => rig.Count("release a medium") == 1);
        await Rig.Settle();
        Assert.Equal(1, rig.Count("create a medium"));
        Assert.Equal(VideoState.Connecting, a.Client.State);

        rig.HeldSite = null;
        rig.Streams.Resume("s1");
        await rig.Reaches(() => a.Client.State == VideoState.Playing);
        Assert.Equal(2, rig.Count("create a medium"));
    }

    [Fact]
    public async Task An_allocation_that_fails_after_falling_asleep_is_not_repeated()
    {
        using var rig = new Rig();
        rig.Service.Grants["medium"] = null;
        rig.Service.Gate = new TaskCompletionSource();
        using var a = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        await rig.Reaches(() => rig.Count("create a medium") == 1);
        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();
        rig.Service.Gate.SetResult();
        await Rig.Settle();

        Assert.Empty(rig.Clock.Pending);
        Assert.Equal(VideoState.Connecting, a.Client.State);
    }

    [Fact]
    public async Task A_site_that_answers_while_a_request_from_before_is_still_under_way_gets_its_stream()
    {
        using var rig = new Rig(plays: true);
        var gate = rig.Service.Gate = new TaskCompletionSource();
        using var a = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        await rig.Reaches(() => rig.Count("create a medium") == 1);
        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();
        rig.HeldSite = null;
        rig.Streams.Resume("s1");
        rig.Service.Gate = null;
        gate.SetResult();
        await rig.Reaches(() => a.Client.State == VideoState.Playing);
    }

    [Fact]
    public async Task A_failed_request_from_before_sleep_is_repeated_once_the_site_has_answered()
    {
        using var rig = new Rig(plays: true);
        rig.Service.Grants["medium"] = null;
        var gate = rig.Service.Gate = new TaskCompletionSource();
        using var a = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        await rig.Reaches(() => rig.Count("create a medium") == 1);
        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();
        rig.HeldSite = null;
        rig.Streams.Resume("s1");
        rig.Service.Gate = null;
        gate.SetResult();
        await rig.Reaches(() => rig.Clock.Pending.Length == 1);
        rig.Service.Grants["medium"] = "medium";
        rig.Clock.Advance(Seconds(1));
        await rig.Reaches(() => a.Client.State == VideoState.Playing);
    }

    [Fact]
    public async Task A_site_that_answers_just_as_a_request_from_before_sleep_fails_gets_its_stream()
    {
        using var rig = new Rig(plays: true);
        rig.Service.Grants["medium"] = null;
        var gate = rig.Service.Gate = new TaskCompletionSource();
        using var a = rig.Streams.Acquire(Cam("a", "s1"), "medium");
        await rig.Reaches(() => rig.Count("create a medium") == 1);
        rig.HeldSite = "s1";
        rig.Streams.EndHeldStreams();

        // Found held, so not repeated; and the site answers before that is settled.
        rig.AfterHeldCheck = () =>
        {
            rig.AfterHeldCheck = null;
            rig.HeldSite = null;
            rig.Service.Grants["medium"] = "medium";
            rig.Streams.Resume("s1");
        };
        rig.Service.Gate = null;
        gate.SetResult();
        await rig.Reaches(() => a.Client.State == VideoState.Playing);
        Assert.Equal(2, rig.Count("create a medium"));
    }
}
