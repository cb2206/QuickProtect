import Foundation

/// What a camera reports, most urgent first. Also the detection types a user
/// can choose alerts for; the raw values are stored in the preferences.
enum ActivityKind: String, CaseIterable, Comparable, Sendable {
    case ring, person, vehicle, animal, package, sound, motion

    private var urgency: Int { Self.allCases.firstIndex(of: self) ?? Self.allCases.count }

    static func < (lhs: Self, rhs: Self) -> Bool { lhs.urgency < rhs.urgency }

    /// The kind a controller's smart-detect object type belongs to. Coarser
    /// than the controller: nobody wants a switch of its own for a face.
    static func forObjectType(_ type: String) -> ActivityKind? {
        switch type {
        case "person", "face":          return .person
        case "vehicle", "licensePlate": return .vehicle
        case "animal":                  return .animal
        case "package":                 return .package
        default:                        return nil
        }
    }
}

extension ActivityKind {
    var symbolName: String {
        switch self {
        case .ring:    return "bell.fill"
        case .person:  return "person.fill"
        case .vehicle: return "car.fill"
        case .animal:  return "pawprint.fill"
        case .package: return "shippingbox.fill"
        case .sound:   return "waveform"
        case .motion:  return "figure.walk.motion"
        }
    }

    var label: String {
        switch self {
        case .ring:    return String(localized: "Doorbell ring")
        case .person:  return String(localized: "Person detected")
        case .vehicle: return String(localized: "Vehicle detected")
        case .animal:  return String(localized: "Animal detected")
        case .package: return String(localized: "Package detected")
        case .sound:   return String(localized: "Sound detected")
        case .motion:  return String(localized: "Motion detected")
        }
    }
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
    /// The feed announced the event with this message ("add").
    var isAnnouncement = false
    var startedAt: Date?
    var endedAt: Date?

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
                let start: Double?
                let end: Double?
                let smartDetectTypes: [String]?
            }
            let type: String?
            let item: Item
        }
        let decoded: Message
        do {
            decoded = try JSONDecoder().decode(Message.self, from: message)
        } catch {
            RTSPClient.log("[Events] ignored a message: \(error)")
            return nil
        }
        let item = decoded.item
        self.init(id: item.id, type: item.type, cameraID: item.device,
                  ended: item.end != nil, detected: item.smartDetectTypes ?? [])
        isAnnouncement = decoded.type == "add"
        startedAt = item.start.map { Date(timeIntervalSince1970: $0 / 1000) }
        endedAt = item.end.map { Date(timeIntervalSince1970: $0 / 1000) }
    }

    private var isSmartDetection: Bool {
        ["smartDetectZone", "smartDetectLine", "smartDetectLoiterZone"].contains(type)
    }

    /// Everything the event is known to have seen or heard. A smart detection
    /// is announced before it is classified, so this can be empty at first.
    var kinds: Set<ActivityKind> {
        switch type {
        case "ring":             return [.ring]
        case "motion":           return [.motion]
        case "smartAudioDetect": return [.sound]
        default:                 return isSmartDetection ? Set(detected.compactMap(ActivityKind.forObjectType)) : []
        }
    }

    /// The highlight this event asks for; nil for the many event types that
    /// aren't something happening in front of a camera. Something moved even
    /// if it isn't classified yet.
    var kind: ActivityKind? { kinds.min() ?? (isSmartDetection ? .motion : nil) }

    /// What the debug log tells apart: messages alike in this are noted once.
    var signature: String {
        "\(type ?? "no type") \(detected.sorted()) \(isAnnouncement ? "add" : "update")\(ended ? " ended" : "")"
    }

    /// This message on top of what earlier ones said about the same event.
    func merged(onto earlier: ProtectEvent) -> ProtectEvent {
        var result = earlier
        result.type = type ?? earlier.type
        result.cameraID = cameraID ?? earlier.cameraID
        result.ended = ended || earlier.ended
        result.detected += detected.filter { !earlier.detected.contains($0) }
        result.startedAt = startedAt ?? earlier.startedAt
        result.endedAt = endedAt ?? earlier.endedAt
        return result
    }
}

/// One camera event as far as it is known: what alerts are decided on.
struct CameraDetection: Equatable, Sendable {
    enum Phase: Sendable { case started, updated, ended }

    /// Generated by the controller and, like camera ids, unique across consoles.
    let eventID: String
    let cameraID: String
    /// Every classified type so far; empty while a smart detection has none.
    let kinds: Set<ActivityKind>
    let phase: Phase
    var startedAt: Date?
    /// It was already going on when the feed started: no news to alert about.
    var predatesFeed = false
}

/// A bounded set of ids that forgets the oldest once full.
struct RecentIDs {
    private let capacity: Int
    private var order: [String] = []
    private var members: Set<String> = []

    init(capacity: Int) { self.capacity = max(1, capacity) }

    func contains(_ id: String) -> Bool { members.contains(id) }

    /// Returns true when the id was not already present.
    @discardableResult
    mutating func insert(_ id: String) -> Bool {
        guard members.insert(id).inserted else { return false }
        order.append(id)
        if order.count > capacity { members.remove(order.removeFirst()) }
        return true
    }
}

/// Turns the event feed into "which cameras are active right now", and each
/// message into what is known about its event. Time is passed in, so the rules
/// are tested without waiting.
struct ActivityTracker {
    /// How long a highlight outlives its event; a passing car is over before
    /// anyone looks up.
    static let linger: TimeInterval = 5
    /// A ring is a moment, not a span: it ends as soon as it starts.
    static let ringLinger: TimeInterval = 20
    /// An event whose end never arrives (feed dropped) stops counting.
    static let maximumDuration: TimeInterval = 120
    /// An event first heard of through an update after it ended this long ago
    /// is old news (the controller still edits finished events).
    static let oldNews: TimeInterval = 30

    private struct Entry {
        var event: ProtectEvent
        var expires: Date
        var predatesFeed = false
    }

    /// When the feed was started. Reconnects don't move it: what begins while
    /// the connection is down is still news afterwards.
    var feedStart = Date.distantPast

    private var entries: [String: Entry] = [:]
    /// Ended events; the controller keeps sending updates for them, which must
    /// not bring them back once their entry is gone.
    private var finished = RecentIDs(capacity: 256)

    /// Nil when the message says nothing new about a camera.
    @discardableResult
    mutating func apply(_ event: ProtectEvent, now: Date) -> CameraDetection? {
        prune(now: now)
        let known = entries[event.id]
        if known == nil {
            guard !finished.contains(event.id) else { return nil }
            if event.ended {
                // An update for an event already forgotten has nothing left to end.
                guard event.type != nil, event.cameraID != nil else { return nil }
                if !event.isAnnouncement, let end = event.endedAt, now.timeIntervalSince(end) > Self.oldNews {
                    finished.insert(event.id)
                    return nil
                }
            }
        }
        var entry = known ?? Entry(event: event, expires: now.addingTimeInterval(Self.maximumDuration))
        if let known {
            entry.event = event.merged(onto: known.event)
        } else if !event.isAnnouncement, let start = event.startedAt {
            entry.predatesFeed = start < feedStart
        }
        if entry.event.type == "ring" {
            if known?.event.type != "ring" { entry.expires = now.addingTimeInterval(Self.ringLinger) }
        } else if event.ended {
            if known?.event.ended != true { entry.expires = now.addingTimeInterval(Self.linger) }
        } else if !entry.event.ended {
            // Still going on: any sign of life restarts the clock.
            entry.expires = now.addingTimeInterval(Self.maximumDuration)
        }
        entries[event.id] = entry
        // A ring has no span, so one without an end is over as well.
        if entry.event.ended || entry.event.type == "ring" { finished.insert(event.id) }

        guard let camera = entry.event.cameraID, entry.event.kind != nil else { return nil }
        let phase: CameraDetection.Phase = entry.event.ended ? .ended : (known == nil ? .started : .updated)
        return CameraDetection(eventID: event.id, cameraID: camera, kinds: entry.event.kinds,
                               phase: phase, startedAt: entry.event.startedAt, predatesFeed: entry.predatesFeed)
    }

    /// Active cameras with their most urgent reason.
    func active(now: Date) -> [String: ActivityKind] {
        var result: [String: ActivityKind] = [:]
        for entry in entries.values where entry.expires > now {
            guard let camera = entry.event.cameraID, let kind = entry.event.kind else { continue }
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

/// Listens to one console's event feed while something shows the grid or a
/// camera has alerts on, publishes the active cameras and hands on every
/// detection. Reconnects with backoff. A console that
/// doesn't offer the feed only costs a retry a minute: highlights are a bonus
/// and never surface an error.
@MainActor
final class ActivityFeed: ObservableObject {
    @Published private(set) var active: [String: ActivityKind] = [:]

    private var tracker = ActivityTracker()
    private var listener: Task<Void, Never>?
    private var expiry: Task<Void, Never>?
    /// The pause before the next connection attempt.
    private var retryWait: Task<Void, any Error>?
    /// Opens the console's event socket; nil while the site isn't configured.
    private let connect: @MainActor () -> URLSessionWebSocketTask?
    private let pingInterval: TimeInterval
    private let pongTimeout: TimeInterval
    private let retryDelay: (_ backoff: TimeInterval, _ sinceStart: TimeInterval) -> TimeInterval
    /// Every message about a camera event, merged with the earlier ones.
    var onDetection: ((CameraDetection) -> Void)?
    /// Message shapes already in the debug log (see `note`).
    private var notedSignatures: Set<String> = []

    /// Started on waking, a feed is usually ahead of the network; what happens
    /// until the next attempt goes unheard, so they stay close for a while.
    nonisolated static func retryDelay(backoff: TimeInterval, sinceStart: TimeInterval) -> TimeInterval {
        sinceStart < 300 ? min(backoff, 10) : backoff
    }

    init(pingInterval: TimeInterval = 30, pongTimeout: TimeInterval = 10,
         retryDelay: @escaping (TimeInterval, TimeInterval) -> TimeInterval = ActivityFeed.retryDelay,
         connect: @escaping @MainActor () -> URLSessionWebSocketTask?) {
        self.pingInterval = pingInterval
        self.pongTimeout = pongTimeout
        self.retryDelay = retryDelay
        self.connect = connect
    }

    var isRunning: Bool { listener != nil }

    func start(now: Date = Date()) {
        guard listener == nil else { return }
        tracker.feedStart = now
        listener = Task { [weak self] in
            var backoff = StreamRecoveryBackoff()
            while !Task.isCancelled {
                if await self?.listen() == true { backoff.recovered() }
                guard !Task.isCancelled, let delay = backoff.failed() else { return }
                await self?.waitToRetry(backoff: delay, startedAt: now)
            }
        }
    }

    private func waitToRetry(backoff: TimeInterval, startedAt: Date) async {
        let delay = retryDelay(backoff, Date().timeIntervalSince(startedAt))
        let wait = Task { try await Task.sleep(for: .seconds(delay)) }
        retryWait = wait
        _ = await wait.result  // a failure means it was cut short
        if retryWait == wait { retryWait = nil }
    }

    /// The console has just answered something else: no need to wait any longer.
    func retryNow() { retryWait?.cancel() }

    func stop() {
        listener?.cancel()
        listener = nil
        retryWait?.cancel()
        retryWait = nil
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
        let alive = PingResult()
        let pinger = Task { [pingInterval, pongTimeout] in
            await Self.keepAlive(socket, interval: pingInterval, timeout: pongTimeout, alive: alive)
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

    /// The feed is silent while nothing happens; pings keep it from idling out
    /// and notice a dead connection. After sleep or a network change the socket
    /// can be half-open: nothing fails, the pong just never comes. Cancelling
    /// it makes `receive` throw, and the feed reconnects.
    private nonisolated static func keepAlive(_ socket: URLSessionWebSocketTask, interval: TimeInterval,
                                              timeout: TimeInterval, alive: PingResult) async {
        while !Task.isCancelled {
            let answered = PingResult()
            do {
                try await Task.sleep(for: .seconds(interval))
                socket.sendPing { error in
                    guard error == nil else { return socket.cancel() }
                    answered.mark()
                    alive.mark()
                }
                try await Task.sleep(for: .seconds(timeout))
            } catch {
                return  // the connection ended
            }
            if !answered.isMarked {
                RTSPClient.log("[Events] no pong within \(timeout) s, reconnecting")
                socket.cancel()
                return
            }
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
        note(event, raw: data)
        apply(event)
    }

    func apply(_ event: ProtectEvent, now: Date = Date()) {
        let detection = tracker.apply(event, now: now)
        refresh(now: now)
        if let detection { onDetection?(detection) }
    }

    /// Some event types were never seen from real hardware, so the debug log
    /// keeps the first message of every shape in full.
    private func note(_ event: ProtectEvent, raw: Data) {
        guard RTSPClient.debugLoggingEnabled, notedSignatures.count < 200,
              notedSignatures.insert(event.signature).inserted else { return }
        let meaning = event.type != nil && event.kind == nil ? "not a camera detection" : "\(event.kinds.sorted().map(\.rawValue))"
        let text = String(data: raw, encoding: .utf8) ?? "\(raw.count) bytes"
        RTSPClient.log("[Events] first \(event.signature) (\(meaning)): \(text.prefix(1500))")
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
