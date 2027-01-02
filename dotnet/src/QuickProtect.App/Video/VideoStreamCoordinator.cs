using QuickProtect.Core.Models;
using QuickProtect.Core.Services;

namespace QuickProtect.App.Video;

/// <summary>
/// Owns one <see cref="VideoStreamClient"/> per camera lens and coordinates the
/// server-side stream allocations — the port of the macOS RTSPClientManager
/// behaviors that make the app feel fast:
///
///  • Clients are keyed by camera+lens and survive view transitions, so the
///    focus view adopts the already-running grid stream instantly and the grid
///    reappears with live frames when focus exits.
///  • Consumers declare a desired quality; the effective quality is the highest
///    across consumers. Upgrades switch immediately (keeping the last frame on
///    screen), downgrades wait 0.6s to avoid churn.
///  • Quality switches allocate the new stream before releasing the old one,
///    so an async release can never kill the fresh allocation.
///  • When the last consumer releases, the client stops and the allocation is
///    freed, but the entry (with its last frame) is kept — reopening the panel
///    shows the previous frame immediately while the stream reconnects.
///  • A desire that changes while a switch is in flight is re-resolved once the
///    switch completes; a failed allocation (rate limit, unreachable controller)
///    is retried with backoff and the tile is told so it can drop its spinner.
///  • A client whose URL stops opening (the allocation was deleted on the
///    controller — by another QuickProtect, say) or never sends video gets a
///    freshly allocated URL, with backoff until the stream has played for a while.
///  • Streams usually fail together, so whatever the coordinator asks for on its
///    own takes turns: the controller allows about 10 requests a second.
///  • While a site is held (the computer slept, and its console hasn't answered
///    since) nothing is asked of it. Desires stand, and <see cref="Resume"/>
///    starts their streams.
///  • A quality the camera doesn't offer is asked for once; its substitute is
///    remembered while anyone watches, so reconnects and grid resizes don't
///    keep asking.
///  • A quality that is no longer wanted when the controller answers (a quick
///    look at a camera) is given back instead of being switched to and from.
///
/// So playing (<c>ActiveQuality</c>), pending (<c>Switching</c>) and newest
/// (<c>Desires</c>, <c>Generation</c>) are tracked separately — the job
/// <c>StreamTiers</c> has on macOS. Entry state is
/// only touched under <c>_lock</c>.
/// </summary>
public sealed class VideoStreamCoordinator : IDisposable
{
    private readonly IStreamAllocator _service;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new();

    private static readonly TimeSpan DowngradeSettle = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan RetryInitial = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryMax = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReallocateInitial = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReallocateMax = TimeSpan.FromSeconds(60);
    /// <summary>Between two requests nobody is waiting for with a finger on the mouse. Same as macOS.</summary>
    internal static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(150);

    public VideoStreamCoordinator(IStreamAllocator service) => _service = service;

    /// <summary>Whether a camera's streams must wait (see <see cref="ProtectHub.IsHeld(Camera)"/>). Any thread.</summary>
    public Func<Camera, bool> IsHeld { get; init; } = static _ => false;

    /// <summary>What delays and backoffs are measured with.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>When the next turn is free (see <see cref="TakeTurn"/>).</summary>
    private DateTimeOffset _nextTurn = DateTimeOffset.MinValue;

    /// <summary>Creates each camera's client (tests substitute one that never opens FFmpeg).</summary>
    internal Func<VideoStreamClient> ClientFactory { get; init; } = static () => new VideoStreamClient();

    private sealed class Entry
    {
        public required Camera Camera;
        public required string Key;
        public string? Lens;               // e.g. "package"; null = primary lens
        public bool Pinned;
        public required VideoStreamClient Client { get; init; }
        public Dictionary<object, string> Desires { get; } = new();
        public string? RequestedQuality;   // tier the coordinator asked for (desires compare to this)
        public string? ActiveQuality;      // tier the controller granted (may be a fallback; released by this name)
        /// <summary>What the controller served for a quality this camera doesn't have.</summary>
        public Dictionary<string, string> Fallbacks { get; } = new();
        public int Generation;             // invalidates stale delayed switches and retries
        public bool Switching;
        public TimeSpan RetryDelay = RetryInitial;
        public TimeSpan ReallocateDelay = ReallocateInitial;
        public DateTimeOffset NextReallocate = DateTimeOffset.MinValue;

        public void ResetBackoff()
        {
            RetryDelay = RetryInitial;
            ResetReallocation();
        }

        public void ResetReallocation()
        {
            ReallocateDelay = ReallocateInitial;
            NextReallocate = DateTimeOffset.MinValue;
        }
    }

    /// <summary>A consumer's claim on a stream. Dispose to release.</summary>
    public sealed class Handle : IDisposable
    {
        private VideoStreamCoordinator? _owner;
        internal string Key = "";
        internal object Token = new();
        public VideoStreamClient Client { get; internal set; } = null!;

        internal Handle(VideoStreamCoordinator owner) => _owner = owner;

        /// <summary>Change this consumer's desired quality (e.g. grid → focus).</summary>
        public void SetDesiredQuality(string quality) => _owner?.UpdateDesire(this, quality);

        public void Dispose()
        {
            var o = _owner;
            _owner = null;
            o?.Release(this);
        }
    }

    /// <summary>
    /// Acquire the shared stream for <paramref name="camera"/> at the given
    /// desired quality. Streaming starts (or upgrades) as needed; the handle's
    /// client may already hold a frame from a previous session.
    /// </summary>
    public Handle Acquire(Camera camera, string quality, string? lens = null, bool pinned = false)
    {
        var key = $"{camera.Id}|{lens ?? "primary"}{(pinned ? "|pin" : "")}";
        Handle handle;
        Entry entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry { Camera = camera, Key = key, Lens = lens, Pinned = pinned, Client = ClientFactory() };
                _entries[key] = entry;
                var created = entry;
                created.Client.AllocationLost += () => OnAllocationLost(created);
                created.Client.StateChanged += state =>
                {
                    if (state == VideoState.Playing)
                        Log.Line($"[Video] {created.Camera.Name}{(created.Lens is { } l ? $":{l}" : "")}: first frame — playing");
                };
                // Not at the first frame: a stream that shows one and breaks,
                // again and again, would never be waited for any longer.
                created.Client.Recovered += () =>
                {
                    lock (_lock) created.ResetReallocation();
                };
            }
            entry.Camera = camera; // keep enrichment (PTZ flags, online state) fresh
            handle = new Handle(this) { Key = key, Client = entry.Client };
            entry.Desires[handle.Token] = quality;
        }
        Resolve(entry, immediate: true);
        return handle;
    }

    private void UpdateDesire(Handle handle, string quality)
    {
        Entry? entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(handle.Key, out entry)) return;
            // Saying the same again must not call off a retry that is waiting.
            if (entry.Desires.TryGetValue(handle.Token, out var before) && before == quality) return;
            entry.Desires[handle.Token] = quality;
        }
        Resolve(entry, immediate: false);
    }

    private void Release(Handle handle)
    {
        Entry? entry;
        lock (_lock)
        {
            if (!_entries.TryGetValue(handle.Key, out entry)) return;
            entry.Desires.Remove(handle.Token);
        }
        Resolve(entry, immediate: false);
    }

    /// <summary>
    /// Pause or resume display decode on every non-pinned stream (stream
    /// keep-alive grace — pinned windows stay visible and keep decoding).
    /// The macOS analog is RTSPClientManager.setRenderPaused.
    /// </summary>
    public void SetRenderPaused(bool paused)
    {
        List<VideoStreamClient> clients;
        lock (_lock) clients = _entries.Values.Where(e => !e.Pinned).Select(e => e.Client).ToList();
        foreach (var client in clients) client.SetRenderPaused(paused);
    }

    /// <summary>Stop every non-pinned stream and free its allocation (panel closed).</summary>
    public void ReleaseAllExceptPinned()
    {
        List<Entry> entries;
        lock (_lock) entries = _entries.Values.Where(e => !e.Pinned).ToList();
        foreach (var e in entries)
        {
            lock (_lock) e.Desires.Clear();
            Resolve(e, immediate: true);
        }
    }

    // MARK: - Holds

    /// <summary>
    /// Ends every stream of a held site (see <see cref="IsHeld"/>) and gives its
    /// allocation back. Tiles keep their claim and their last picture.
    /// </summary>
    public void EndHeldStreams()
    {
        List<Entry> held;
        lock (_lock) held = _entries.Values.Where(e => IsHeld(e.Camera)).ToList();
        foreach (var entry in held)
        {
            bool wanted;
            lock (_lock)
            {
                wanted = Wanted(entry) != null;
                entry.Generation++; // calls off whatever was scheduled
                entry.ResetBackoff();
            }
            if (!wanted) continue; // stopped already
            entry.Client.Hold();
            ReleaseAllocation(entry);
        }
    }

    /// <summary>The site's console has answered: start the streams that waited for it, in turn.</summary>
    public void Resume(string siteId)
    {
        var waiting = new List<(Entry Entry, string Quality, int Gen)>();
        lock (_lock)
        {
            foreach (var e in _entries.Values)
            {
                if (e.Camera.SiteId != siteId || e.Switching || e.RequestedQuality != null) continue;
                if (Wanted(e) is { } want) waiting.Add((e, want, ++e.Generation));
            }
        }
        foreach (var (entry, quality, gen) in waiting) _ = SwitchInTurn(entry, quality, gen, TimeSpan.Zero);
    }

    // MARK: - Effective-quality resolution

    private static int Rank(string quality) => quality switch
    {
        "low" => 0,
        "medium" => 1,
        "high" => 2,
        _ => 3 // fixed lenses ("package") never compete
    };

    private static string? Wanted(Entry entry)
        => entry.Desires.Values.OrderByDescending(Rank).FirstOrDefault();

    private void Resolve(Entry entry, bool immediate)
    {
        string? want, active;
        int gen;
        lock (_lock)
        {
            want = Wanted(entry);
            // Compare against what was asked for, not what the controller
            // granted: a camera without the wanted substream answers with a
            // fallback tier, and re-resolving on that would loop forever.
            active = entry.RequestedQuality;
            gen = ++entry.Generation;
            // That quality, or the best this camera has for it, is playing already.
            if (want != null && entry.Fallbacks.GetValueOrDefault(want, want) == entry.ActiveQuality)
            {
                entry.RequestedQuality = active = want;
            }
            if (want == null) entry.Fallbacks.Clear(); // the next viewer asks afresh
        }

        if (want == null)
        {
            // Last consumer gone: stop and free, keep the entry + last frame.
            entry.Client.Stop();
            ReleaseAllocation(entry);
            return;
        }
        if (want == active) return;

        var isUpgrade = active == null || Rank(want) > Rank(active);
        if (isUpgrade || immediate)
        {
            _ = SwitchAsync(entry, want, gen);
        }
        else
        {
            // Downgrade: settle first (macOS anti-churn behavior).
            _ = SwitchLater(entry, want, gen, DowngradeSettle);
        }
    }

    private async Task SwitchLater(Entry entry, string quality, int gen, TimeSpan delay)
    {
        await Task.Delay(delay, Clock);
        lock (_lock)
        {
            if (entry.Generation != gen) return; // superseded
        }
        await SwitchAsync(entry, quality, gen);
    }

    /// <summary>A switch the coordinator makes on its own, after <paramref name="delay"/> and in turn.</summary>
    private async Task SwitchInTurn(Entry entry, string quality, int gen, TimeSpan delay)
    {
        if (delay > TimeSpan.Zero) await Task.Delay(delay, Clock);
        TimeSpan turn;
        lock (_lock)
        {
            if (entry.Generation != gen) return; // superseded
            turn = TakeTurn();
        }
        if (turn > TimeSpan.Zero) await SwitchLater(entry, quality, gen, turn);
        else await SwitchAsync(entry, quality, gen);
    }

    /// <summary>How long until the turn taken here comes. Caller holds the lock.</summary>
    private TimeSpan TakeTurn()
    {
        var now = Clock.GetUtcNow();
        // A clock set back must not make everyone wait for the old time.
        var at = _nextTurn > now && _nextTurn - now < Turn * 1000 ? _nextTurn : now;
        _nextTurn = at + Turn;
        return at - now;
    }

    private async Task SwitchAsync(Entry entry, string quality, int gen)
    {
        lock (_lock)
        {
            if (entry.Switching || entry.Generation != gen) return;
            if (IsHeld(entry.Camera)) return; // Resume starts it
            entry.Switching = true;
        }
        // True once this switch reached a settled state (started, or abandoned
        // because nobody wants the stream any more). A failed allocation is
        // retried with backoff instead of re-resolving in a tight loop.
        var settled = false;
        var isLeftToResume = false;
        try
        {
            string ask;
            lock (_lock) ask = entry.Fallbacks.GetValueOrDefault(quality, quality);
            // Allocate the new quality BEFORE releasing the old one.
            var result = entry.Pinned
                ? await _service.CreatePinnedStreamUrlAsync(entry.Camera, ask)
                : await _service.CreateRtspStreamUrlAsync(entry.Camera, ask);
            if (result is not { } r)
            {
                isLeftToResume = !ScheduleRetry(entry, quality);
                return;
            }

            string? old;
            bool abandoned, superseded, release;
            lock (_lock)
            {
                if (r.quality == quality) entry.Fallbacks.Remove(quality);
                else entry.Fallbacks[quality] = r.quality;
                old = entry.ActiveQuality;
                var want = Wanted(entry);
                // The last consumer may have released while the POST was in
                // flight (panel closed): adopting the allocation now would leak
                // it server-side. Likewise when the computer goes to sleep.
                abandoned = want == null || IsHeld(entry.Camera);
                // Another quality is wanted by now, and a picture is up: don't
                // hand over to a stream that is on its way out again.
                superseded = want != null && want != quality && want != r.quality && old != null;
                if (abandoned || superseded)
                {
                    // Unless it is the very allocation still playing.
                    release = r.quality != old;
                }
                else
                {
                    release = false;
                    entry.RequestedQuality = want == r.quality ? want : quality;
                    entry.ActiveQuality = r.quality;
                }
                entry.RetryDelay = RetryInitial;
            }
            if (abandoned || superseded)
            {
                if (release) ReleaseQuality(entry, r.quality);
                settled = true;
                return;
            }

            if (old != null && old != r.quality)
            {
                // Seamless switch: the client keeps the old session decoding
                // (live picture) until the new one paints its first frame.
                // Releasing the old allocation any earlier would kill that
                // session server-side and freeze the picture for the handover.
                entry.Client.Start(FfmpegEngine.MapUrl(r.url), onPreviousSessionEnded: () =>
                {
                    // Unless a later switch went back to it: the controller has
                    // one allocation per quality, and it is playing again.
                    bool inUse;
                    lock (_lock) inUse = entry.ActiveQuality == old;
                    if (!inUse) ReleaseQuality(entry, old);
                });
            }
            else
            {
                entry.Client.Start(FfmpegEngine.MapUrl(r.url));
            }
            StopIfReleasedMeanwhile(entry);
            settled = true;
        }
        catch (Exception ex)
        {
            Log.Line($"[Video] quality switch failed for {entry.Camera.Name}: {ex.Message}");
            isLeftToResume = !ScheduleRetry(entry, quality);
        }
        finally
        {
            string? wantNow = null, requestedNow = null;
            lock (_lock)
            {
                entry.Switching = false;
                // Resume passes over a stream that is still switching. If the
                // site has answered since it was found held, that was it.
                if (isLeftToResume && !IsHeld(entry.Camera)) settled = true;
                if (settled)
                {
                    wantNow = Wanted(entry);
                    requestedNow = entry.RequestedQuality;
                }
            }
            // A desire that arrived mid-switch was dropped at the top of
            // SwitchAsync (Switching was true) — pick it up now.
            if (settled && wantNow != requestedNow) Resolve(entry, immediate: true);
        }
    }

    /// <summary>
    /// The last viewer may have left, or the computer gone to sleep, just before
    /// the client started on an allocation that was given back by then.
    /// </summary>
    private void StopIfReleasedMeanwhile(Entry entry)
    {
        bool released, wanted;
        lock (_lock)
        {
            released = entry.ActiveQuality == null;
            wanted = Wanted(entry) != null;
        }
        if (!released) return;
        if (wanted) entry.Client.Hold();
        else entry.Client.Stop();
    }

    /// <summary>
    /// Retry every failing stream now, with its backoff reset. Called after the
    /// user trusted the controller's new certificate: every failure so far was
    /// the rejected key, so waiting out the accumulated backoff would only
    /// delay the picture.
    /// </summary>
    public void RetryFailedNow()
    {
        var due = new List<(Entry Entry, string Quality, int Gen)>();
        lock (_lock)
        {
            foreach (var e in _entries.Values)
            {
                if (e.Switching || Wanted(e) is not { } want) continue;
                if (e.ActiveQuality != null && e.Client.State != VideoState.Failed) continue;
                e.Fallbacks.Clear();
                e.ResetBackoff();
                due.Add((e, e.RequestedQuality ?? want, ++e.Generation));
            }
        }
        foreach (var (entry, quality, gen) in due) _ = SwitchInTurn(entry, quality, gen, TimeSpan.Zero);
    }

    /// <summary>
    /// The client gets no video out of its URL any more: allocate the same quality again
    /// (the controller answers with a live URL) instead of letting the client
    /// retry a deleted one forever. Rate-limited per entry so a controller whose
    /// RTSP side is down doesn't turn every reconnect into a POST.
    /// </summary>
    private void OnAllocationLost(Entry entry)
    {
        string quality;
        int gen;
        lock (_lock)
        {
            if (entry.Switching || entry.Desires.Count == 0 || entry.RequestedQuality is not { } requested) return;
            var now = Clock.GetUtcNow();
            if (now < entry.NextReallocate) return;
            entry.NextReallocate = now + entry.ReallocateDelay;
            entry.ReallocateDelay = TimeSpan.FromTicks(Math.Min(entry.ReallocateDelay.Ticks * 2, ReallocateMax.Ticks));
            quality = requested;
            gen = ++entry.Generation;
        }
        Log.Line($"[Video] {entry.Camera.Name}: stream URL no longer delivers; allocating a fresh one");
        _ = SwitchInTurn(entry, quality, gen, TimeSpan.Zero);
    }

    /// <summary>
    /// A failed allocation (429/5xx, unreachable controller) is retried with
    /// exponential backoff while the desire stands. A tile without a stream is
    /// told, so its spinner doesn't stay up forever (the last frame, if any,
    /// stays on screen); one that only failed to change quality plays on.
    /// What is wanted may have changed while the request was under way: the
    /// retry is for what is wanted now, as nothing else would ask for it.
    /// </summary>
    /// <returns>False if the site is held, so that <see cref="Resume"/> has to start the stream.</returns>
    private bool ScheduleRetry(Entry entry, string failed)
    {
        TimeSpan delay;
        bool playsOn;
        string want;
        int gen;
        lock (_lock)
        {
            if (Wanted(entry) is not { } wanted) return true; // nobody is watching any more
            if (IsHeld(entry.Camera)) return false;
            // Back to what is playing: nothing left to ask for.
            if (wanted != failed && entry.ActiveQuality != null && entry.RequestedQuality == wanted) return true;
            want = wanted;
            gen = ++entry.Generation; // replaces whatever was scheduled meanwhile
            playsOn = entry.ActiveQuality != null;
            delay = entry.RetryDelay;
            entry.RetryDelay = TimeSpan.FromTicks(Math.Min(entry.RetryDelay.Ticks * 2, RetryMax.Ticks));
        }
        if (!playsOn) entry.Client.ReportFailure();
        Log.Line($"[Video] allocation failed for {entry.Camera.Name}; retrying in {delay.TotalSeconds:0.#}s");
        _ = SwitchInTurn(entry, want, gen, delay);
        return true;
    }

    private void ReleaseAllocation(Entry entry)
    {
        string? q;
        lock (_lock)
        {
            q = entry.ActiveQuality;
            entry.ActiveQuality = null;
            entry.RequestedQuality = null;
        }
        if (q != null) ReleaseQuality(entry, q);
    }

    private void ReleaseQuality(Entry entry, string quality)
    {
        if (entry.Pinned) _service.ReleasePinnedStream(entry.Camera.Id, quality);
        else _service.ReleaseStream(entry.Camera.Id, quality);
    }

    public void Dispose()
    {
        List<Entry> entries;
        lock (_lock) { entries = _entries.Values.ToList(); _entries.Clear(); }
        foreach (var e in entries)
        {
            e.Client.Dispose();
            ReleaseAllocation(e);
        }
    }
}
