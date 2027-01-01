import Foundation

/// The pending fresh-URL attempt of one grid stream: at most one at a time,
/// cancellable, and paced by `StreamRecoveryBackoff`. Each tile has one for its
/// main stream and one for its package lens.
@MainActor
final class StreamRetry {
    private var backoff = StreamRecoveryBackoff()
    private var task: Task<Void, Never>?
    /// When the picture appeared; nil while there is none.
    private var playingSince: ContinuousClock.Instant?
    private let sleep: @Sendable (TimeInterval) async throws -> Void

    /// `sleep` is replaced by tests.
    init(sleep: @escaping @Sendable (TimeInterval) async throws -> Void = { try await Task.sleep(for: .seconds($0)) }) {
        self.sleep = sleep
    }

    var isPending: Bool { task != nil }

    /// The stream failed: runs `attempt` once the backoff has passed, plus
    /// `stagger`. Returns the backoff's share of the wait, or nil when an
    /// attempt is already pending, which then stays as it is.
    @discardableResult
    func schedule(stagger: TimeInterval = 0, now: ContinuousClock.Instant = .now,
                  attempt: @escaping @MainActor () -> Void) -> TimeInterval? {
        guard task == nil else { return nil }
        let played = playingSince.map { now - $0 }
        playingSince = nil
        guard let delay = backoff.failed(afterPlaying: played) else { return nil }
        let sleep = self.sleep
        task = Task { [weak self] in
            do {
                try await sleep(delay + stagger)
            } catch {
                return  // cancelled: the tile is gone, or something else took over
            }
            // A sleep that had already ended can't throw any more.
            guard !Task.isCancelled else { return }
            self?.task = nil
            attempt()
        }
        return delay
    }

    /// The picture is there.
    func playing(at now: ContinuousClock.Instant = .now) {
        cancel()
        if playingSince == nil { playingSince = now }
    }

    /// Drops the pending attempt but keeps the place in the schedule.
    func cancel() {
        task?.cancel()
        task = nil
    }

    /// Drops the pending attempt and starts the schedule over: the user asked,
    /// or the surroundings changed.
    func reset() {
        cancel()
        playingSince = nil
        backoff.recovered()
    }
}
