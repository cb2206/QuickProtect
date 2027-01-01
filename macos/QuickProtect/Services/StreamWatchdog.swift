import Foundation

/// Decides when a connected stream counts as dead although its socket is open:
/// the server went silent, the network dropped without a reset, or the
/// controller stopped passing on the camera's video.
///
/// Only progress towards a picture feeds it: handshake replies, then video
/// packets. Audio and RTCP don't count, because a controller that lost a
/// camera's video may go on sending its sound, and the frozen frame would look
/// live for as long as it does. (Counting any byte was the gap in the first
/// version of this.) Pure value type; time is passed in.
struct StreamWatchdog {
    /// Even the slowest substream (the 2 fps package lens) sends several video
    /// packets a second, so this much silence is never just a quiet scene.
    static let limit: Duration = .seconds(15)

    let limit: Duration
    private var lastProgress: ContinuousClock.Instant

    init(limit: Duration = Self.limit, now: ContinuousClock.Instant = .now) {
        self.limit = limit
        lastProgress = now
    }

    mutating func sawProgress(at now: ContinuousClock.Instant = .now) { lastProgress = now }

    func isExpired(at now: ContinuousClock.Instant = .now) -> Bool { now - lastProgress > limit }
}
