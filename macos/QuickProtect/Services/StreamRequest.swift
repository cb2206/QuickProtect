import Foundation

/// The stream request a grid tile has in flight: at most one counts at a time.
///
/// Called off is not failed: a cancelled request reports nothing, so it can't
/// show an error, schedule a retry for a tile that is gone, or be taken for the
/// end of the request that replaced it.
@MainActor
final class StreamRequest {
    private var task: Task<Void, Never>?
    private var newest = 0

    var isRunning: Bool { task != nil }

    /// Asks after `delay` and reports the reply; by then the request is over.
    /// `reportsCancelled` is for a caller that has to settle a reply either way
    /// and looks at `Task.isCancelled` itself.
    func start<Reply>(after delay: Duration = .zero, reportsCancelled: Bool = false,
                      ask: @escaping @MainActor () async -> Reply?,
                      report: @escaping @MainActor (Reply?) -> Void) {
        cancel()
        newest += 1
        let id = newest
        task = Task {
            if delay > .zero {
                do {
                    try await Task.sleep(for: delay)
                } catch {
                    return  // cancelled before anything was asked
                }
            }
            guard reportsCancelled || !Task.isCancelled else { return }
            let reply = await ask()
            guard reportsCancelled || !Task.isCancelled else { return }
            if id == newest { task = nil }
            report(reply)
        }
    }

    func cancel() {
        task?.cancel()
        letGo()
    }

    /// Lets the request run on and report, but no longer counts it. For one that
    /// may already have allocated a stream: its reply says what to give back.
    func letGo() {
        newest += 1
        task = nil
    }
}
