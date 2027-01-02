namespace QuickProtect.Core.Services;

/// <summary>
/// Pure request-policy decisions for talking to the Protect controller, whose
/// rate limiter allows 10 requests per second. Kept free of HttpClient and
/// service state so the rules are unit-testable in isolation (port of the
/// macOS <c>ControllerRequestPolicy</c>).
/// </summary>
public static class ControllerRequestPolicy
{
    /// <summary>
    /// Minimum interval between automatic camera-list fetches. Reopening the
    /// panel within this window reuses the current list instead of hitting the
    /// controller again; user-initiated refreshes bypass it.
    /// </summary>
    public static readonly TimeSpan FetchInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Minimum interval between PTZ-flag enrichments. Enrichment costs two
    /// extra requests per fetch — one of them a login the controller also
    /// audit-logs — and PTZ capabilities rarely change.
    /// </summary>
    public static readonly TimeSpan PtzEnrichInterval = TimeSpan.FromMinutes(5);

    /// <summary>An alert waits this long for its still image, its turn included, and then goes out without.</summary>
    public static readonly TimeSpan AlertImageTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Keeps a burst of alerts at 4 requests per second, leaving the rest of the
    /// limiter's budget to streams and the camera list.
    /// </summary>
    public static readonly TimeSpan AlertImageInterval = TimeSpan.FromSeconds(0.25);

    /// <summary>Hands out request times at least <paramref name="interval"/> apart. Not thread-safe.</summary>
    public sealed class Pacer(TimeSpan interval)
    {
        private DateTime _nextFree = DateTime.MinValue;

        /// <summary>
        /// How long to wait for the reserved turn; null, reserving nothing, when
        /// that would be longer than <see cref="AlertImageTimeout"/>.
        /// </summary>
        public TimeSpan? Reserve(DateTime now)
        {
            var wait = _nextFree > now ? _nextFree - now : TimeSpan.Zero;
            if (wait >= AlertImageTimeout) return null;
            _nextFree = now + wait + interval;
            return wait;
        }
    }

    /// <summary>
    /// Whether an automatic fetch may be skipped because the last successful
    /// one is fresher than <paramref name="interval"/>.
    /// </summary>
    public static bool ShouldSkipFetch(DateTime? lastSuccess, DateTime now, TimeSpan? interval = null)
        => lastSuccess is { } last && now - last < (interval ?? FetchInterval);

    /// <summary>When and with which credentials PTZ flags were last enriched.</summary>
    public sealed record PtzEnrichRecord(DateTime At, string Username, string Password);

    /// <summary>
    /// Whether PTZ enrichment may be skipped: same credentials as last time and
    /// enriched recently. Credential changes always re-enrich so the Settings
    /// PTZ status reflects what the user just typed.
    /// </summary>
    public static bool ShouldSkipPtzEnrich(PtzEnrichRecord? last, string username, string password,
                                           DateTime now, TimeSpan? interval = null)
        => last is { } l && l.Username == username && l.Password == password
           && now - l.At < (interval ?? PtzEnrichInterval);

    /// <summary>
    /// Whether a failed stream-creation POST should abort the quality-fallback
    /// ladder instead of trying the next tier. On 429 or a server error the
    /// tier isn't the problem — retrying other tiers just multiplies requests
    /// against the limiter (up to 3× per camera).
    /// </summary>
    public static bool AbortsQualityLadder(int httpStatus)
        => httpStatus == 429 || httpStatus >= 500;
}
