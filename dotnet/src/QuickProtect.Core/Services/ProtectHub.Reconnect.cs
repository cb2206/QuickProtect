using QuickProtect.Core.Models;

namespace QuickProtect.Core.Services;

/// <summary>
/// Reaching consoles again. A site that can't be reached is asked for its
/// cameras again and again: when the app started before the network was up, when
/// the console was away for a while, and after sleep. Port of "Stream holds" and
/// "Reconnecting" in the macOS <c>ProtectHub</c>.
/// <para>
/// Sleep holds every site: its streams and its event feed end, its cameras stay
/// listed. After waking, a site is released once its console has answered, so the
/// tiles wait for the network instead of each failing at it, and a single
/// request per site does the trying.
/// </para>
/// </summary>
public sealed partial class ProtectHub
{
    /// <summary>
    /// Failed attempts that are normal while Wi-Fi comes up, and not worth a
    /// notice above the grid.
    /// </summary>
    internal const int QuietReconnects = 3;

    /// <summary>
    /// Serializes <see cref="UpdateReconnects"/>, so that the last one to run sees
    /// the final state. Taken before <see cref="_gate"/>, never under it.
    /// </summary>
    private readonly object _reconnectGate = new();
    /// <summary>Starting and stopping feeds, one decision at a time. Taken before <see cref="_gate"/>.</summary>
    private readonly object _feedGate = new();

    // Under _gate.
    private bool _isPanelOpen;
    private bool _isAsleep;
    /// <summary>Sites that wait for their console after sleep; true if their cameras stay on screen meanwhile.</summary>
    private readonly Dictionary<string, bool> _held = new();
    private readonly Dictionary<string, CancellationTokenSource> _reconnects = new();
    /// <summary>
    /// Sites whose current request is an automatic one behind an error that is
    /// already on screen, which shouldn't blink with every attempt.
    /// </summary>
    private readonly HashSet<string> _quietFetches = new();
    /// <summary>Failed attempts per site since waking, or since it was last reached.</summary>
    private readonly Dictionary<string, int> _failedReconnects = new();
    private readonly List<Func<string, bool>> _cameraNeeds = new();
    private readonly List<Func<string, bool>> _streamNeeds = new();

    /// <summary>Waits between attempts to reach a site (tests decide when they end).</summary>
    internal Func<TimeSpan, CancellationToken, Task> ReconnectWait { get; set; } = Task.Delay;

    /// <summary>
    /// A site held since sleep answered: whatever plays from it can connect.
    /// Raised after the change of <see cref="Cameras"/> that came with it, on any thread.
    /// </summary>
    public event EventHandler<string>? SiteReconnected;

    /// <summary>Somebody looks at the panel, and waits for cameras that aren't there.</summary>
    public bool IsPanelOpen
    {
        get { lock (_gate) return _isPanelOpen; }
        set
        {
            lock (_gate)
            {
                if (_isPanelOpen == value) return;
                _isPanelOpen = value;
            }
            // A long wait from before would outlast the panel's own attempt.
            if (value) EndReconnects(_ => true);
            UpdateReconnects();
        }
    }

    /// <summary>
    /// Says which sites (by id) are needed while the panel is closed, because
    /// something waits for cameras they haven't listed yet. Pinned windows are
    /// covered already. Called on any thread, and only for sites without a
    /// camera list; it must not wait for anything. Call
    /// <see cref="RecheckBackgroundNeeds"/> when the answer changes.
    /// </summary>
    public void NeedCamerasInBackground(Func<string, bool> isNeeded)
    {
        lock (_gate) _cameraNeeds.Add(isNeeded);
        UpdateReconnects();
    }

    /// <summary>
    /// The same for streams that wait with the panel closed: says which sites
    /// have one. Asked only about held sites, whose streams start once their
    /// console has answered. Pinned windows are covered already here, too.
    /// </summary>
    public void NeedStreamsInBackground(Func<string, bool> isNeeded)
    {
        lock (_gate) _streamNeeds.Add(isNeeded);
        UpdateReconnects();
    }

    public void RecheckBackgroundNeeds() => UpdateReconnects();

    // MARK: - Sleep

    /// <summary>The site's streams must wait: the computer slept, and the console hasn't answered since.</summary>
    public bool IsHeld(string siteId)
    {
        lock (_gate) return _held.ContainsKey(siteId);
    }

    public bool IsHeld(Camera camera)
    {
        lock (_gate)
            return _held.Count > 0
                && _held.ContainsKey(camera.SiteId.Length > 0 ? camera.SiteId : _siteForCamera.GetValueOrDefault(camera.Id, ""));
    }

    /// <summary>The computer is about to sleep.</summary>
    public void SuspendForSleep()
    {
        List<ProtectService> services;
        lock (_gate)
        {
            _isAsleep = true;
            services = _services.Values.ToList();
            foreach (var (id, service) in _services)
                _held.TryAdd(id, service.ErrorMessage == null && service.CertificateChange == null && service.Cameras.Count > 0);
        }
        EndReconnects(_ => true);
        lock (_gate) _failedReconnects.Clear();
        foreach (var service in services) service.CancelFetch();
        UpdateFeeds();
    }

    /// <summary>The computer is awake, though its network may not be.</summary>
    public void ResumeAfterWake()
    {
        foreach (var service in AllServices())
        {
            service.ResetConnections();
            // An answer from before sleep says nothing about the network now.
            service.ForgetFetchOutcome();
        }
        lock (_gate) _isAsleep = false;
        UpdateFeeds();
        UpdateReconnects();
    }

    /// <summary>
    /// A failing site's cameras stay on screen after sleep: it is being reached
    /// again, and nothing says it won't be. Caller holds the lock.
    /// </summary>
    private bool KeepsCameras(string siteId, ProtectService service)
        => _held.GetValueOrDefault(siteId) && service.LastFetchOutcome != FetchOutcome.Rejected;

    /// <summary>Starts and stops feeds so that exactly those run that somebody needs.</summary>
    private void UpdateFeeds()
    {
        lock (_feedGate)
        {
            List<(ActivityFeed Feed, bool Runs)> feeds;
            lock (_gate)
                feeds = _feeds.Select(f => (f.Value, NeedsFeed(f.Key))).ToList();
            foreach (var (feed, runs) in feeds)
                if (runs) feed.Start(); else feed.Stop();
        }
    }

    // MARK: - Attempts

    /// <summary>The wait after the given number of failed attempts.</summary>
    internal static TimeSpan ReconnectDelay(int failures, TimeSpan longest)
    {
        var delay = TimeSpan.FromSeconds(1 << Math.Clamp(failures - 1, 0, 6));
        return delay < longest ? delay : longest;
    }

    /// <summary>
    /// Short while tiles on screen wait for the network after sleep, longer for a
    /// console that may be away for good, longest with the panel closed. Caller
    /// holds the lock.
    /// </summary>
    private TimeSpan LongestDelay(string siteId)
        => TimeSpan.FromSeconds(!_isPanelOpen ? 60 : _held.ContainsKey(siteId) ? 10 : 30);

    /// <summary>The site hasn't answered, and may if it is asked again. Caller holds the lock.</summary>
    private bool IsAwaited(string siteId, ProtectService service)
        => !_isAsleep
           && (_held.ContainsKey(siteId) || service.LastFetchOutcome is FetchOutcome.Unreachable or FetchOutcome.Cancelled);

    /// <summary>The console answered since it was last asked to, for better or worse.</summary>
    private static bool HasAnswered(ProtectService service)
        => !service.IsLoading && service.LastFetchOutcome is FetchOutcome.Succeeded or FetchOutcome.Rejected;

    /// <summary>
    /// Starts asking the sites somebody waits for, and stops asking the others.
    /// With the panel closed that is a pinned window, or whatever else says so
    /// (<see cref="NeedCamerasInBackground"/>, <see cref="NeedStreamsInBackground"/>).
    /// </summary>
    private void UpdateReconnects()
    {
        lock (_reconnectGate)
        {
            List<(string Id, bool IsHeld, bool HasCameras)> awaited;
            List<Func<string, bool>> needs, streamNeeds;
            bool isPanelOpen;
            lock (_gate)
            {
                awaited = _services.Where(s => IsAwaited(s.Key, s.Value))
                    .Select(s => (s.Key, _held.ContainsKey(s.Key), s.Value.Cameras.Count > 0)).ToList();
                needs = _cameraNeeds.ToList();
                streamNeeds = _streamNeeds.ToList();
                isPanelOpen = _isPanelOpen;
            }
            // Outside the lock: the answers come from elsewhere.
            var needed = awaited
                .Where(s => isPanelOpen || NeedsPinnedWindow(s.Id, s.IsHeld, s.HasCameras) || (!s.HasCameras && needs.Any(n => n(s.Id)))
                            || (s.IsHeld && streamNeeds.Any(n => n(s.Id))))
                .Select(s => s.Id).ToHashSet();
            EndReconnects(id => !needed.Contains(id));
            foreach (var id in needed) StartReconnect(id);
        }
    }

    /// <summary>
    /// A pinned window can't be restored before its site lists the camera, and
    /// one that is open waits for its stream after sleep.
    /// </summary>
    private bool NeedsPinnedWindow(string siteId, bool isHeld, bool hasCameras)
    {
        var pinned = _settings.PinnedCameras();
        if (pinned.Count == 0) return false;
        lock (_gate)
            return pinned.Any(p => _siteForCamera.TryGetValue(p.CameraId, out var site) ? isHeld && site == siteId : !hasCameras);
    }

    private void StartReconnect(string siteId)
    {
        CancellationTokenSource running;
        ProtectService? service;
        bool isHeld;
        lock (_gate)
        {
            if (_reconnects.ContainsKey(siteId) || !_services.TryGetValue(siteId, out service)) return;
            running = new CancellationTokenSource();
            _reconnects[siteId] = running;
            isHeld = _held.ContainsKey(siteId);
        }
        // A site that isn't held has just failed to answer, so that one waits first.
        _ = Task.Run(() => ReconnectAsync(siteId, service, hasFailed: !isHeld, running));
    }

    /// <summary>The only way to call attempts off: it leaves nothing behind that the attempt would have cleared.</summary>
    private void EndReconnects(Func<string, bool> ends)
    {
        var ended = new List<CancellationTokenSource>();
        lock (_gate)
        {
            foreach (var id in _reconnects.Keys.Where(ends).ToList())
            {
                ended.Add(_reconnects[id]);
                _reconnects.Remove(id);
                _quietFetches.Remove(id);
                if (!_held.ContainsKey(id)) _failedReconnects.Remove(id);
            }
        }
        // Outside the lock: whoever waits on the token may go on right here.
        foreach (var running in ended) running.Cancel();
    }

    private async Task ReconnectAsync(string siteId, ProtectService service, bool hasFailed, CancellationTokenSource running)
    {
        // Called off as soon as the entry is gone. Caller holds the lock.
        bool IsCurrent() => _reconnects.GetValueOrDefault(siteId) == running;
        while (true)
        {
            if (hasFailed)
            {
                TimeSpan delay;
                lock (_gate)
                {
                    if (!IsCurrent()) return;
                    var failures = _failedReconnects[siteId] = _failedReconnects.GetValueOrDefault(siteId) + 1;
                    delay = ReconnectDelay(failures, LongestDelay(siteId));
                }
                Recompute(); // enough of them are worth a notice
                try
                {
                    await ReconnectWait(delay, running.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            lock (_gate)
            {
                if (!IsCurrent()) return;
                // One the user is waiting for keeps its spinner.
                if (!_held.ContainsKey(siteId) && !service.IsLoading) _quietFetches.Add(siteId);
            }
            await service.FetchCamerasAsync().ConfigureAwait(false);
            lock (_gate)
            {
                if (!IsCurrent()) return;
                _quietFetches.Remove(siteId);
            }
            hasFailed = true;
            // Ends this one if the console answered.
            Recompute();
        }
    }

    /// <summary>
    /// Any fetch may be the one the console answers, such as the Retry button's;
    /// the tiles shouldn't sit out the wait for the next attempt.
    /// </summary>
    private void ReleaseAnswered()
    {
        List<string> answered;
        var released = new List<string>();
        lock (_gate)
        {
            if (_isAsleep) return;
            answered = _services.Where(s => (_held.ContainsKey(s.Key) || _reconnects.ContainsKey(s.Key)) && HasAnswered(s.Value))
                .Select(s => s.Key).ToList();
            if (answered.Count == 0) return;
            foreach (var id in answered)
            {
                _failedReconnects.Remove(id);
                if (_held.Remove(id)) released.Add(id);
            }
        }
        EndReconnects(answered.Contains);
        if (released.Count == 0) return;
        // First the fresh camera list, so the tiles that start know their state.
        Recompute();
        UpdateFeeds();
        foreach (var id in released) SiteReconnected?.Invoke(this, id);
    }

    /// <summary>A removed site leaves nothing behind. Caller holds the lock; its attempts are ended separately.</summary>
    private void ForgetReconnect(string siteId)
    {
        _held.Remove(siteId);
        _failedReconnects.Remove(siteId);
    }
}
