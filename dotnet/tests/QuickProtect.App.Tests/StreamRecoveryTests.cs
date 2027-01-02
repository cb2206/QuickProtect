using System.Collections.Concurrent;
using QuickProtect.App.Video;
using QuickProtect.Core.Tests;
using Xunit;

namespace QuickProtect.App.Tests;

/// <summary>
/// How a <see cref="VideoStreamClient"/> gets a lost stream back: when a session
/// counts as silent, as fruitless and as recovered, what the waits between two
/// attempts are, and what the tile is told meanwhile. The sessions are scripted
/// and the time is the test's.
/// </summary>
public class StreamRecoveryTests
{
    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    // MARK: - One session

    private static StreamSession NewSession(ManualClock clock, Action? onProven = null)
        => new(1, clock, onProven ?? (static () => { }));

    [Fact]
    public void A_session_without_video_ends_after_15_seconds()
    {
        var clock = new ManualClock();
        var session = NewSession(clock);
        clock.Advance(Seconds(14.9));
        Assert.False(session.CheckSilence());
        session.VideoArrived();
        clock.Advance(Seconds(14.9));
        Assert.False(session.CheckSilence(), "counted from the last packet");
        clock.Advance(Seconds(0.1));
        Assert.True(session.CheckSilence());
        session.VideoArrived();
        Assert.True(session.CheckSilence(), "it is being ended already");
    }

    [Fact]
    public void Only_a_session_that_never_had_video_speaks_against_its_url()
    {
        var clock = new ManualClock();
        var mute = NewSession(clock);
        var broken = NewSession(clock);
        broken.VideoArrived();
        clock.Advance(StreamSession.SilenceLimit);
        Assert.False(mute.WasFruitless);
        Assert.True(mute.CheckSilence() && broken.CheckSilence());
        Assert.True(mute.WasFruitless);
        Assert.False(broken.WasFruitless);
        Assert.True(new StreamSession(1, clock, static () => { }) { OpenFailed = true }.WasFruitless);
    }

    [Fact]
    public void A_stream_has_recovered_after_30_seconds_of_video()
    {
        var clock = new ManualClock();
        var proven = 0;
        var session = NewSession(clock, () => proven++);
        session.VideoArrived();
        clock.Advance(Seconds(40));
        session.VideoArrived();
        Assert.False(session.IsProven, "no picture yet");

        session.PictureShown();
        clock.Advance(Seconds(29));
        session.PictureShown(); // counted from the first one
        session.VideoArrived();
        Assert.False(session.IsProven);
        clock.Advance(Seconds(1));
        Assert.False(session.IsProven, "time alone proves nothing");
        session.VideoArrived();
        session.VideoArrived();
        Assert.True(session.IsProven);
        Assert.Equal(1, proven);
    }

    // MARK: - The reconnect loop

    /// <summary>
    /// A client whose sessions are the given steps. After the last one the
    /// session stays open until the test ends. The waits are recorded, not made.
    /// </summary>
    private sealed class Script : IDisposable
    {
        private readonly ConcurrentQueue<Action<StreamSession>> _steps;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _end = new(false);

        public ManualClock Clock { get; } = new();
        public VideoStreamClient Client { get; }
        public ConcurrentQueue<double> Waits { get; } = new();
        public ConcurrentQueue<VideoState> States { get; } = new();
        public int AllocationsLost;
        public int Recoveries;

        public Script(Func<Script, Action<StreamSession>[]> steps)
        {
            _steps = new(steps(this));
            Client = new VideoStreamClient { SessionOverride = Run, WaitOverride = w => Waits.Enqueue(w.TotalSeconds), Clock = Clock };
            Client.StateChanged += States.Enqueue;
            Client.AllocationLost += () => Interlocked.Increment(ref AllocationsLost);
            Client.Recovered += () => Interlocked.Increment(ref Recoveries);
        }

        private bool Run(string url)
        {
            if (!_steps.TryDequeue(out var step))
            {
                _done.TrySetResult();
                _end.Wait();
                return true;
            }
            try { step(VideoStreamClient.CurrentSession); }
            catch (Xunit.Sdk.XunitException ex) { _done.TrySetException(ex); }
            return true;
        }

        /// <summary>Starts the client and waits until every step has run.</summary>
        public async Task Play()
        {
            Client.Start("rtsp://camera/1");
            await _done.Task.WaitAsync(Seconds(10));
        }

        // Steps
        public void Ends(StreamSession _) { }
        public void DoesNotOpen(StreamSession s) => s.OpenFailed = true;
        public void StaysSilent(StreamSession s)
        {
            Clock.Advance(StreamSession.SilenceLimit);
            Assert.True(s.CheckSilence());
        }
        public void ShowsPicture(StreamSession s)
        {
            s.VideoArrived();
            Assert.True(Client.PaintForTest());
        }
        public void ShowsPictureThenSilent(StreamSession s) { ShowsPicture(s); StaysSilent(s); }
        public void Plays(StreamSession s, double seconds)
        {
            ShowsPicture(s);
            for (var t = 0.0; t < seconds; t++) { Clock.Advance(Seconds(1)); s.VideoArrived(); }
        }

        public void Dispose()
        {
            Client.Stop();
            _end.Set();
            Client.Dispose();
        }
    }

    private static Action<StreamSession>[] Repeat(int times, Action<StreamSession> step) => Enumerable.Repeat(step, times).ToArray();

    private static async Task<Script> Played(Func<Script, Action<StreamSession>[]> steps)
    {
        var script = new Script(steps);
        await script.Play();
        return script;
    }

    [Fact]
    public async Task The_waits_double_to_5_seconds_however_the_sessions_end()
    {
        // Cleanly, too: a camera that closes its stream each time was asked again without any wait growing.
        using var ends = await Played(s => Repeat(6, s.Ends));
        Assert.Equal(new[] { 0.5, 1, 2, 4, 5, 5 }, ends.Waits);
        // And when each shows a picture first.
        using var breaks = await Played(s => Repeat(6, s.ShowsPicture));
        Assert.Equal(new[] { 0.5, 1, 2, 4, 5, 5 }, breaks.Waits);
    }

    [Fact]
    public async Task The_waits_start_over_only_after_a_stream_that_played_for_30_seconds()
    {
        using var s = await Played(s => [s.Ends, s.Ends, x => s.Plays(x, 29), s.Ends, x => s.Plays(x, 30), s.Ends]);
        Assert.Equal(new[] { 0.5, 1, 2, 4, 0.5, 1 }, s.Waits);
        Assert.Equal(1, s.Recoveries);
    }

    [Fact]
    public async Task A_url_without_video_is_reported_after_every_third_failure()
    {
        using var two = await Played(s => [s.DoesNotOpen, s.StaysSilent]);
        Assert.Equal(0, two.AllocationsLost);
        using var three = await Played(s => [s.DoesNotOpen, s.StaysSilent, s.DoesNotOpen]);
        Assert.Equal(1, three.AllocationsLost);
        using var six = await Played(s => Repeat(6, s.StaysSilent));
        Assert.Equal(2, six.AllocationsLost);
    }

    [Fact]
    public async Task A_url_that_opens_and_breaks_is_kept()
    {
        using var s = await Played(s => [.. Repeat(4, s.Ends), .. Repeat(4, s.ShowsPictureThenSilent), .. Repeat(4, s.ShowsPicture)]);
        Assert.Equal(0, s.AllocationsLost);
        using var mixed = await Played(s => [s.DoesNotOpen, s.DoesNotOpen, s.ShowsPicture, s.DoesNotOpen, s.DoesNotOpen]);
        Assert.Equal(0, mixed.AllocationsLost); // in a row, that is
    }

    [Fact]
    public async Task The_reason_stays_on_screen_until_there_is_a_picture()
    {
        string? before = null, after = "";
        using var s = await Played(s =>
        [
            s.ShowsPictureThenSilent, s.Ends, s.DoesNotOpen,
            x => { before = s.Client.LastError; s.ShowsPicture(x); after = s.Client.LastError; }
        ]);
        Assert.Equal(VideoStreamClient.SilentMessage, before);
        Assert.Null(after);
        // No Connecting between the failure and the next picture: the message would blink.
        Assert.Equal(new[] { VideoState.Connecting, VideoState.Playing, VideoState.Failed, VideoState.Playing, VideoState.Connecting }, s.States);
    }

    [Fact]
    public async Task A_lost_picture_is_announced_at_once()
    {
        using var s = await Played(s => [s.ShowsPicture]);
        Assert.Equal(new[] { VideoState.Connecting, VideoState.Playing, VideoState.Connecting }, s.States);
        Assert.Null(s.Client.LastError);
    }

    // MARK: - Switching quality

    /// <summary>A client with a playing stream ("old") whose successor ("new") does what the test wants.</summary>
    private sealed class Switch : IDisposable
    {
        private readonly ManualResetEventSlim _endOld = new(false);
        private readonly CancellationTokenSource _end = new();
        public ManualClock Clock { get; } = new();
        public VideoStreamClient Client { get; }
        public int AllocationsLost;
        public int Attempts;

        public Switch(TimeSpan grace, Func<StreamSession, ManualClock, bool> next)
        {
            Client = new VideoStreamClient
            {
                Clock = Clock,
                SwitchGrace = grace,
                WaitOverride = _ => Thread.Sleep(1),
                SessionOverride = url =>
                {
                    if (url == "old")
                    {
                        Assert.True(Client!.PaintForTest());
                        _endOld.Wait();
                        return true;
                    }
                    if (_end.IsCancellationRequested) return true;
                    var ended = next(VideoStreamClient.CurrentSession, Clock);
                    Interlocked.Increment(ref Attempts);
                    return ended;
                }
            };
            Client.AllocationLost += () => Interlocked.Increment(ref AllocationsLost);
        }

        public async Task Play()
        {
            Client.Start("old");
            await Until(() => Client.State == VideoState.Playing);
            Client.Start("new");
        }

        public void EndOld() => _endOld.Set();

        public void Dispose()
        {
            _end.Cancel();
            _endOld.Set();
            Client.Dispose();
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Seconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_silent_switch_target_asks_for_a_new_url_and_leaves_the_picture_alone()
    {
        var sessions = 0;
        using var oldIsGone = new ManualResetEventSlim(false);
        using var s = new Switch(Seconds(600), (session, clock) =>
        {
            if (++sessions > VideoStreamClient.FailuresBeforeAllocationLost) oldIsGone.Wait();
            clock.Advance(StreamSession.SilenceLimit);
            return session.CheckSilence();
        });
        var states = new ConcurrentQueue<VideoState>();
        await s.Play();
        s.Client.StateChanged += states.Enqueue;
        await Until(() => s.AllocationsLost > 0);
        // The old stream still shows a live picture.
        Assert.Empty(states);
        Assert.Null(s.Client.LastError);
        // Once the old stream is gone, its picture stands still, and the tile says so.
        s.Clock.Advance(Seconds(600));
        s.EndOld();
        await Until(() => s.Client.State == VideoState.Connecting);
        oldIsGone.Set();
        await Until(() => s.Client.State == VideoState.Failed);
        Assert.Equal(VideoStreamClient.SilentMessage, s.Client.LastError);
    }

    [Fact]
    public async Task When_the_old_stream_leaves_before_the_new_one_shows_anything_the_tile_connects()
    {
        using var hold = new ManualResetEventSlim(false);
        using var s = new Switch(TimeSpan.Zero, (_, _) => { hold.Wait(); return true; });
        await s.Play();
        Assert.Equal(VideoState.Playing, s.Client.State);
        s.EndOld();
        await Until(() => s.Client.State == VideoState.Connecting);
        hold.Set();
    }

    [Fact]
    public async Task A_connection_from_before_a_stop_does_not_go_on_beside_the_new_ones()
    {
        // Stopped in the middle of a quality switch, where the old one would still be allowed to play.
        using var end = new ManualResetEventSlim(false);
        using var endFirst = new ManualResetEventSlim(false);
        var urls = new ConcurrentQueue<string>();
        VideoStreamClient client = null!;
        client = new VideoStreamClient
        {
            WaitOverride = _ => Thread.Sleep(1),
            SessionOverride = url =>
            {
                urls.Enqueue(url);
                if (url == "first") client.PaintForTest();
                (url == "first" ? endFirst : end).Wait();
                return true;
            }
        };
        client.Start("first");
        await Until(() => client.State == VideoState.Playing);
        client.Start("second");
        await Until(() => urls.Contains("second"));
        client.Stop();
        client.Start("third");
        await Until(() => urls.Contains("third"));
        endFirst.Set();
        await Task.Delay(200);
        Assert.Equal(new[] { "first", "second", "third" }, urls);
        Assert.False(client.IsRetrying);
        end.Set();
        client.Dispose();
    }

    [Fact]
    public void An_old_stream_that_leaves_as_the_new_one_shows_its_picture_does_not_hide_it()
    {
        // The two meet within microseconds, so many times over, each a little apart.
        for (var i = 0; i < 2000; i++)
        {
            using var together = new Barrier(2);
            using var painted = new ManualResetEventSlim(false);
            using var oldIsGone = new ManualResetEventSlim(false);
            using var end = new ManualResetEventSlim(false);
            var apart = i % 400;
            VideoStreamClient client = null!;
            client = new VideoStreamClient
            {
                SwitchGrace = TimeSpan.Zero,
                SessionOverride = url =>
                {
                    if (url == "old")
                    {
                        client.PaintForTest();
                        painted.Set();
                        together.SignalAndWait();
                        return true;
                    }
                    together.SignalAndWait();
                    Thread.SpinWait(apart);
                    client.PaintForTest();
                    end.Wait();
                    return true;
                }
            };
            client.Start("old");
            painted.Wait();
            client.Start("new", oldIsGone.Set);
            Assert.True(oldIsGone.Wait(Seconds(10)));
            Assert.True(SpinWait.SpinUntil(() => client.State == VideoState.Playing, Seconds(1)),
                $"{client.State} after handover {i}, though the new stream shows a picture");
            end.Set();
            client.Dispose();
        }
    }

    // MARK: - Stopping

    [Fact]
    public async Task A_held_stream_counts_as_connecting_and_a_stopped_one_as_idle()
    {
        using var s = await Played(s => [s.ShowsPictureThenSilent]);
        Assert.Equal(VideoState.Failed, s.Client.State);
        s.Client.Hold();
        Assert.Equal(VideoState.Connecting, s.Client.State);
        s.Client.Stop();
        Assert.Equal(VideoState.Idle, s.Client.State);
    }

    [Fact]
    public async Task A_new_start_forgets_the_old_reason()
    {
        using var s = await Played(s => [s.StaysSilent]);
        Assert.Equal(VideoStreamClient.SilentMessage, s.Client.LastError);
        s.Client.Stop();
        s.Client.Start("rtsp://camera/2");
        Assert.Null(s.Client.LastError);
    }
}
