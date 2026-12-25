import Foundation

/// Why a camera is highlighted, most urgent first.
enum ActivityKind: Int, Comparable, Sendable {
    case ring, person, vehicle, animal, package, motion

    static func < (lhs: Self, rhs: Self) -> Bool { lhs.rawValue < rhs.rawValue }
}

/// One message of the Integration API's event feed
/// (`/v1/subscribe/events`): `{"type": "add"|"update", "item": {…}}`. Updates
/// may carry only the fields that changed, so all but the id are optional.
struct ProtectEvent: Equatable, Sendable {
    let id: String
    var type: String?
    var cameraID: String?
    var ended = false
    var detected: [String] = []

    init(id: String, type: String? = nil, cameraID: String? = nil, ended: Bool = false, detected: [String] = []) {
        self.id = id
        self.type = type
        self.cameraID = cameraID
        self.ended = ended
        self.detected = detected
    }

    /// Nil for anything that isn't an event message.
    init?(message: Data) {
        struct Message: Decodable {
            struct Item: Decodable {
                let id: String
                let type: String?
                let device: String?
                let end: Double?
                let smartDetectTypes: [String]?
            }
            let item: Item
        }
        let item: Message.Item
        do {
            item = try JSONDecoder().decode(Message.self, from: message).item
        } catch {
            RTSPClient.log("[Events] ignored a message: \(error)")
            return nil
        }
        self.init(id: item.id, type: item.type, cameraID: item.device,
                  ended: item.end != nil, detected: item.smartDetectTypes ?? [])
    }

    /// The highlight this event asks for; nil for the many event types that
    /// aren't something happening in front of a camera.
    var kind: ActivityKind? {
        switch type {
        case "ring":
            return .ring
        case "motion":
            return .motion
        case "smartDetectZone", "smartDetectLine", "smartDetectLoiterZone":
            let known: [String: ActivityKind] = ["person": .person, "face": .person, "vehicle": .vehicle,
                                                 "licensePlate": .vehicle, "animal": .animal, "package": .package]
            return detected.compactMap { known[$0] }.min() ?? .motion
        default:
            return nil
        }
    }
}

/// Turns the event feed into "which cameras are active right now". Time is
/// passed in, so the rules are tested without waiting.
struct ActivityTracker {
    /// How long a highlight outlives its event; a passing car is over before
    /// anyone looks up.
    static let linger: TimeInterval = 5
    /// A ring is a moment, not a span: it ends as soon as it starts.
    static let ringLinger: TimeInterval = 20
    /// An event whose end never arrives (feed dropped) stops counting.
    static let maximumDuration: TimeInterval = 120

    private struct Entry {
        var cameraID: String?
        var kind: ActivityKind?
        var ended = false
        var expires: Date
    }

    private var entries: [String: Entry] = [:]

    mutating func apply(_ event: ProtectEvent, now: Date) {
        prune(now: now)
        // An update for an event already forgotten has nothing left to end.
        if entries[event.id] == nil, event.ended, event.type == nil || event.cameraID == nil { return }
        var entry = entries[event.id] ?? Entry(expires: now.addingTimeInterval(Self.maximumDuration))
        entry.cameraID = event.cameraID ?? entry.cameraID
        // A later, more specific detection wins; an update without a type keeps the kind.
        if let kind = event.kind { entry.kind = min(kind, entry.kind ?? kind) }
        if entry.kind == .ring {
            if entries[event.id] == nil { entry.expires = now.addingTimeInterval(Self.ringLinger) }
        } else if event.ended {
            if !entry.ended { entry.expires = now.addingTimeInterval(Self.linger) }
        } else if !entry.ended {
            // Still going on: any sign of life restarts the clock.
            entry.expires = now.addingTimeInterval(Self.maximumDuration)
        }
        entry.ended = entry.ended || event.ended
        entries[event.id] = entry
    }

    /// Active cameras with their most urgent reason.
    func active(now: Date) -> [String: ActivityKind] {
        var result: [String: ActivityKind] = [:]
        for entry in entries.values where entry.expires > now {
            guard let camera = entry.cameraID, let kind = entry.kind else { continue }
            result[camera] = min(kind, result[camera] ?? kind)
        }
        return result
    }

    /// When `active` next changes by itself.
    func nextExpiry(now: Date) -> Date? {
        entries.values.map(\.expires).filter { $0 > now }.min()
    }

    mutating func prune(now: Date) {
        entries = entries.filter { $0.value.expires > now }
    }

    mutating func removeAll() { entries.removeAll() }
}

/// Listens to one console's event feed while something shows the grid, and
/// publishes the active cameras. Reconnects with backoff. A console that
/// doesn't offer the feed only costs a retry a minute: highlights are a bonus
/// and never surface an error.
@MainActor
final class ActivityFeed: ObservableObject {
    @Published private(set) var active: [String: ActivityKind] = [:]

    private var tracker = ActivityTracker()
    private var listener: Task<Void, Never>?
    private var expiry: Task<Void, Never>?
    /// Opens the console's event socket; nil while the site isn't configured.
    private let connect: @MainActor () -> URLSessionWebSocketTask?

    init(connect: @escaping @MainActor () -> URLSessionWebSocketTask?) {
        self.connect = connect
    }

    var isRunning: Bool { listener != nil }

    func start() {
        guard listener == nil else { return }
        listener = Task { [weak self] in
            var backoff = StreamRecoveryBackoff()
            while !Task.isCancelled {
                if await self?.listen() == true { backoff.recovered() }
                guard !Task.isCancelled, let delay = backoff.failed() else { return }
                do {
                    try await Task.sleep(for: .seconds(delay))
                } catch {
                    return  // cancelled by stop()
                }
            }
        }
    }

    func stop() {
        listener?.cancel()
        listener = nil
        expiry?.cancel()
        expiry = nil
        tracker.removeAll()
        if !active.isEmpty { active = [:] }
    }

    /// One connection, until it drops. True when it delivered anything (or
    /// answered a ping), so the next attempt starts from the short delay.
    private func listen() async -> Bool {
        guard let socket = connect() else { return false }
        socket.resume()
        // The feed is silent while nothing happens; pings notice a dead
        // connection and keep it from idling out.
        let alive = PingResult()
        let pinger = Task {
            while !Task.isCancelled {
                do { try await Task.sleep(for: .seconds(30)) } catch { return }
                socket.sendPing { error in
                    if error == nil { alive.mark() } else { socket.cancel(with: .goingAway, reason: nil) }
                }
            }
        }
        defer {
            pinger.cancel()
            socket.cancel(with: .goingAway, reason: nil)
        }
        return await withTaskCancellationHandler {
            var delivered = false
            while !Task.isCancelled {
                do {
                    let message = try await socket.receive()
                    delivered = true
                    guard !Task.isCancelled else { break }
                    handle(message)
                } catch {
                    if !Task.isCancelled { RTSPClient.log("[Events] feed closed: \(error.localizedDescription)") }
                    break
                }
            }
            return delivered || alive.isMarked
        } onCancel: {
            socket.cancel(with: .goingAway, reason: nil)
        }
    }

    private func handle(_ message: URLSessionWebSocketTask.Message) {
        let data: Data
        switch message {
        case .data(let raw): data = raw
        case .string(let text): data = Data(text.utf8)
        @unknown default: return
        }
        guard let event = ProtectEvent(message: data) else { return }
        apply(event)
    }

    func apply(_ event: ProtectEvent, now: Date = Date()) {
        tracker.apply(event, now: now)
        refresh(now: now)
    }

    private func refresh(now: Date) {
        tracker.prune(now: now)
        let current = tracker.active(now: now)
        if current != active { active = current }
        expiry?.cancel()
        expiry = nil
        guard let next = tracker.nextExpiry(now: now) else { return }
        expiry = Task { [weak self] in
            do {
                try await Task.sleep(for: .seconds(max(0.05, next.timeIntervalSince(now) + 0.05)))
            } catch {
                return  // replaced by a newer event or stopped
            }
            self?.refresh(now: Date())
        }
    }
}

/// Set from the socket's delegate queue, read on the main actor.
private final class PingResult: @unchecked Sendable {
    private let lock = NSLock()
    private var marked = false
    func mark() { lock.lock(); marked = true; lock.unlock() }
    var isMarked: Bool { lock.lock(); defer { lock.unlock() }; return marked }
}
