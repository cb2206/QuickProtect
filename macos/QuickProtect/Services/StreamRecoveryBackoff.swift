import Foundation

/// Paces the recovery of a grid tile or pinned window from a stream that stopped working — the
/// URL POST failed, or the client lost its session (connection failure, an
/// RTSP 404 because another client deleted the allocation, a receive error).
///
/// Each failure waits longer before the next fresh-URL attempt: 5 s, doubling
/// to a 60 s cap, back to 5 s once a frame paints. Mirrors the .NET
/// `VideoStreamCoordinator` re-allocation pacing. Pure value type so the
/// schedule is unit-tested without a controller or a window.
struct StreamRecoveryBackoff: Equatable, Sendable {
    static let initialDelay: TimeInterval = 5
    static let maximumDelay: TimeInterval = 60
    /// How long a stream must have played before its loss counts as new. A
    /// camera that shows a picture and dies again every few seconds would
    /// otherwise be asked for at the shortest interval forever.
    static let stablePlayTime: Duration = .seconds(30)

    /// The wait the next failure will get.
    private(set) var nextDelay: TimeInterval = initialDelay
    /// Set by `stop()`; no attempt is scheduled after that.
    private(set) var isStopped = false

    /// Records a failure. Returns how long to wait before the next attempt, or
    /// `nil` once stopped.
    mutating func failed() -> TimeInterval? {
        guard !isStopped else { return nil }
        let delay = nextDelay
        nextDelay = min(nextDelay * 2, Self.maximumDelay)
        return delay
    }

    /// Like `failed()`, for a stream that had played for `time` before (nil if
    /// it never did).
    mutating func failed(afterPlaying time: Duration?) -> TimeInterval? {
        if let time, time >= Self.stablePlayTime { recovered() }
        return failed()
    }

    /// The stream is playing again: the next failure starts from the initial delay.
    mutating func recovered() {
        nextDelay = Self.initialDelay
    }

    /// The window is going away: no further attempts.
    mutating func stop() {
        isStopped = true
    }
}
