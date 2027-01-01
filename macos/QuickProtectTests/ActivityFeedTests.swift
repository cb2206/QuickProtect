import Network
import XCTest

/// `ActivityFeed` against a local WebSocket server.
@MainActor
final class ActivityFeedTests: XCTestCase {

    private var server: SocketServer!
    private var feed: ActivityFeed!
    private var sockets: [URLSessionWebSocketTask] = []

    override func tearDown() async throws {
        feed?.stop()
        server?.stop()
    }

    private func startFeed(answersPings: Bool, pongTimeout: TimeInterval) async throws {
        server = try SocketServer(answersPings: answersPings)
        let port = try await server.start()
        let url = try XCTUnwrap(URL(string: "ws://127.0.0.1:\(port)"))
        feed = ActivityFeed(pingInterval: 0.1, pongTimeout: pongTimeout, retryDelay: { _, _ in 0.05 }) { [unowned self] in
            let socket = URLSession.shared.webSocketTask(with: url)
            self.sockets.append(socket)
            return socket
        }
        feed.start()
    }

    private func firstSocket(reaches state: URLSessionTask.State, within seconds: Double) async throws -> Bool {
        for _ in 0..<Int(seconds * 50) {
            if sockets.first?.state == state { return true }
            try await Task.sleep(for: .milliseconds(20))
        }
        return false
    }

    /// Half-open: the connection looks fine, but nothing ever comes back.
    func testAMissingPongEndsTheConnection() async throws {
        try await startFeed(answersPings: false, pongTimeout: 0.3)
        let closed = try await firstSocket(reaches: .completed, within: 5)
        XCTAssertTrue(closed)
        for _ in 0..<250 where sockets.count < 2 { try await Task.sleep(for: .milliseconds(20)) }
        XCTAssertGreaterThanOrEqual(sockets.count, 2, "it reconnects by itself")
    }

    func testRetriesStayCloseForAWhileAndCanBeBroughtForward() async throws {
        XCTAssertEqual(ActivityFeed.retryDelay(backoff: 5, sinceStart: 0), 5)
        XCTAssertEqual(ActivityFeed.retryDelay(backoff: 60, sinceStart: 100), 10)
        XCTAssertEqual(ActivityFeed.retryDelay(backoff: 60, sinceStart: 301), 60)

        var attempts = 0
        feed = ActivityFeed(retryDelay: { _, _ in 600 }) { attempts += 1; return nil }
        feed.start()
        for _ in 0..<100 where attempts < 1 { try await Task.sleep(for: .milliseconds(10)) }
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(attempts, 1)
        feed.retryNow()
        for _ in 0..<100 where attempts < 2 { try await Task.sleep(for: .milliseconds(10)) }
        XCTAssertEqual(attempts, 2)
    }

    func testAnAnsweredPingKeepsItOpenAndStopClosesIt() async throws {
        // Room for a busy machine, and still longer than an unanswered ping gets.
        try await startFeed(answersPings: true, pongTimeout: 1.5)
        let closed = try await firstSocket(reaches: .completed, within: 2.5)
        XCTAssertFalse(closed)
        XCTAssertEqual(sockets.count, 1)
        feed.stop()
        let stopped = try await firstSocket(reaches: .completed, within: 5)
        XCTAssertTrue(stopped, "a stopped feed leaves no socket behind")
    }

    /// Sleep stops the feed. What the console reports afterwards about the time
    /// in between is no news; what begins from then on is.
    func testEventsFromWhileItWasStoppedAreMarked() {
        feed = ActivityFeed { nil }
        var seen: [String: Bool] = [:]
        feed.onDetection = { seen[$0.eventID] = $0.predatesFeed }
        let now = Date()
        func hear(_ id: String, began: TimeInterval) {
            var event = ProtectEvent(id: id, type: "smartDetectZone", cameraID: "cam", detected: ["person"])
            event.startedAt = now.addingTimeInterval(began)
            feed.apply(event)
        }
        feed.start(now: now.addingTimeInterval(-100))
        hear("awake", began: -90)
        feed.stop()
        feed.start(now: now.addingTimeInterval(-10))
        hear("asleep", began: -50)
        hear("awake again", began: -5)
        XCTAssertEqual(seen, ["awake": false, "asleep": true, "awake again": false])
    }

    func testEveryMessageAboutAnEventIsHandedOnWithWhatIsKnown() {
        feed = ActivityFeed { nil }
        var seen: [CameraDetection] = []
        feed.onDetection = { seen.append($0) }
        feed.apply(ProtectEvent(id: "e", type: "smartDetectZone", cameraID: "cam"))
        feed.apply(ProtectEvent(id: "e", detected: ["person"]))
        feed.apply(ProtectEvent(id: "e", ended: true, detected: ["face", "vehicle"]))
        feed.apply(ProtectEvent(id: "b", type: "sensorBatteryLow", cameraID: "sensor"))
        XCTAssertEqual(seen, [
            CameraDetection(eventID: "e", cameraID: "cam", kinds: [], phase: .started),
            CameraDetection(eventID: "e", cameraID: "cam", kinds: [.person], phase: .updated),
            CameraDetection(eventID: "e", cameraID: "cam", kinds: [.person, .vehicle], phase: .ended)
        ])
    }
}

/// Accepts WebSocket connections and keeps them open. Connections are touched
/// on `queue` only.
private final class SocketServer: @unchecked Sendable {
    private let listener: NWListener
    private let queue = DispatchQueue(label: "SocketServer")
    private var connections: [NWConnection] = []

    init(answersPings: Bool) throws {
        let parameters = NWParameters.tcp
        let options = NWProtocolWebSocket.Options()
        options.autoReplyPing = answersPings
        parameters.defaultProtocolStack.applicationProtocols.insert(options, at: 0)
        parameters.requiredInterfaceType = .loopback
        listener = try NWListener(using: parameters)
    }

    func start() async throws -> UInt16 {
        listener.newConnectionHandler = { [weak self] connection in
            guard let self else { return }
            self.connections.append(connection)
            connection.start(queue: self.queue)
            self.drain(connection)
        }
        return try await withCheckedThrowingContinuation { continuation in
            listener.stateUpdateHandler = { [weak self] state in
                switch state {
                case .ready:
                    self?.listener.stateUpdateHandler = nil
                    continuation.resume(returning: self?.listener.port?.rawValue ?? 0)
                case .failed(let error):
                    self?.listener.stateUpdateHandler = nil
                    continuation.resume(throwing: error)
                default:
                    break
                }
            }
            listener.start(queue: queue)
        }
    }

    /// Control frames are only processed while something reads.
    private func drain(_ connection: NWConnection) {
        connection.receiveMessage { [weak self] _, _, _, error in
            if error == nil { self?.drain(connection) }
        }
    }

    func stop() {
        queue.async { [self] in
            listener.cancel()
            connections.forEach { $0.cancel() }
        }
    }
}
