using System.Collections.Concurrent;
using QuickProtect.App.Video;
using QuickProtect.Core.Models;
using QuickProtect.Core.Services;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>
/// Drives <see cref="VideoStreamCoordinator"/> against a scripted
/// <see cref="IStreamAllocator"/>: which allocations it asks the controller
/// for, in what order, and when it releases them. The real
/// <see cref="VideoStreamClient"/> is used, but its session is replaced by one
/// that ends at once, so the client backs off and reconnects the way it does
/// against an unreachable camera. The session must not reach FFmpeg: once
/// another test class has initialised the process-wide engine, FFmpeg would
/// try to resolve the fake host, and on Windows that lookup blocks for seconds
/// (it can't be interrupted), outlasting every wait below.
/// </summary>
public class VideoStreamCoordinatorTests
{
    internal static Camera Cam(string id, string site = "") => new() { Id = id, Name = id, SiteId = site };

    /// <summary>A coordinator whose clients never open FFmpeg (a broken stream: ended, not refused).</summary>
    private static VideoStreamCoordinator Coord(IStreamAllocator svc, int switchGraceMs = 300) => new(svc)
    {
        ClientFactory = () => new VideoStreamClient
        {
            SessionOverride = static _ => false,
            // No session ever paints here, so a handover would otherwise wait out
            // the full switch grace before the old allocation is released.
            SwitchGrace = TimeSpan.FromMilliseconds(switchGraceMs)
        }
    };

    /// <summary>Scripted allocator: records calls, answers per quality, can hold a request.</summary>
    internal sealed class FakeAllocator : IStreamAllocator
    {
        public readonly ConcurrentQueue<string> Calls = new();
        /// <summary>Quality requested → quality granted (null entry = allocation fails).</summary>
        public readonly ConcurrentDictionary<string, string?> Grants = new();
        /// <summary>When set, every Create call waits on it before answering.</summary>
        public TaskCompletionSource? Gate;

        public async Task<(string url, string quality)?> CreateRtspStreamUrlAsync(Camera camera, string quality)
            => await Create("create", camera, quality);

        public async Task<(string url, string quality)?> CreatePinnedStreamUrlAsync(Camera camera, string quality)
            => await Create("create-pinned", camera, quality);

        public void ReleaseStream(string cameraId, string quality) => Calls.Enqueue($"release {cameraId} {quality}");
        public void ReleasePinnedStream(string cameraId, string quality) => Calls.Enqueue($"release-pinned {cameraId} {quality}");

        private async Task<(string url, string quality)?> Create(string kind, Camera camera, string quality)
        {
            Calls.Enqueue($"{kind} {camera.Id} {quality}");
            var gate = Gate;
            if (gate != null) await gate.Task;
            var granted = Grants.TryGetValue(quality, out var g) ? g : quality;
            if (granted == null) return null;
            return ($"rtsps://controller:7441/{camera.Id}-{granted}", granted);
        }

        public string[] Snapshot() => Calls.ToArray();

        public async Task<bool> WaitFor(Func<string[], bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition(Snapshot())) return true;
                await Task.Delay(20);
            }
            return condition(Snapshot());
        }
    }

    [Fact]
    public async Task First_consumer_allocates_at_its_desired_quality()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);

        using var handle = coord.Acquire(Cam("a"), "medium");

        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        Assert.Equal(new[] { "create a medium" }, svc.Snapshot());
    }

    [Fact]
    public async Task Second_consumer_at_higher_quality_upgrades_immediately_and_releases_old_after_handover()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);

        using var grid = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        using var focus = coord.Acquire(Cam("a"), "high");

        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        // The new allocation exists before the old one goes away, and the old one
        // is only released once the previous session has ended (here: after the
        // switch grace, since the new session never paints).
        await Task.Delay(100);
        Assert.DoesNotContain("release a medium", svc.Snapshot());
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));
        var calls = svc.Snapshot();
        Assert.True(Array.IndexOf(calls, "create a high") < Array.IndexOf(calls, "release a medium"));
        Assert.Same(grid.Client, focus.Client);
    }

    [Fact]
    public async Task Downgrade_waits_for_the_settle_window()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);

        using var grid = coord.Acquire(Cam("a"), "medium");
        var focus = coord.Acquire(Cam("a"), "high");
        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));

        focus.Dispose();
        await Task.Delay(200);
        Assert.DoesNotContain("create a medium", svc.Snapshot().Skip(1)); // nothing yet: still settling
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2, 3000));
        Assert.True(await svc.WaitFor(c => c.Contains("release a high")));
    }

    [Fact]
    public async Task Last_consumer_release_frees_the_allocation_and_stops_the_client_but_keeps_the_entry()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);

        var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        var client = handle.Client;

        handle.Dispose();
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));
        Assert.Equal(VideoState.Idle, client.State);

        using var again = coord.Acquire(Cam("a"), "medium");
        Assert.Same(client, again.Client);
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2));
    }

    [Fact]
    public async Task Failed_allocation_marks_the_client_failed_and_retries_with_backoff()
    {
        var svc = new FakeAllocator();
        svc.Grants["medium"] = null;
        using var coord = Coord(svc);

        using var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        Assert.Equal(VideoState.Failed, handle.Client.State);

        // First retry after ~1 s.
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2, 3000));
        svc.Grants["medium"] = "medium";
        // Second retry after ~2 s more, and this one succeeds — no further creates.
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 3, 5000));
        await Task.Delay(300);
        Assert.Equal(3, svc.Snapshot().Count(x => x == "create a medium"));
        Assert.DoesNotContain(svc.Snapshot(), x => x.StartsWith("release"));
    }

    [Fact]
    public async Task RetryFailedNow_retries_a_failed_allocation_at_once_and_drops_the_pending_backoff()
    {
        var svc = new FakeAllocator();
        svc.Grants["medium"] = null;
        using var coord = Coord(svc);

        using var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        Assert.Equal(VideoState.Failed, handle.Client.State);

        svc.Grants["medium"] = "medium";
        coord.RetryFailedNow();
        // Well inside the 1 s backoff the failure scheduled.
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2, 500));
        // The superseded backoff retry never fires.
        await Task.Delay(1500);
        Assert.Equal(2, svc.Snapshot().Count(x => x == "create a medium"));
    }

    [Fact]
    public async Task Allocation_that_completes_after_the_panel_closed_is_released_not_adopted()
    {
        var svc = new FakeAllocator { Gate = new TaskCompletionSource() };
        using var coord = Coord(svc);

        var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        handle.Dispose();               // panel closed while the POST is in flight
        svc.Gate.SetResult();

        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));
        svc.Gate = null;
        using var again = coord.Acquire(Cam("a"), "medium");
        // Nothing was adopted, so reopening allocates afresh.
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2));
    }

    [Fact]
    public async Task Desire_that_changes_mid_switch_is_applied_afterwards()
    {
        var svc = new FakeAllocator { Gate = new TaskCompletionSource() };
        using var coord = Coord(svc);

        using var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        handle.SetDesiredQuality("high"); // dropped by the in-flight switch, picked up after it
        var gate = svc.Gate;
        svc.Gate = null;
        gate.SetResult();

        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));
    }

    [Fact]
    public async Task Granted_fallback_quality_is_kept_and_released_by_its_own_name()
    {
        var svc = new FakeAllocator();
        svc.Grants["high"] = "low"; // camera has no high substream
        using var coord = Coord(svc);

        var handle = coord.Acquire(Cam("a"), "high");
        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        // The granted tier differs from the wanted one; that must not be read
        // as "still not at the wanted quality" and re-allocated in a loop.
        await Task.Delay(300);
        Assert.Equal(1, svc.Snapshot().Count(x => x == "create a high"));
        handle.Dispose();

        Assert.True(await svc.WaitFor(c => c.Contains("release a low")));
        Assert.DoesNotContain("release a high", svc.Snapshot());
    }

    [Fact]
    public async Task Pinned_streams_use_the_pinned_allocation_and_survive_panel_close()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);

        using var grid = coord.Acquire(Cam("a"), "medium");
        using var pinned = coord.Acquire(Cam("a"), "high", pinned: true);
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium") && c.Contains("create-pinned a high")));
        Assert.NotSame(grid.Client, pinned.Client);

        coord.ReleaseAllExceptPinned();
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));
        await Task.Delay(200);
        Assert.DoesNotContain(svc.Snapshot(), x => x.StartsWith("release-pinned"));

        pinned.Dispose();
        Assert.True(await svc.WaitFor(c => c.Contains("release-pinned a high")));
    }

    /// <summary>
    /// All of a camera's floating windows share one claim on the console, so the
    /// answer to a closed window's request can't end its successor's stream.
    /// </summary>
    [Theory]
    [InlineData("medium")]
    [InlineData("high")]
    public async Task A_late_answer_for_a_closed_floating_window_serves_its_successor(string next)
    {
        var svc = new FakeAllocator { Gate = new() };
        using var coord = Coord(svc);

        var closed = coord.Acquire(Cam("a"), "medium", pinned: true);
        Assert.True(await svc.WaitFor(c => c.Contains("create-pinned a medium")));
        closed.Dispose();
        using var successor = coord.Acquire(Cam("a"), next, pinned: true);
        svc.Gate.SetResult();
        svc.Gate = null;

        Assert.True(await svc.WaitFor(c => c.Contains($"create-pinned a {next}") && successor.Client.State != VideoState.Idle));
        await Task.Delay(500);
        Assert.DoesNotContain($"release-pinned a {next}", svc.Snapshot());
        successor.Dispose();
        Assert.True(await svc.WaitFor(c => c.Contains($"release-pinned a {next}")));
        // Every allocation was given back once, no matter who asked for it.
        Assert.Equal(svc.Snapshot().Count(c => c.StartsWith("create-pinned")), svc.Snapshot().Count(c => c.StartsWith("release-pinned")));
    }

    [Fact]
    public async Task A_floating_window_closed_before_the_console_answers_gives_the_stream_back()
    {
        var svc = new FakeAllocator { Gate = new() };
        using var coord = Coord(svc);
        var closed = coord.Acquire(Cam("a"), "medium", pinned: true);
        Assert.True(await svc.WaitFor(c => c.Contains("create-pinned a medium")));
        closed.Dispose();
        Assert.DoesNotContain("release-pinned a medium", svc.Snapshot());
        svc.Gate.SetResult();
        Assert.True(await svc.WaitFor(c => c.Contains("release-pinned a medium")));
    }

    [Fact]
    public async Task Lenses_are_independent_streams()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);

        using var main = coord.Acquire(Cam("door"), "medium");
        using var package = coord.Acquire(Cam("door"), "package", lens: "package");
        Assert.True(await svc.WaitFor(c => c.Contains("create door medium") && c.Contains("create door package")));
        Assert.NotSame(main.Client, package.Client);

        package.Dispose();
        Assert.True(await svc.WaitFor(c => c.Contains("release door package")));
        Assert.DoesNotContain("release door medium", svc.Snapshot());
    }

    [Fact]
    public async Task Dispose_releases_every_allocation()
    {
        var svc = new FakeAllocator();
        var coord = Coord(svc);
        var a = coord.Acquire(Cam("a"), "medium");
        var b = coord.Acquire(Cam("b"), "high", pinned: true);
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium") && c.Contains("create-pinned b high")));

        coord.Dispose();
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium") && c.Contains("release-pinned b high")));
        Assert.Equal(VideoState.Idle, a.Client.State);
        Assert.Equal(VideoState.Idle, b.Client.State);
    }

    [Fact]
    public async Task Lost_allocation_is_allocated_again_without_a_release()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        using var pin = coord.Acquire(Cam("a"), "high", pinned: true);
        Assert.True(await svc.WaitFor(c => c.Contains("create-pinned a high")));

        pin.Client.RaiseAllocationLostForTest();

        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create-pinned a high") == 2));
        // Releasing would delete the URL for every other consumer of it.
        Assert.DoesNotContain("release-pinned a high", svc.Snapshot());
    }

    [Fact]
    public async Task Repeated_allocation_loss_is_rate_limited()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        using var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));

        handle.Client.RaiseAllocationLostForTest();
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2));
        handle.Client.RaiseAllocationLostForTest();
        handle.Client.RaiseAllocationLostForTest();

        await Task.Delay(300);
        Assert.Equal(2, svc.Snapshot().Count(x => x == "create a medium"));
    }

    [Fact]
    public async Task Allocation_loss_after_the_last_consumer_left_allocates_nothing()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        var handle = coord.Acquire(Cam("a"), "medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        var client = handle.Client;
        handle.Dispose();
        Assert.True(await svc.WaitFor(c => c.Contains("release a medium")));

        client.RaiseAllocationLostForTest();

        await Task.Delay(300);
        Assert.Single(svc.Snapshot(), x => x == "create a medium");
    }

    // MARK: - Switches that overlap (the macOS StreamTiersTests cases)

    /// <summary>Clicked, then Esc before the controller answered: nothing to switch, one allocation to give back.</summary>
    [Fact]
    public async Task A_quick_look_gives_its_allocation_back_and_leaves_the_tile_alone()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        using var grid = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));

        var gate = svc.Gate = new TaskCompletionSource();
        var focus = coord.Acquire(Cam("a"), "high");
        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        focus.Dispose();
        svc.Gate = null;
        gate.SetResult();

        Assert.True(await svc.WaitFor(c => c.Contains("release a high")));
        await Task.Delay(1000); // past the downgrade settle and the switch grace
        Assert.Equal(new[] { "create a low", "create a high", "release a high" }, svc.Snapshot());
    }

    /// <summary>The same look, a moment longer: the tile must come back down to its own quality.</summary>
    [Fact]
    public async Task A_look_that_reached_high_settles_back_without_losing_the_low_stream()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        using var grid = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));
        var focus = coord.Acquire(Cam("a"), "high");
        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        focus.Dispose();

        Assert.True(await svc.WaitFor(c => c.Contains("release a high")));
        await Task.Delay(800);
        var calls = svc.Snapshot();
        Assert.Equal(1, calls.Count(c => c == "create a high"));
        Assert.Equal(2, calls.Count(c => c == "create a low"));
        // Low is what plays now: nothing may have released it after it was allocated again.
        Assert.True(Array.LastIndexOf(calls, "release a low") < Array.LastIndexOf(calls, "create a low"));
    }

    /// <summary>
    /// Low is allocated again while the first low session is still on its way
    /// out. Its late release must not delete the allocation playing now.
    /// </summary>
    [Fact]
    public async Task A_late_release_spares_a_quality_that_plays_again()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc, switchGraceMs: 1500); // longer than the downgrade settle
        using var grid = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));
        var focus = coord.Acquire(Cam("a"), "high");
        Assert.True(await svc.WaitFor(c => c.Contains("create a high")));
        focus.Dispose();
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a low") == 2));
        Assert.True(await svc.WaitFor(c => c.Contains("release a high")));
        await Task.Delay(300);
        Assert.DoesNotContain("release a low", svc.Snapshot());
    }

    [Fact]
    public async Task A_missing_quality_is_asked_for_once_even_across_reconnects()
    {
        var svc = new FakeAllocator();
        svc.Grants["medium"] = "low"; // camera has no medium substream
        using var coord = Coord(svc);
        using var grid = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));

        grid.SetDesiredQuality("medium"); // the panel grew
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        await Task.Delay(100);
        grid.SetDesiredQuality("low");
        grid.SetDesiredQuality("medium"); // …and again
        await Task.Delay(800);
        Assert.Equal(new[] { "create a low", "create a medium" }, svc.Snapshot());

        grid.Client.RaiseAllocationLostForTest(); // reconnect: straight to what the camera has
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a low") == 2));
        await Task.Delay(200);
        Assert.Equal(1, svc.Snapshot().Count(x => x == "create a medium"));
        Assert.DoesNotContain(svc.Snapshot(), x => x.StartsWith("release"));
    }

    [Fact]
    public async Task A_failed_switch_keeps_the_picture_and_is_retried()
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        using var grid = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));

        svc.Grants["medium"] = null; // 429
        grid.SetDesiredQuality("medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        await Task.Delay(100);
        Assert.NotEqual(VideoState.Failed, grid.Client.State);
        Assert.DoesNotContain("release a low", svc.Snapshot());

        svc.Grants["medium"] = "medium";
        Assert.True(await svc.WaitFor(c => c.Count(x => x == "create a medium") == 2, 3000));
        Assert.True(await svc.WaitFor(c => c.Contains("release a low")));
    }

    /// <summary>The very first request fails, and the tile was clicked before the answer came.</summary>
    [Fact]
    public async Task A_failed_first_request_is_retried_for_what_is_wanted_by_then()
    {
        var svc = new FakeAllocator { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        svc.Grants["low"] = null; // 429
        using var coord = Coord(svc);
        using var grid = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));
        using var focus = coord.Acquire(Cam("a"), "high");
        svc.Gate.SetResult();

        Assert.True(await svc.WaitFor(c => c.Contains("create a high"), 3000));
        await Task.Delay(1500);
        Assert.Equal(new[] { "create a low", "create a high" }, svc.Snapshot());
    }

    [Theory]
    [InlineData("high", true)]
    [InlineData("low", false)] // back to what is playing: nothing to ask for
    public async Task A_failed_switch_follows_a_wish_that_changed_meanwhile(string wish, bool asks)
    {
        var svc = new FakeAllocator();
        using var coord = Coord(svc);
        using var tile = coord.Acquire(Cam("a"), "low");
        Assert.True(await svc.WaitFor(c => c.Contains("create a low")));
        await Task.Delay(50);

        svc.Grants["medium"] = null;
        svc.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tile.SetDesiredQuality("medium");
        Assert.True(await svc.WaitFor(c => c.Contains("create a medium")));
        tile.SetDesiredQuality(wish);
        svc.Gate.SetResult();

        await Task.Delay(1700);
        Assert.Equal(asks ? 1 : 0, svc.Snapshot().Count(c => c == "create a high"));
        Assert.Single(svc.Snapshot(), c => c == "create a medium");
        Assert.Single(svc.Snapshot(), c => c == "create a low");
    }
}
