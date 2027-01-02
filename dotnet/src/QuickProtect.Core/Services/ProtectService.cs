using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using QuickProtect.Core.Models;

namespace QuickProtect.Core.Services;

/// <summary>How a camera-list request ended, which decides whether asking again by itself makes sense.</summary>
public enum FetchOutcome
{
    Succeeded,
    /// <summary>The network or the console isn't up (yet): worth trying again.</summary>
    Unreachable,
    /// <summary>The console answered and won't serve us until something is changed.</summary>
    Rejected,
    /// <summary>Called off; says nothing about the console.</summary>
    Cancelled
}

/// <summary>
/// Handles all communication with the UniFi Protect controller — a port of the
/// macOS <c>ProtectService</c>.
///
/// Two HTTP paths, mirroring the original:
///  • Integration API (header <c>X-API-Key</c>): list cameras, create/delete
///    on-demand rtsps-stream allocations.
///  • Classic API (cookie auth: TOKEN + X-CSRF-Token): login, PTZ continuous moves,
///    and PTZ capability flags the Integration API doesn't expose.
///
/// Both share trust-on-first-use certificate pinning via <see cref="CertificateTrust"/>.
/// </summary>
public sealed class ProtectService : INotifyPropertyChanged, IDisposable, IStreamAllocator
{
    private readonly ControllerSite _settings;
    private readonly CertificateTrust _trust;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private IReadOnlyList<Camera> _cameras = Array.Empty<Camera>();
    public IReadOnlyList<Camera> Cameras { get => _cameras; private set { _cameras = value; Raise(); } }

    private bool _isLoading;
    public bool IsLoading { get => _isLoading; private set { _isLoading = value; Raise(); } }

    /// <summary>
    /// Controller reachability / API errors. The panel replaces the grid with an
    /// error card while this is set, so it must only carry problems that make
    /// the camera list itself unusable.
    /// </summary>
    private string? _errorMessage;
    public string? ErrorMessage { get => _errorMessage; private set { _errorMessage = value; Raise(); } }

    /// <summary>
    /// PTZ-only problems (classic-API login), surfaced as a toast — never in
    /// <see cref="ErrorMessage"/>, which would blank the grid. Cleared by the
    /// host once shown via <see cref="ClearPtzError"/>.
    /// </summary>
    private string? _ptzErrorMessage;
    public string? PtzErrorMessage { get => _ptzErrorMessage; private set { _ptzErrorMessage = value; Raise(); } }
    public void ClearPtzError() => _ptzErrorMessage = null;

    private bool _isClassicLoggedIn;
    public bool IsClassicLoggedIn { get => _isClassicLoggedIn; private set { _isClassicLoggedIn = value; Raise(); } }

    public const string CertificateChangedMessage =
        "The controller's certificate changed. Open Settings to review and trust it.";

    private CertificateChange? _certificateChange;
    /// <summary>
    /// The configured controller's certificate changed and awaits the user's
    /// decision. Derived from the pin store (not from whichever request failed
    /// first), so it survives restarts and can't be lost to a race — and it
    /// covers the RTSPS tunnel, which has no API call to attach an error to.
    /// Raised from whatever thread changed the store.
    /// </summary>
    public CertificateChange? CertificateChange
    {
        get { lock (_certificateLock) return _certificateChange; }
    }
    private readonly object _certificateLock = new();

    /// <summary>Re-reads the pending certificate for the configured controller.</summary>
    public void RefreshCertificateChange()
    {
        var change = ControllerAddress is { } address ? _trust.Change(address.PinKey) : null;
        lock (_certificateLock)
        {
            if (change == _certificateChange) return;
            _certificateChange = change;
        }
        Raise(nameof(CertificateChange));
    }

    /// <summary>
    /// Promotes the pending certificate for <paramref name="host"/> to the
    /// trusted pin and fetches the camera list again. Streams are restarted by
    /// the host (see <c>VideoStreamCoordinator.RetryFailedNow</c>).
    /// </summary>
    public void TrustPendingCertificate(string host)
    {
        _trust.TrustPending(host);
        RefreshCertificateChange();
        ErrorMessage = null;
        _ = FetchCamerasAsync(forced: true);
    }

    // Server-side allocations "<cameraId>:<quality>" held by the panel and by
    // pinned windows. The ledger only lets a DELETE through once neither side
    // holds (or is creating) the allocation — the controller shares it.
    private readonly StreamAllocationLedger _allocations = new();

    // DELETEs still on the wire, so quit can wait for them before the
    // HttpClient is disposed (which would cancel them).
    private readonly object _releaseLock = new();
    private readonly HashSet<Task> _releasesInFlight = new();

    // Classic-API credentials captured at login.
    private readonly object _credLock = new();
    private string? _csrfToken;
    private string? _tokenCookie;

    // Replaced as a whole by ResetConnections.
    private volatile HttpClient _integration;
    private volatile HttpClient _classic;

    /// <param name="site">The console this service talks to; one service per site (see <see cref="ProtectHub"/>).</param>
    public ProtectService(ControllerSite site, CertificateTrust trust)
    {
        _settings = site;
        _trust = trust;

        _integration = MakeClient();
        _classic = MakeClient();

        // Rejections happen on TLS callback threads (API and RTSPS tunnel);
        // the pin key follows the configured controller address.
        _trust.Changed += RefreshCertificateChange;
        _settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ControllerSite.IpAddress)) RefreshCertificateChange();
        };
        RefreshCertificateChange();
    }

    private HttpClient MakeClient() => new(MakeHandler()) { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Drops every open connection to the console, and the requests on them.
    /// After sleep they are dead without looking it: the next request would be
    /// sent into the void and only fail at its time limit.
    /// </summary>
    internal void ResetConnections()
    {
        var (integration, classic) = (_integration, _classic);
        _integration = MakeClient();
        _classic = MakeClient();
        integration.Dispose();
        classic.Dispose();
    }

    private HttpClientHandler MakeHandler()
    {
        // No automatic cookie handling: the classic API's TOKEN cookie is set
        // explicitly per request (like macOS). An auto-forwarded session cookie
        // on a login POST makes the controller reject it with 403 (CSRF guard),
        // which would break every re-login after the first.
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        };
        handler.SslProtocols = System.Security.Authentication.SslProtocols.Tls12
                               | System.Security.Authentication.SslProtocols.Tls13;
        // System trust first, then trust-on-first-use pinning of the controller's
        // key (see CertificateTrust). The pin is keyed by the configured
        // controller identity so the RTSPS tunnel consults the same one.
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
        {
            if (cert == null) return false;
            var pinKey = ControllerAddress?.PinKey ?? _settings.IpAddress;
            // A rejection records the new key as pending, which is what
            // CertificateChange reports.
            return _trust.Evaluate(pinKey, cert, errors);
        };
        return handler;
    }

    /// <summary>The <see cref="ControllerSite"/> id stamped on every camera this service returns.</summary>
    public string SiteId => _settings.Id;

    /// <summary>
    /// The API key as sent: surrounding whitespace dropped — a key pasted from a
    /// browser or password manager often carries a trailing newline, which the
    /// console rejects with 401 just like a wrong key.
    /// </summary>
    private string ApiKeyHeader => _settings.ApiKey.Trim();

    /// <summary>The configured controller, normalised (host, optional port, pin identity).</summary>
    public ControllerAddress? ControllerAddress => ControllerAddress.Parse(_settings.IpAddress);

    private Uri? MakeUrl(string path)
        => ControllerAddress is { } address ? new Uri($"{address.HttpsBase}/{path}") : null;

    /// <summary>Percent-encodes a controller-supplied identifier for use as one path segment.</summary>
    private static string PathSegment(string value) => Uri.EscapeDataString(value);

    // MARK: - Event feed (Integration API)

    /// <summary>The feed is silent while nothing happens; pings notice a dead connection and keep it from idling out.</summary>
    internal static readonly TimeSpan EventPingInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan EventPingTimeout = TimeSpan.FromSeconds(15);
    /// <summary>Shortened by tests.</summary>
    internal (TimeSpan Interval, TimeSpan Timeout) EventKeepAlive { get; set; } = (EventPingInterval, EventPingTimeout);

    /// <summary>
    /// Connects to the console's event WebSocket; null while the site isn't
    /// configured, and throws when the console refuses. The handshake goes
    /// through the same <see cref="HttpClient"/> as the camera list, so the feed
    /// trusts exactly the certificate that does.
    /// </summary>
    public async Task<WebSocket?> ConnectEventSocketAsync(CancellationToken ct = default)
    {
        if (ApiKeyHeader.Length == 0
            || MakeUrl("proxy/protect/integration/v1/subscribe/events") is not { } https) return null;
        var url = new UriBuilder(https) { Scheme = "wss" }.Uri;
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("X-API-Key", ApiKeyHeader);
            socket.Options.KeepAliveInterval = EventKeepAlive.Interval;
            // After sleep or a network change the socket can be half-open:
            // nothing fails, the pong just never comes. This ends it.
            socket.Options.KeepAliveTimeout = EventKeepAlive.Timeout;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(url, _integration, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // MARK: - Fetch camera list

    // Fetch-coalescing state, touched from arbitrary caller contexts (tray
    // toggle, refresh buttons, Settings). Guarded by _fetchLock.
    private readonly object _fetchLock = new();
    private Task? _fetchTask;
    // The controller address and API key the in-flight fetch was started with,
    // and the ones the current camera list was fetched with.
    private string? _fetchConnection;
    private string? _camerasConnection;
    private CancellationTokenSource? _fetchCts;
    private DateTime? _lastFetchSucceededAt;
    private ControllerRequestPolicy.PtzEnrichRecord? _lastPtzEnrich;

    private string Connection => $"{_settings.IpAddress}\n{_settings.ApiKey}";

    /// <summary>
    /// The camera list came from the console configured now. False before the
    /// first answer, and after a fetch that was cancelled or failed since the
    /// connection changed.
    /// </summary>
    public bool HasCurrentCameraList
    {
        get { lock (_fetchLock) return _camerasConnection == Connection; }
    }

    private FetchOutcome? _lastFetchOutcome;
    /// <summary>How the last camera-list request ended; null before the first, and after <see cref="ForgetFetchOutcome"/>.</summary>
    public FetchOutcome? LastFetchOutcome
    {
        get { lock (_fetchLock) return _lastFetchOutcome; }
    }

    private void Ended(FetchOutcome outcome)
    {
        lock (_fetchLock) _lastFetchOutcome = outcome;
    }

    /// <summary>
    /// Call before waiting for a new answer, so an old one isn't taken for it —
    /// nor for a reason to skip the next fetch.
    /// </summary>
    internal void ForgetFetchOutcome()
    {
        lock (_fetchLock)
        {
            _lastFetchOutcome = null;
            _lastFetchSucceededAt = null;
        }
    }

    /// <summary>
    /// Fetches the camera list, coalescing concurrent calls into one request
    /// chain (rapid panel toggles must not stack fetches against the
    /// controller's 10 req/s limit) and throttling automatic refreshes.
    /// <paramref name="forced"/> — a user-initiated refresh or Test Connection —
    /// bypasses the throttle but still joins an in-flight fetch.
    /// </summary>
    public Task FetchCamerasAsync(bool forced = false)
    {
        lock (_fetchLock)
        {
            if (_fetchTask is { } existing) return existing;
            if (!forced && ControllerRequestPolicy.ShouldSkipFetch(_lastFetchSucceededAt, DateTime.UtcNow))
                return Task.CompletedTask;
            _fetchCts?.Dispose();
            _fetchCts = new CancellationTokenSource();
            var ct = _fetchCts.Token;
            // Task.Run so no part of the fetch executes inside this lock: a
            // synchronously-failing fetch would otherwise clear _fetchTask
            // before it is even assigned (the runner's finally serializes on
            // the lock, which we still hold).
            var task = Task.Run(() => RunFetchAsync(forced, ct));
            _fetchTask = task;
            _fetchConnection = Connection;
            return task;
        }
    }

    /// <summary>
    /// The controller address or API key changed. Clears the old controller's
    /// error, cancels a fetch still talking to it and fetches again. A fetch
    /// already started for the new connection (Test Connection) is joined,
    /// not restarted, so its caller sees the real result.
    /// </summary>
    public async Task RefetchForNewConnectionAsync()
    {
        Task? stale = null;
        lock (_fetchLock)
        {
            // The last success was for the old controller; it must not let a
            // later automatic refresh skip the new one.
            _lastFetchSucceededAt = null;
            if (_fetchTask is { } inFlight && _fetchConnection != Connection)
            {
                _fetchCts?.Cancel();
                stale = inFlight;
            }
        }
        ErrorMessage = null;
        // Checked after the stale fetch ends: it may still have applied the old
        // controller's cameras just before it saw the cancellation.
        if (stale != null) await stale.ConfigureAwait(false);
        bool camerasAreStale;
        lock (_fetchLock) camerasAreStale = _camerasConnection != Connection;
        // The old controller's cameras must not stay on screen under the new
        // address's result: they aren't there, and their streams are gone.
        if (camerasAreStale && Cameras.Count > 0) Cameras = Array.Empty<Camera>();
        await FetchCamerasAsync(forced: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels an in-flight camera fetch. Called by the deferred stream
    /// teardown after the panel closes — a fetch that dies here must not
    /// surface an error card (see the cancellation check in PerformFetchAsync).
    /// </summary>
    public void CancelFetch()
    {
        lock (_fetchLock) _fetchCts?.Cancel();
    }

    private async Task RunFetchAsync(bool forced, CancellationToken ct)
    {
        try { await PerformFetchAsync(forced, ct).ConfigureAwait(false); }
        finally { lock (_fetchLock) _fetchTask = null; }
    }

    private async Task PerformFetchAsync(bool forced, CancellationToken ct)
    {
        Log.Line("[API] fetchCameras called");
        var connection = Connection;
        if (!IsConfigured(out var missing))
        {
            Log.Line("[API] validate failed");
            Ended(FetchOutcome.Rejected);
            ErrorMessage = missing;
            return;
        }
        IsLoading = true;

        try
        {
            var cameras = await RequestCameraListAsync(ct).ConfigureAwait(false);
            lock (_fetchLock)
            {
                _lastFetchSucceededAt = DateTime.UtcNow;
                _camerasConnection = connection;
                _lastFetchOutcome = FetchOutcome.Succeeded;
            }
            ApplySuccess(cameras);

            // If classic API credentials are configured, enrich PTZ flags —
            // throttled, since enrichment costs a login the controller audit-logs.
            // Only a SUCCESSFUL enrichment arms the throttle: recording a failed
            // attempt (e.g. a 429 in the panel-open request burst) would leave
            // the cameras flagged non-PTZ for the whole throttle window.
            if (!string.IsNullOrEmpty(_settings.Username) && !string.IsNullOrEmpty(_settings.Password)
                && (forced || !ShouldSkipPtzEnrich())
                && await EnrichPtzFlagsAsync(ct).ConfigureAwait(false))
            {
                lock (_fetchLock)
                    _lastPtzEnrich = new ControllerRequestPolicy.PtzEnrichRecord(
                        DateTime.UtcNow, _settings.Username, _settings.Password);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A fetch cancelled by the deferred teardown isn't a failure the
            // user should see — leave the camera list and error state alone.
            Ended(FetchOutcome.Cancelled);
            IsLoading = false;
        }
        catch (Exception ex)
        {
            ApplyError(ex);
        }
    }

    private bool ShouldSkipPtzEnrich()
    {
        lock (_fetchLock)
            return ControllerRequestPolicy.ShouldSkipPtzEnrich(
                _lastPtzEnrich, _settings.Username, _settings.Password, DateTime.UtcNow);
    }

    /// <summary>
    /// One camera-list request, retried once after the limiter's 1-second
    /// window when the controller answers 429 — a rapid panel toggle should
    /// recover silently rather than surface a rate-limit error card.
    /// </summary>
    private async Task<IReadOnlyList<Camera>> RequestCameraListAsync(CancellationToken ct)
    {
        try
        {
            return await RequestCameraListOnceAsync(ct).ConfigureAwait(false);
        }
        catch (ApiException e) when (e.StatusCode == 429)
        {
            Log.Line("[API] 429 — retrying after limiter window");
            await Task.Delay(TimeSpan.FromSeconds(1.1), ct).ConfigureAwait(false);
            return await RequestCameraListOnceAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<Camera>> RequestCameraListOnceAsync(CancellationToken ct)
    {
        var url = MakeUrl("proxy/protect/integration/v1/cameras") ?? throw new UriFormatException("invalid URL");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("X-API-Key", ApiKeyHeader);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");

        using var resp = await _integration.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new ApiException((int)resp.StatusCode, body);
        if (ControllerErrors.LooksLikeHtml(body))
            throw new NotJsonException(body);

        return ParseCameraList(body);
    }

    /// <summary>Integration API wraps the array as <c>{ "data": [...] }</c>; classic returns a bare array.</summary>
    private static IReadOnlyList<Camera> ParseCameraList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement arr = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
            ? data : root;
        if (arr.ValueKind != JsonValueKind.Array) return Array.Empty<Camera>();
        return arr.Deserialize<List<Camera>>() ?? new List<Camera>();
    }

    // MARK: - RTSP stream creation (Integration API)

    /// <summary>
    /// Creates an on-demand RTSP stream, degrading through the remaining quality
    /// tiers if the requested one isn't available. Returns the playable URL and
    /// the quality that actually succeeded, or null if every tier fails.
    /// </summary>
    public Task<(string url, string quality)?> CreateRtspStreamUrlAsync(Camera camera, string quality = "medium")
        => CreateStreamAsync(camera, quality, pinned: false);

    /// <summary>Stream-URL creation for a pinned floating window (tracked separately).</summary>
    public Task<(string url, string quality)?> CreatePinnedStreamUrlAsync(Camera camera, string quality = "high")
        => CreateStreamAsync(camera, quality, pinned: true);

    private async Task<(string url, string quality)?> CreateStreamAsync(Camera camera, string quality, bool pinned)
    {
        foreach (var tier in QualityFallbackLadder(quality))
        {
            var (outcome, url) = await RequestRtspStreamUrlAsync(camera, tier, pinned).ConfigureAwait(false);
            switch (outcome)
            {
                case StreamRequestOutcome.Success:
                    if (tier != quality)
                        Log.Line($"[Stream] {quality} unavailable for {camera.Name}; using {tier}");
                    return (url!, tier);
                case StreamRequestOutcome.QualityUnavailable:
                    continue;
                case StreamRequestOutcome.Failed:
                    return null;
            }
        }
        return null;
    }

    private static IEnumerable<string> QualityFallbackLadder(string quality) => quality switch
    {
        "high" => new[] { "high", "medium", "low" },
        "medium" => new[] { "medium", "low", "high" },
        "low" => new[] { "low", "medium", "high" },
        _ => new[] { quality } // a distinct lens (e.g. "package") is tried alone
    };

    /// <summary>
    /// Result of one stream-creation POST, so the quality-fallback ladder can
    /// tell "this camera doesn't offer that quality" (try the next tier) from
    /// rate-limiting or an unreachable controller (abort the ladder — see
    /// <see cref="ControllerRequestPolicy.AbortsQualityLadder"/>).
    /// </summary>
    private enum StreamRequestOutcome { Success, QualityUnavailable, Failed }

    private async Task<(StreamRequestOutcome outcome, string? url)> RequestRtspStreamUrlAsync(
        Camera camera, string quality, bool pinned)
    {
        Log.Line($"[Stream] requestRtspStreamURL({quality}) for {camera.Name}");
        var url = MakeUrl($"proxy/protect/integration/v1/cameras/{PathSegment(camera.Id)}/rtsps-stream");
        if (url == null) { Log.Line("[Stream] makeURL failed"); return (StreamRequestOutcome.Failed, null); }

        var key = StreamAllocationLedger.Key(camera.Id, quality);
        var owner = pinned ? StreamOwner.Pinned : StreamOwner.Panel;
        var succeeded = false;
        _allocations.BeginCreate(key);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("X-API-Key", ApiKeyHeader);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { qualities = new[] { quality } }), Encoding.UTF8, "application/json");

            using var resp = await _integration.SendAsync(req).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
            {
                Log.Line($"[Stream] HTTP {(int)resp.StatusCode}: {body}");
                return (ControllerRequestPolicy.AbortsQualityLadder((int)resp.StatusCode)
                    ? StreamRequestOutcome.Failed : StreamRequestOutcome.QualityUnavailable, null);
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty(quality, out var v) || v.ValueKind != JsonValueKind.String)
                return (StreamRequestOutcome.QualityUnavailable, null);

            succeeded = true;
            var playable = ToPlayableUrl(v.GetString()!);
            Log.Line($"[Stream] Created {quality} for {camera.Name}: {Log.RedactUrl(playable)}");
            return (StreamRequestOutcome.Success, playable);
        }
        catch (Exception ex)
        {
            Log.Line($"[Stream] request failed: {ex.Message}");
            return (StreamRequestOutcome.Failed, null);
        }
        finally
        {
            // A release that arrived while this POST was in flight was held back;
            // it is due now if the POST failed and nobody else holds the stream.
            if (_allocations.EndCreate(key, owner, succeeded))
                _ = DeleteRtspStream(camera.Id, quality);
        }
    }

    // MARK: - RTSP stream cleanup

    /// <summary>
    /// Releases every popover-owned allocation. The returned task completes when
    /// the DELETEs have been sent (or failed); callers other than quit ignore it.
    /// </summary>
    public Task CleanupStreams() => Task.WhenAll(_allocations.ReleaseAll(StreamOwner.Panel).Select(DeleteByKey));

    public void ReleaseStream(string cameraId, string quality)
    {
        if (_allocations.Release(StreamAllocationLedger.Key(cameraId, quality), StreamOwner.Panel))
            _ = DeleteRtspStream(cameraId, quality);
    }

    public void ReleasePinnedStream(string cameraId, string quality)
    {
        if (_allocations.Release(StreamAllocationLedger.Key(cameraId, quality), StreamOwner.Pinned))
            _ = DeleteRtspStream(cameraId, quality);
    }

    public Task CleanupPinnedStreams() => Task.WhenAll(_allocations.ReleaseAll(StreamOwner.Pinned).Select(DeleteByKey));

    /// <summary>
    /// Completes when every DELETE sent so far has reached the controller (or
    /// failed). Quit waits on it: releases fired by closing windows and stopping
    /// streams are fire-and-forget, and disposing the HttpClient under them
    /// would cancel them.
    /// </summary>
    public Task ReleasesSettled()
    {
        lock (_releaseLock) return Task.WhenAll(_releasesInFlight.ToArray());
    }

    private Task DeleteByKey(string key)
    {
        var parts = key.Split(':', 2);
        return parts.Length == 2 ? DeleteRtspStream(parts[0], parts[1]) : Task.CompletedTask;
    }

    /// <summary>
    /// Releases a server-side allocation. Fire-and-forget for callers during
    /// normal operation; quit awaits the returned task (bounded) so the
    /// controller isn't left holding sessions until its own timeout.
    /// </summary>
    private Task DeleteRtspStream(string cameraId, string quality)
    {
        var url = MakeUrl($"proxy/protect/integration/v1/cameras/{PathSegment(cameraId)}/rtsps-stream?qualities={quality}");
        if (url == null) return Task.CompletedTask;
        var release = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Delete, url);
                req.Headers.TryAddWithoutValidation("X-API-Key", ApiKeyHeader);
                using var _ = await _integration.SendAsync(req).ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Line($"[Stream] release failed: {ex.Message}"); }
        });
        lock (_releaseLock) _releasesInFlight.Add(release);
        _ = release.ContinueWith(t => { lock (_releaseLock) _releasesInFlight.Remove(t); }, TaskScheduler.Default);
        return release;
    }

    // MARK: - Classic API (cookie auth — required for PTZ)

    public async Task<bool> ClassicLoginAsync()
    {
        if (string.IsNullOrEmpty(_settings.Username) || string.IsNullOrEmpty(_settings.Password)) return false;
        var url = MakeUrl("api/auth/login");
        if (url == null) return false;

        Log.Line("[PTZ] classicLogin attempting...");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { username = _settings.Username, password = _settings.Password }),
                Encoding.UTF8, "application/json");

            using var resp = await _classic.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Line($"[PTZ] classicLogin FAILED (HTTP {(int)resp.StatusCode})");
                IsClassicLoggedIn = false;
                SetCreds(null, null);
                return false;
            }

            var csrf = resp.Headers.TryGetValues("X-CSRF-Token", out var vals) ? vals.FirstOrDefault() : null;
            var token = resp.Headers.TryGetValues("Set-Cookie", out var cookies)
                ? ParseTokenCookie(cookies) : null;
            SetCreds(csrf, token);

            IsClassicLoggedIn = true;
            Log.Line($"[PTZ] classicLogin OK, csrf={csrf != null}, token={token != null}");
            return true;
        }
        catch
        {
            Log.Line("[PTZ] classicLogin FAILED (exception)");
            IsClassicLoggedIn = false;
            SetCreds(null, null);
            return false;
        }
    }

    private void SetCreds(string? csrf, string? token)
    {
        lock (_credLock) { _csrfToken = csrf; _tokenCookie = token; }
    }

    /// <summary>Extracts the classic-API session token from Set-Cookie headers.</summary>
    public static string? ParseTokenCookie(IEnumerable<string> setCookieHeaders)
    {
        foreach (var header in setCookieHeaders)
            if (header.StartsWith("TOKEN=", StringComparison.Ordinal))
            {
                var value = header["TOKEN=".Length..].Split(';', 2)[0].Trim();
                if (value.Length > 0) return value;
            }
        return null;
    }

    /// <summary>Attaches the captured session cookie + CSRF token to a classic-API request.</summary>
    private void AddClassicAuth(HttpRequestMessage req)
    {
        string? csrf, token;
        lock (_credLock) { csrf = _csrfToken; token = _tokenCookie; }
        if (!string.IsNullOrEmpty(csrf)) req.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        if (!string.IsNullOrEmpty(token)) req.Headers.TryAddWithoutValidation("Cookie", $"TOKEN={token}");
    }

    // MARK: - Package snapshot (classic API)

    /// <summary>
    /// Fetches a JPEG snapshot of a camera's package lens. The package stream
    /// runs at 2 fps, so a client joining it mid-GOP waits many seconds for the
    /// first keyframe — the UI bridges that gap with this snapshot. Classic API
    /// only: the Integration API has no package-snapshot endpoint.
    /// </summary>
    public async Task<byte[]?> FetchPackageSnapshotAsync(Camera camera)
    {
        if (camera.Secondary == null) return null;
        bool hasToken;
        lock (_credLock) hasToken = !string.IsNullOrEmpty(_tokenCookie);
        if (!hasToken && !await ClassicLoginAsync().ConfigureAwait(false)) return null;

        var (bytes, unauthorized) = await RequestPackageSnapshotAsync(camera).ConfigureAwait(false);
        if (bytes != null) return bytes;
        // Expired session (token timeout, controller restart): one fresh login,
        // one retry. Other failures just return null — a login wouldn't help,
        // and every login is audit-logged on the controller.
        if (!unauthorized || !await ClassicLoginAsync().ConfigureAwait(false)) return null;
        return (await RequestPackageSnapshotAsync(camera).ConfigureAwait(false)).bytes;
    }

    /// <summary>
    /// A current JPEG of a camera's main lens (Integration API, API key). Bridges
    /// the wait for a stream's first keyframe: the controller often starts a
    /// fresh RTSP session just after a keyframe, so a tile sits a whole GOP
    /// (2 s at 15 fps) before it can paint. One attempt, no retry — callers
    /// only ask for tiles still dark after the panel-open burst, and a 429 here
    /// must not cost the stream allocations their limiter budget.
    /// </summary>
    public Task<byte[]?> FetchCameraSnapshotAsync(Camera camera)
        => RequestCameraSnapshotAsync(camera, TimeSpan.Zero, TimeSpan.FromSeconds(5));

    private readonly ControllerRequestPolicy.Pacer _alertImages = new(ControllerRequestPolicy.AlertImageInterval);

    /// <summary>
    /// The JPEG that goes with an alert: one request, in turn with those of
    /// other alerts, and null rather than late.
    /// </summary>
    public async Task<byte[]?> FetchAlertImageAsync(Camera camera)
    {
        TimeSpan? wait;
        lock (_alertImages) wait = _alertImages.Reserve(DateTime.UtcNow);
        if (wait == null)
        {
            Log.Line($"[Snapshot] too many alerts at once, none for {camera.Name}");
            return null;
        }
        return await RequestCameraSnapshotAsync(camera, wait.Value, ControllerRequestPolicy.AlertImageTimeout).ConfigureAwait(false);
    }

    /// <param name="wait">Before asking; counts towards <paramref name="limit"/>.</param>
    /// <param name="limit">For the whole download, not only until it begins.</param>
    private async Task<byte[]?> RequestCameraSnapshotAsync(Camera camera, TimeSpan wait, TimeSpan limit)
    {
        var url = MakeUrl($"proxy/protect/integration/v1/cameras/{PathSegment(camera.Id)}/snapshot");
        if (url == null) return null;
        try
        {
            using var cts = new CancellationTokenSource(limit);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, cts.Token).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("X-API-Key", ApiKeyHeader);
            req.Headers.TryAddWithoutValidation("Accept", "image/jpeg");
            using var resp = await _integration.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Line($"[Snapshot] camera snapshot HTTP {(int)resp.StatusCode} for {camera.Name}");
                return null;
            }
            var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            Log.Line($"[Snapshot] camera snapshot {bytes.Length} bytes for {camera.Name}");
            return bytes.Length > 0 ? bytes : null;
        }
        catch (Exception ex)
        {
            Log.Line($"[Snapshot] camera snapshot request failed: {ex.Message}");
            return null;
        }
    }

    private async Task<(byte[]? bytes, bool unauthorized)> RequestPackageSnapshotAsync(Camera camera)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // cache-buster: always a fresh capture
        var url = MakeUrl($"proxy/protect/api/cameras/{PathSegment(camera.Id)}/package-snapshot?ts={ts}");
        if (url == null) return (null, false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            AddClassicAuth(req);
            using var resp = await _classic.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Line($"[Snapshot] package-snapshot HTTP {(int)resp.StatusCode}");
                return (null, resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
            }
            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return (bytes.Length > 0 ? bytes : null, false);
        }
        catch (Exception ex)
        {
            Log.Line($"[Snapshot] package-snapshot request failed: {ex.Message}");
            return (null, false);
        }
    }

    /// <summary>
    /// Applies classic-API PTZ/zoom capability flags to the current camera list.
    /// Best-effort (PTZ simply stays unavailable on failure), but returns whether
    /// flags were actually applied so the caller only throttles real successes.
    /// </summary>
    private async Task<bool> EnrichPtzFlagsAsync(CancellationToken ct = default)
    {
        if (!await ClassicLoginAsync().ConfigureAwait(false)) return false;
        var url = MakeUrl("proxy/protect/api/cameras");
        if (url == null) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            AddClassicAuth(req);
            using var resp = await _classic.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Line($"[PTZ] enrichment fetch failed (HTTP {(int)resp.StatusCode})");
                return false;
            }
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var classic = ParseCameraList(body);
            if (classic.Count == 0) return false; // don't wipe known flags on a transient empty response

            var ptz = classic.Where(c => c.IsPtz).Select(c => c.Id).ToHashSet();
            var zoom = classic.Where(c => c.CanZoom).Select(c => c.Id).ToHashSet();
            foreach (var cam in _cameras)
            {
                cam.IsPtz = ptz.Contains(cam.Id);
                cam.CanZoom = zoom.Contains(cam.Id);
            }
            Raise(nameof(Cameras));
            Log.Line($"[PTZ] enrichment applied: {ptz.Count} PTZ, {zoom.Count} zoom-capable");
            return true;
        }
        catch (Exception ex)
        {
            Log.Line($"[PTZ] enrichment failed: {ex.Message}");
            return false;
        }
    }

    // MARK: - PTZ control (classic API — continuous velocity moves)

    private const double PtzVelocityScale = 1000.0;
    private readonly object _ptzLock = new();
    /// <summary>Per camera: what the user's held keys and buttons ask for.
    /// Always updated, even when a command can't be sent, so a held axis
    /// survives a failure. Absent means at rest.</summary>
    private readonly Dictionary<string, (double x, double y, double z)> _ptzDesired = new();
    /// <summary>Per camera: the velocity it last accepted. Absent means known at
    /// rest (never moved), null means unknown after a failed send — then the
    /// next command goes out even if it looks unchanged.</summary>
    private readonly Dictionary<string, (double x, double y, double z)?> _ptzLastSent = new();
    /// <summary>A failed command is retried once after this long, as its own
    /// entry in the chain (a lost release would otherwise leave the camera
    /// moving); a newer command that already delivered makes it a no-op.</summary>
    public static readonly TimeSpan PtzRetryDelay = TimeSpan.FromSeconds(1);
    /// <summary>Per camera with a retry scheduled: when it is due. One timer per
    /// camera, so a failing controller sees one extra request per burst, not
    /// one per key; every failure pushes the due time out, so the retry always
    /// comes a full delay after the latest failure (a stop failing late in a
    /// burst still gets its chance once the controller recovers).
    /// Monotonic milliseconds (<see cref="Environment.TickCount64"/>), so a
    /// wall-clock step can't stall a retry.</summary>
    private readonly Dictionary<string, long> _ptzRetryDue = new();
    private Task _ptzChain = Task.CompletedTask;
    private readonly PtzBurstTimer _ptzBurst = new();

    public void PtzSetAxes(string cameraId, double? pan = null, double? tilt = null, double? zoom = null)
    {
        // A quick tap should still produce meaningful travel: when an axis is
        // released early, postpone its stop until the minimum burst is up.
        var delay = _ptzBurst.Update(pan, tilt, zoom, DateTime.UtcNow);
        EnqueuePtz(cameraId, delay, isRetry: false, state =>
        {
            if (pan is { } p) state.x = p * PtzVelocityScale;
            if (tilt is { } t) state.y = t * PtzVelocityScale;
            if (zoom is { } z) state.z = z * PtzVelocityScale;
            return state;
        });
    }

    public void PtzStopAll(string cameraId)
    {
        _ptzBurst.Reset();
        EnqueuePtz(cameraId, TimeSpan.Zero, isRetry: false, _ => (0, 0, 0));
    }

    private void EnqueuePtz(string cameraId, TimeSpan delay, bool isRetry,
                            Func<(double x, double y, double z), (double x, double y, double z)> mutate)
    {
        lock (_ptzLock)
        {
            var previous = _ptzChain;
            _ptzChain = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                if (delay > TimeSpan.Zero) await Task.Delay(delay).ConfigureAwait(false);
                (double x, double y, double z) next;
                lock (_ptzLock)
                {
                    if (isRetry)
                    {
                        // A failure since this retry was armed moved its due time.
                        if (_ptzRetryDue.TryGetValue(cameraId, out var due) && due > Environment.TickCount64)
                        {
                            _ = RunPtzRetryTimerAsync(cameraId);
                            return;
                        }
                        _ptzRetryDue.Remove(cameraId);
                    }
                    next = mutate(_ptzDesired.GetValueOrDefault(cameraId));
                    _ptzDesired[cameraId] = next;
                    var known = _ptzLastSent.TryGetValue(cameraId, out var last) ? last : (0, 0, 0);
                    if (next == known) return;
                }
                var sent = await DeliverMoveAsync(cameraId, next).ConfigureAwait(false);
                var startTimer = false;
                lock (_ptzLock)
                {
                    _ptzLastSent[cameraId] = sent ? next : null;
                    // One retry, queued behind whatever comes next; it re-sends
                    // the camera's then-current intent only if that still isn't
                    // known to have arrived. A retry doesn't schedule another.
                    if (!sent && !isRetry)
                    {
                        startTimer = !_ptzRetryDue.ContainsKey(cameraId);
                        _ptzRetryDue[cameraId] = Environment.TickCount64 + (long)PtzRetryDelay.TotalMilliseconds;
                    }
                }
                if (startTimer) _ = RunPtzRetryTimerAsync(cameraId);
            });
        }
    }

    /// <summary>Waits until the camera's retry is due (it can move while
    /// waiting), then queues the retry entry.</summary>
    private async Task RunPtzRetryTimerAsync(string cameraId)
    {
        while (true)
        {
            long waitMs;
            lock (_ptzLock)
                waitMs = _ptzRetryDue.TryGetValue(cameraId, out var due) ? due - Environment.TickCount64 : 0;
            if (waitMs <= 0) break;
            await Task.Delay(TimeSpan.FromMilliseconds(waitMs)).ConfigureAwait(false);
        }
        EnqueuePtz(cameraId, TimeSpan.Zero, isRetry: true, state => state);
    }

    /// <summary>One attempt: log in if the session is gone, then send.</summary>
    private async Task<bool> DeliverMoveAsync(string cameraId, (double x, double y, double z) v)
    {
        if (!IsClassicLoggedIn && !await ClassicLoginAsync().ConfigureAwait(false))
        {
            ReportPtzLoginFailure();
            return false;
        }
        return await SendMoveAsync(cameraId, v).ConfigureAwait(false);
    }

    private void ReportPtzLoginFailure()
    {
        Log.Line("[PTZ] login failed — PTZ unavailable");
        RefreshCertificateChange();
        PtzErrorMessage = CertificateChange != null
            ? CertificateChangedMessage
            : "PTZ unavailable — check the username and password in Settings.";
    }

    /// <summary>
    /// Sends one continuous move; true when the controller accepted it. An
    /// expired session (401) logs in again and resends this move once, unless
    /// this already is that resend, so a held direction isn't lost until the input
    /// changes; a failed re-login shows the PTZ toast. A 403 is a missing PTZ
    /// permission, not an expired session: logging in again would only repeat
    /// (and audit-log) the login on every key press.
    /// </summary>
    private async Task<bool> SendMoveAsync(string cameraId, (double x, double y, double z) v, bool isResend = false)
    {
        var url = MakeUrl($"proxy/protect/api/cameras/{PathSegment(cameraId)}/move");
        if (url == null) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            AddClassicAuth(req);
            var payload = new { type = "continuous", payload = new { x = (int)v.x, y = (int)v.y, z = (int)v.z } };
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await _classic.SendAsync(req).ConfigureAwait(false);
            Log.Line($"[PTZ] sendMove HTTP {(int)resp.StatusCode}");
            if (resp.IsSuccessStatusCode) return true;
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                IsClassicLoggedIn = false;
                SetCreds(null, null);
                if (isResend) return false;
                if (await ClassicLoginAsync().ConfigureAwait(false))
                    return await SendMoveAsync(cameraId, v, isResend: true).ConfigureAwait(false);
                ReportPtzLoginFailure();
            }
            return false;
        }
        catch (Exception ex)
        {
            Log.Line($"[PTZ] sendMove failed: {ex.Message}");
            return false;
        }
    }

    // MARK: - Helpers

    /// <summary>
    /// Returns the rtsps:// URL with <c>?enableSrtp</c> stripped (the player handles
    /// SRTP via TLS); the session token is only valid on the rtsps endpoint.
    /// </summary>
    private static string ToPlayableUrl(string rtsps)
    {
        var q = rtsps.IndexOf("?enableSrtp", StringComparison.OrdinalIgnoreCase);
        if (q < 0) return rtsps;
        // Strip just that param; keep any others.
        var uri = new UriBuilder(rtsps);
        var kept = uri.Query.TrimStart('?').Split('&')
            .Where(p => !p.StartsWith("enableSrtp", StringComparison.OrdinalIgnoreCase));
        uri.Query = string.Join("&", kept);
        return uri.Uri.ToString();
    }

    private void ApplySuccess(IReadOnlyList<Camera> cameras)
    {
        Log.Line($"[API] applySuccess ({ControllerAddress?.Host ?? "no address"}): {cameras.Count} cameras");
        foreach (var cam in cameras) cam.SiteId = SiteId;
        Cameras = PreserveEnrichmentFlags(Cameras, cameras);
        // Before IsLoading, which says that the console has answered: whoever
        // acts on that must not find the error of the attempt before.
        ErrorMessage = null;
        IsLoading = false;
    }

    /// <summary>
    /// Carries classic-API enrichment (IsPtz/CanZoom) from the previous camera
    /// list onto a freshly fetched one. Integration API responses carry no
    /// featureFlags, so without this every fetch resets the flags to false —
    /// and the enrichment that restores them is throttled, so a panel reopen
    /// inside the throttle window would lose PTZ until the next enrichment.
    /// Flags are only ever carried forward (never cleared); the periodic
    /// enrichment remains the authority that can clear them.
    /// </summary>
    public static IReadOnlyList<Camera> PreserveEnrichmentFlags(
        IReadOnlyList<Camera> previous, IReadOnlyList<Camera> fresh)
    {
        if (previous.Count == 0) return fresh;
        var ptz = previous.Where(c => c.IsPtz).Select(c => c.Id).ToHashSet();
        var zoom = previous.Where(c => c.CanZoom).Select(c => c.Id).ToHashSet();
        if (ptz.Count == 0 && zoom.Count == 0) return fresh;
        foreach (var cam in fresh)
        {
            if (ptz.Contains(cam.Id)) cam.IsPtz = true;
            if (zoom.Contains(cam.Id)) cam.CanZoom = true;
        }
        return fresh;
    }

    private void ApplyError(Exception ex)
    {
        Log.Line($"[API] applyError ({ControllerAddress?.Host ?? "no address"}): {ex.Message}");
        RefreshCertificateChange();
        Ended(CertificateChange == null && ControllerErrors.IsTransient(ex) ? FetchOutcome.Unreachable : FetchOutcome.Rejected);
        // A catalog key the UI translates, not the (English-only) exception text.
        ErrorMessage = CertificateChange != null ? CertificateChangedMessage : ControllerErrors.Describe(ex);
        IsLoading = false;
    }

    private bool IsConfigured(out string? missing)
    {
        missing = ControllerAddress is null ? "No IP address configured. Open Settings."
            : string.IsNullOrEmpty(ApiKeyHeader) ? "No API key configured. Open Settings." : null;
        return missing == null;
    }

    public void Dispose()
    {
        _trust.Changed -= RefreshCertificateChange;
        _integration.Dispose();
        _classic.Dispose();
    }

    public sealed class ApiException : Exception
    {
        public int StatusCode { get; }
        /// <summary>The controller's reply; for the debug log, never the UI.</summary>
        public string Body { get; }
        public ApiException(int status, string body)
            : base($"HTTP {status} – {(body.Length > 200 ? body[..200] : body)}")
        {
            StatusCode = status;
            Body = body;
        }
    }

    /// <summary>A 2xx reply that isn't JSON (an HTML page); the body is for the debug log.</summary>
    public sealed class NotJsonException : Exception
    {
        public NotJsonException(string body)
            : base($"non-JSON reply – {(body.Length > 200 ? body[..200] : body)}") { }
    }
}
