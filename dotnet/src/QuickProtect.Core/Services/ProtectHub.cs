using System.ComponentModel;
using System.Runtime.CompilerServices;
using QuickProtect.Core.Models;

namespace QuickProtect.Core.Services;

/// <summary>
/// Merges every configured site's <see cref="ProtectService"/> into the one
/// camera list the UI shows, and routes each per-camera call (streams, PTZ,
/// snapshots) to the console that camera belongs to. Port of the macOS
/// <c>ProtectHub</c>.
/// <para>
/// A site that fails (unreachable, rejected key, changed certificate) drops
/// out of the merged list and is reported in <see cref="SiteIssues"/>; the
/// panel only shows the full certificate card when no site is usable. The
/// exception is the time right after sleep, when the network is often not up
/// yet: see ProtectHub.Reconnect.cs, which also tries again to reach a site.
/// </para>
/// </summary>
public sealed partial class ProtectHub : INotifyPropertyChanged, IStreamAllocator, IDisposable
{
    /// <summary>A site that currently contributes no cameras, and why (a catalog key).</summary>
    public sealed record SiteIssue(string SiteId, string SiteName, string Message, bool IsCertificateChange);

    private readonly AppSettings _settings;
    private readonly Func<ControllerSite, ProtectService> _makeService;
    private readonly object _gate = new();
    private readonly Dictionary<string, ProtectService> _services = new();
    private readonly Dictionary<string, PropertyChangedEventHandler> _serviceHandlers = new();
    private readonly Dictionary<string, EventHandler> _connectionHandlers = new();
    private readonly Dictionary<string, PropertyChangedEventHandler> _siteHandlers = new();
    private readonly Dictionary<string, ActivityFeed> _feeds = new();
    private bool _watchesHighlights;
    private IReadOnlySet<string> _alertingCameras = new HashSet<string>();
    private IReadOnlyList<ControllerSite> _sites = Array.Empty<ControllerSite>();
    // Last known site of every camera any service listed — including a failing
    // site's, so its streams can still be released.
    private Dictionary<string, string> _siteForCamera = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A site's address or API key changed (after the new value is stored).</summary>
    public event EventHandler<string>? ConnectionChanged;

    /// <summary>A site was removed; its pinned windows should close.</summary>
    public event EventHandler<string>? SiteRemoved;

    /// <summary>
    /// Every message about a camera event, from the feeds that run. Raised on
    /// the thread of the site's feed, in the order its console sent them.
    /// </summary>
    public event Action<CameraDetection>? Detected;

    public ProtectHub(AppSettings settings, Func<ControllerSite, ProtectService> makeService)
    {
        _settings = settings;
        _makeService = makeService;
        Reconcile();
        _settings.SitesChanged += (_, _) => Reconcile();
        // An alert can only name a camera that is listed, so it is looked for with the panel closed.
        NeedCamerasInBackground(_ => { lock (_gate) return HasUnlistedAlertCamera; });
    }

    // MARK: - Merged state

    private IReadOnlyList<Camera> _cameras = Array.Empty<Camera>();
    /// <summary>Cameras from every healthy site, in site order; a duplicate id is kept once.</summary>
    public IReadOnlyList<Camera> Cameras => _cameras;

    private bool _isLoading;
    /// <summary>Any site is fetching, except quietly behind an error already on screen.</summary>
    public bool IsLoading => _isLoading;

    private IReadOnlyList<SiteIssue> _siteIssues = Array.Empty<SiteIssue>();
    public IReadOnlyList<SiteIssue> SiteIssues => _siteIssues;

    private CertificateChange? _blockingCertificateChange;
    /// <summary>
    /// A changed certificate while no site delivers cameras — the panel's
    /// full certificate card. With another site healthy the change is only an
    /// issue in <see cref="SiteIssues"/>.
    /// </summary>
    public CertificateChange? BlockingCertificateChange => _blockingCertificateChange;

    /// <summary>The first site's pending certificate change, for the review dialog.</summary>
    public CertificateChange? PendingCertificateChange
    {
        get { lock (_gate) return OrderedServices().Select(s => s.CertificateChange).FirstOrDefault(c => c != null); }
    }

    private string? _ptzErrorMessage;
    /// <summary>PTZ-only problems from any site (a catalog key), shown as a toast.</summary>
    public string? PtzErrorMessage => _ptzErrorMessage;

    public void ClearPtzError() => _ptzErrorMessage = null;

    public IReadOnlyList<ControllerSite> Sites => _sites;

    // MARK: - Services per site

    public ProtectService? ServiceForSite(string siteId)
    {
        lock (_gate) return _services.GetValueOrDefault(siteId);
    }

    public ProtectService? ServiceForCameraId(string cameraId)
    {
        lock (_gate)
            return _siteForCamera.TryGetValue(cameraId, out var site) ? _services.GetValueOrDefault(site) : null;
    }

    public ProtectService? ServiceFor(Camera camera)
        => (camera.SiteId.Length > 0 ? ServiceForSite(camera.SiteId) : null) ?? ServiceForCameraId(camera.Id);

    public ControllerSite? SiteFor(Camera camera)
    {
        string? id = camera.SiteId;
        if (string.IsNullOrEmpty(id)) lock (_gate) id = _siteForCamera.GetValueOrDefault(camera.Id);
        return _sites.FirstOrDefault(s => s.Id == id);
    }

    /// <summary>Site label for a camera's tile badge; null while only one site exists.</summary>
    public string? SiteBadge(Camera camera)
        => _sites.Count > 1 && SiteFor(camera) is { } site ? site.DisplayName : null;

    public CertificateChange? CertificateChangeFor(Camera camera) => ServiceFor(camera)?.CertificateChange;

    /// <summary>
    /// The pin identity for an RTSPS connection to <paramref name="connectHost"/>:
    /// the configured site whose host it is, so video and API share one pin.
    /// </summary>
    public string PinKeyFor(string connectHost)
    {
        foreach (var site in _sites)
            if (ControllerAddress.Parse(site.IpAddress) is { } address
                && string.Equals(address.Host, connectHost, StringComparison.OrdinalIgnoreCase))
                return address.PinKey;
        return connectHost;
    }

    private IEnumerable<ProtectService> OrderedServices()
        => _sites.Select(s => _services.GetValueOrDefault(s.Id)).OfType<ProtectService>();

    private void Reconcile()
    {
        var removed = new List<(string id, ProtectService service)>();
        var removedFeeds = new List<ActivityFeed>();
        var orphans = new HashSet<string>();
        lock (_gate)
        {
            var sites = _settings.Sites.ToList();
            var ids = sites.Select(s => s.Id).ToHashSet();
            foreach (var (id, service) in _services.Where(kv => !ids.Contains(kv.Key)).ToList())
            {
                service.PropertyChanged -= _serviceHandlers[id];
                _serviceHandlers.Remove(id);
                if (_sites.FirstOrDefault(s => s.Id == id) is { } oldSite)
                {
                    oldSite.ConnectionChanged -= _connectionHandlers[id];
                    oldSite.PropertyChanged -= _siteHandlers[id];
                }
                _connectionHandlers.Remove(id);
                _siteHandlers.Remove(id);
                _services.Remove(id);
                ForgetReconnect(id);
                if (_feeds.Remove(id, out var oldFeed)) removedFeeds.Add(oldFeed);
                removed.Add((id, service));
            }
            foreach (var site in sites.Where(s => !_services.ContainsKey(s.Id)))
            {
                var service = _makeService(site);
                var siteId = site.Id;
                PropertyChangedEventHandler onService = (_, e) => OnServiceChanged(siteId, e);
                EventHandler onConnection = (_, _) => ConnectionChanged?.Invoke(this, siteId);
                PropertyChangedEventHandler onSite = (_, e) =>
                {
                    if (e.PropertyName == nameof(ControllerSite.DisplayName)) Recompute();
                };
                service.PropertyChanged += onService;
                site.ConnectionChanged += onConnection;
                site.PropertyChanged += onSite;
                _serviceHandlers[siteId] = onService;
                _connectionHandlers[siteId] = onConnection;
                _siteHandlers[siteId] = onSite;
                _services[siteId] = service;
                var feed = new ActivityFeed(service.ConnectEventSocketAsync);
                feed.Changed += MergeActivity;
                feed.Detected += detection => Detected?.Invoke(detection);
                _feeds[siteId] = feed;
            }
            _sites = sites;
            orphans.UnionWith(removed.SelectMany(r => r.service.Cameras).Select(c => c.Id));
            // The same console can be listed by another site as well.
            orphans.ExceptWith(_services.Values.SelectMany(s => s.Cameras).Select(c => c.Id));
        }
        UpdateFeeds();
        EndReconnects(id => removed.Any(r => r.id == id));
        foreach (var feed in removedFeeds) feed.Dispose();
        if (removedFeeds.Count > 0) MergeActivity();
        _settings.ForgetAlerts(orphans);
        foreach (var (id, service) in removed)
        {
            SiteRemoved?.Invoke(this, id);
            service.CancelFetch();
            // Releases go to the removed console with the credentials it still holds in memory.
            _ = service.CleanupStreams();
            _ = service.CleanupPinnedStreams();
        }
        Recompute();
    }

    private void OnServiceChanged(string siteId, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProtectService.PtzErrorMessage))
        {
            if (ServiceForSite(siteId) is { PtzErrorMessage: { } message } service)
            {
                _ptzErrorMessage = message;
                service.ClearPtzError();
                Raise(nameof(PtzErrorMessage));
            }
            return;
        }
        if (e.PropertyName is nameof(ProtectService.Cameras) or nameof(ProtectService.IsLoading)
            or nameof(ProtectService.ErrorMessage) or nameof(ProtectService.CertificateChange))
            Recompute();
        // The console has just answered, so its feed needn't wait for the next attempt.
        if (e.PropertyName == nameof(ProtectService.Cameras))
        {
            ActivityFeed? feed;
            lock (_gate)
                feed = _services.GetValueOrDefault(siteId)?.HasCurrentCameraList == true ? _feeds.GetValueOrDefault(siteId) : null;
            feed?.RetryNow();
        }
    }

    /// <summary>
    /// Rebuilds the merged camera list, loading flag and per-site issues, and
    /// distributes a newly added site's first cameras over the layout profiles
    /// (see <see cref="AppSettings.SeedSiteCamerasIfNeeded"/>). Raises only what changed.
    /// </summary>
    public void Recompute()
    {
        var changed = new List<string>();
        var toSeed = new List<(string site, List<string> ids)>();
        CertificateChange? pending = null;
        var seedingDeferred = false;
        List<string>? completeList = null;
        lock (_gate)
        {
            var merged = new List<Camera>();
            var seen = new HashSet<string>();
            var map = new Dictionary<string, string>();
            var issues = new List<SiteIssue>();
            var anyFetching = false;
            var anyLoading = false;
            var allListed = true;
            foreach (var site in _sites)
            {
                if (!_services.TryGetValue(site.Id, out var service)) continue;
                var isFetching = service.IsLoading;
                anyFetching |= isFetching;
                anyLoading |= isFetching && !_quietFetches.Contains(site.Id);
                allListed &= service.HasCurrentCameraList;
                var cameras = service.Cameras;
                foreach (var cam in cameras) map.TryAdd(cam.Id, site.Id);
                if (service.CertificateChange is { } change)
                {
                    pending ??= change;
                    issues.Add(new SiteIssue(site.Id, site.DisplayName, ProtectService.CertificateChangedMessage, true));
                    continue;
                }
                if (service.ErrorMessage is { } error)
                {
                    var keepsCameras = KeepsCameras(site.Id, service);
                    if (!keepsCameras || _failedReconnects.GetValueOrDefault(site.Id) >= QuietReconnects)
                        issues.Add(new SiteIssue(site.Id, site.DisplayName, error, false));
                    if (!keepsCameras) continue;
                }
                foreach (var cam in cameras)
                    if (seen.Add(cam.Id)) merged.Add(cam);
                // Only the cameras this site owns: the same console added twice
                // must not hide the first site's cameras in the other profiles.
                var owned = cameras.Where(c => map[c.Id] == site.Id).Select(c => c.Id).ToList();
                if (owned.Count > 0) toSeed.Add((site.Id, owned));
            }
            seedingDeferred = anyFetching;
            // A site that is down, still loading or never asked leaves its
            // cameras out, and a layout judged without them could settle on the
            // wrong mode.
            if (!anyFetching && allListed && issues.Count == 0) completeList = merged.Select(c => c.Id).ToList();
            _siteForCamera = map;
            if (!SameCameras(merged, _cameras)) { _cameras = merged; changed.Add(nameof(Cameras)); }
            if (_isLoading != anyLoading) { _isLoading = anyLoading; changed.Add(nameof(IsLoading)); }
            if (!_siteIssues.SequenceEqual(issues)) { _siteIssues = issues; changed.Add(nameof(SiteIssues)); }
            var blocking = merged.Count == 0 ? pending : null;
            if (!Equals(blocking, _blockingCertificateChange))
            {
                _blockingCertificateChange = blocking;
                changed.Add(nameof(BlockingCertificateChange));
            }
        }
        // Outside the lock: seeding writes preferences and raises settings events.
        // Only once every site has finished loading, so camera ownership is
        // settled (the next completion recomputes again).
        if (!seedingDeferred)
            foreach (var (site, ids) in toSeed) _settings.SeedSiteCamerasIfNeeded(site, ids);
        if (completeList != null) _settings.SeedGridModesIfNeeded(completeList);
        // A list that arrived can settle which site an alerting camera belongs to.
        UpdateFeeds();
        foreach (var name in changed) Raise(name);
        // Pinned windows and Settings follow any site's certificate state.
        Raise(nameof(PendingCertificateChange));
        ReleaseAnswered();
        UpdateReconnects();
    }

    // MARK: - Activity

    private IReadOnlyDictionary<string, ActivityKind> _activity = new Dictionary<string, ActivityKind>();
    /// <summary>
    /// Cameras that currently report motion, a detection or a ring, from every
    /// site's event feed. Empty unless <see cref="WatchActivity"/> is on.
    /// </summary>
    public IReadOnlyDictionary<string, ActivityKind> Activity => _activity;

    /// <summary>
    /// Follows every site's event feed for highlights, or stops. On only while a
    /// grid is on screen: nobody sees a highlight otherwise.
    /// </summary>
    public void WatchActivity(bool on)
    {
        lock (_gate)
        {
            if (on == _watchesHighlights) return;
            _watchesHighlights = on;
        }
        UpdateFeeds();
        MergeActivity();
    }

    /// <summary>
    /// Follows the feeds of the sites with one of these cameras, also while the
    /// panel is closed. Empty while alerts are paused.
    /// </summary>
    public void WatchForAlerts(IReadOnlySet<string> cameraIds)
    {
        lock (_gate)
        {
            if (_alertingCameras.SetEquals(cameraIds)) return;
            _alertingCameras = cameraIds.ToHashSet();
        }
        UpdateFeeds();
        RecheckBackgroundNeeds();
    }

    /// <summary>
    /// Highlights wait for a held site, whose tiles do so too. Alerts don't:
    /// their feed keeps trying by itself and is up as soon as the network is.
    /// Caller holds _gate.
    /// </summary>
    private bool NeedsFeed(string siteId)
    {
        if (_isAsleep) return false;
        if (_watchesHighlights && !_held.ContainsKey(siteId)) return true;
        if (_alertingCameras.Count == 0 || !_services.TryGetValue(siteId, out var service)) return false;
        if (service.Cameras.Any(c => _alertingCameras.Contains(c.Id))) return true;
        // Until a site has delivered its list, a camera nobody has listed may be its.
        return service.Cameras.Count == 0 && !service.HasCurrentCameraList && HasUnlistedAlertCamera;
    }

    /// <summary>
    /// A camera has alerts on, but no site has listed it: one that hasn't
    /// answered yet may have it. Caller holds _gate.
    /// </summary>
    private bool HasUnlistedAlertCamera => _alertingCameras.Any(id => !_siteForCamera.ContainsKey(id));

    /// <summary>The sites whose event feed is being followed.</summary>
    public IReadOnlySet<string> FollowedSites
    {
        get { lock (_gate) return _feeds.Where(f => f.Value.IsRunning).Select(f => f.Key).ToHashSet(); }
    }

    private void MergeActivity()
    {
        lock (_gate)
        {
            var merged = new Dictionary<string, ActivityKind>();
            foreach (var feed in _watchesHighlights ? _feeds.Values.ToList() : [])
                foreach (var (camera, kind) in feed.Active) merged.MergeMostUrgent(camera, kind);
            if (merged.SameAs(_activity)) return;
            _activity = merged;
        }
        Raise(nameof(Activity));
    }

    private static bool SameCameras(IReadOnlyList<Camera> a, IReadOnlyList<Camera> b)
        => a.Count == b.Count && a.Zip(b).All(p => ReferenceEquals(p.First, p.Second)
            || (p.First.Id == p.Second.Id && p.First.Name == p.Second.Name && p.First.State == p.Second.State
                && p.First.SiteId == p.Second.SiteId && p.First.IsPtz == p.Second.IsPtz
                && p.First.CanZoom == p.Second.CanZoom && p.First.DetectsSameAs(p.Second)));

    // MARK: - Fan-out

    /// <summary>Fetches every site's camera list concurrently (each service coalesces and throttles on its own).</summary>
    public async Task FetchCamerasAsync(bool forced = false)
    {
        List<ProtectService> all;
        bool wasQuiet;
        lock (_gate)
        {
            all = OrderedServices().ToList();
            // Someone asks for this one, also if it joins an attempt under way.
            wasQuiet = _quietFetches.Count > 0;
            _quietFetches.Clear();
        }
        if (wasQuiet) Recompute();
        await Task.WhenAll(all.Select(s => s.FetchCamerasAsync(forced)));
        Recompute();
    }

    public async Task RefetchForNewConnectionAsync(string siteId)
    {
        // The open feed still talks to the old console.
        ActivityFeed? feed;
        lock (_gate) feed = _feeds.GetValueOrDefault(siteId);
        feed?.Stop();
        UpdateFeeds();
        if (ServiceForSite(siteId) is { } service) await service.RefetchForNewConnectionAsync();
        Recompute();
    }

    private List<ProtectService> AllServices()
    {
        lock (_gate) return _services.Values.ToList();
    }

    public void CancelFetch() => AllServices().ForEach(s => s.CancelFetch());

    public Task CleanupStreams() => Task.WhenAll(AllServices().Select(s => s.CleanupStreams()));

    public Task CleanupPinnedStreams() => Task.WhenAll(AllServices().Select(s => s.CleanupPinnedStreams()));

    public Task ReleasesSettled() => Task.WhenAll(AllServices().Select(s => s.ReleasesSettled()));

    /// <summary>Trusts <paramref name="host"/>'s pending certificate through the service(s) using it.</summary>
    public void TrustPendingCertificate(string host)
    {
        var all = AllServices();
        var matching = all.Where(s => s.CertificateChange?.Host == host).ToList();
        if (matching.Count == 0)
            // A pin under another key format (listed in Settings): any service
            // can promote it in the shared store.
            all.FirstOrDefault()?.TrustPendingCertificate(host);
        else
            matching.ForEach(s => s.TrustPendingCertificate(host));
    }

    // MARK: - Per-camera routing

    public Task<(string url, string quality)?> CreateRtspStreamUrlAsync(Camera camera, string quality = "medium")
        => CreateStreamAsync(camera, s => s.CreateRtspStreamUrlAsync(camera, quality), (s, q) => s.ReleaseStream(camera.Id, q));

    public Task<(string url, string quality)?> CreatePinnedStreamUrlAsync(Camera camera, string quality = "high")
        => CreateStreamAsync(camera, s => s.CreatePinnedStreamUrlAsync(camera, quality), (s, q) => s.ReleasePinnedStream(camera.Id, q));

    /// <summary>
    /// A site removed while its console was still answering: nobody could release
    /// the stream through the hub any more, so it is given back here.
    /// </summary>
    private async Task<(string url, string quality)?> CreateStreamAsync(Camera camera,
        Func<ProtectService, Task<(string url, string quality)?>> create, Action<ProtectService, string> release)
    {
        if (ServiceFor(camera) is not { } service) return null;
        var stream = await create(service).ConfigureAwait(false);
        if (stream is not { } granted || AllServices().Contains(service)) return stream;
        release(service, granted.quality);
        return null;
    }

    public void ReleaseStream(string cameraId, string quality)
        => ServiceForCameraId(cameraId)?.ReleaseStream(cameraId, quality);

    public void ReleasePinnedStream(string cameraId, string quality)
        => ServiceForCameraId(cameraId)?.ReleasePinnedStream(cameraId, quality);

    public Task<byte[]?> FetchPackageSnapshotAsync(Camera camera)
        => ServiceFor(camera)?.FetchPackageSnapshotAsync(camera) ?? Task.FromResult<byte[]?>(null);

    public Task<byte[]?> FetchCameraSnapshotAsync(Camera camera)
        => ServiceFor(camera)?.FetchCameraSnapshotAsync(camera) ?? Task.FromResult<byte[]?>(null);

    /// <summary>The still image for an alert; null if the console is slow or busy.</summary>
    public Task<byte[]?> FetchAlertImageAsync(Camera camera)
        => ServiceFor(camera)?.FetchAlertImageAsync(camera) ?? Task.FromResult<byte[]?>(null);

    public void PtzSetAxes(string cameraId, double? pan = null, double? tilt = null, double? zoom = null)
        => ServiceForCameraId(cameraId)?.PtzSetAxes(cameraId, pan, tilt, zoom);

    public void PtzStopAll(string cameraId) => ServiceForCameraId(cameraId)?.PtzStopAll(cameraId);

    public void Dispose()
    {
        List<ActivityFeed> feeds;
        lock (_gate)
        {
            _isAsleep = true; // no further attempts
            feeds = _feeds.Values.ToList();
        }
        EndReconnects(_ => true);
        foreach (var feed in feeds) feed.Dispose();
        foreach (var service in AllServices()) service.Dispose();
    }

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
