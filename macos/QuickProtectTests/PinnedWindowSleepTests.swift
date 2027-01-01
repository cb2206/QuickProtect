import AppKit
import Network
import XCTest

/// Floating windows across sleep and wake: the stream is given back to the
/// controller before, a new one is asked for after, and the window stays put.
/// The controller is a stub; the stream URL leads to a local port that accepts
/// the connection and then says nothing, so the client just keeps waiting.
@MainActor
final class PinnedWindowSleepTests: XCTestCase {

    private final class InMemorySecretStore: SecretStoring {
        var values: [String: String] = [:]
        func get(_ account: String) -> String? { values[account] }
        func set(_ value: String, account: String) -> Bool { values[account] = value; return true }
        func remove(_ account: String) -> Bool { values.removeValue(forKey: account) != nil }
    }

    private var suiteName: String!
    private var pinSuite: String!
    private var defaults: UserDefaults!
    private var settings: AppSettings!
    private var listener: NWListener!

    // No super calls: see AppSettingsTests.
    override func setUp() async throws {
        ConsoleStub.reset()
        try await MainActor.run {
            suiteName = "com.cb.quickprotect.tests.\(UUID().uuidString)"
            pinSuite = "com.cb.quickprotect.pins.\(UUID().uuidString)"
            defaults = try XCTUnwrap(UserDefaults(suiteName: suiteName))
            settings = AppSettings(defaults: defaults, secrets: InMemorySecretStore())
            let parameters = NWParameters.tcp
            parameters.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
            listener = try NWListener(using: parameters)
            listener.newConnectionHandler = { $0.start(queue: .global()) }
            listener.start(queue: .global())
        }
    }

    override func tearDown() async throws {
        ConsoleStub.reset()
        await MainActor.run {
            listener.cancel()
            defaults.removePersistentDomain(forName: suiteName)
            UserDefaults().removePersistentDomain(forName: pinSuite)
        }
    }

    private func wait(_ what: String, until condition: () -> Bool) async throws {
        for _ in 0..<300 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTFail("timed out: \(what)")
    }

    /// A pinned window restored at `frame`, with its stream asked for.
    private func makeStreamingWindow(frame: NSRect) async throws -> (ProtectHub, PinnedWindowManager, PinnedPanel) {
        try await wait("local port") { (listener.port?.rawValue ?? 0) != 0 }
        ConsoleStub.streamPort = listener.port?.rawValue ?? 0

        let site = settings.sites[0]
        site.ipAddress = "10.0.0.1"
        site.apiKey = "k"
        settings.setPinned("cam1", frame: frame)
        let pins = CertificateTrust.Store(defaults: try XCTUnwrap(UserDefaults(suiteName: pinSuite)))
        let hub = ProtectHub(settings: settings) {
            ProtectService(settings: $0, siteID: $0.id, urlProtocolClasses: [ConsoleStub.self], certificateStore: pins)
        }
        let before = Set(NSApplication.shared.windows.map(ObjectIdentifier.init))
        let manager = PinnedWindowManager(hub: hub, settings: settings)
        await hub.fetchCameras(forced: true)
        try await wait("stream") { ConsoleStub.streamCalls == ["POST"] }
        // Past the hop from the answer to the window, which then owns the stream.
        try await Task.sleep(for: .milliseconds(200))
        let panel = try XCTUnwrap(NSApplication.shared.windows
            .first { $0 is PinnedPanel && !before.contains(ObjectIdentifier($0)) } as? PinnedPanel)
        return (hub, manager, panel)
    }

    private func frame(width: CGFloat, height: CGFloat) throws -> NSRect {
        let area = try XCTUnwrap(NSScreen.main ?? NSScreen.screens.first).visibleFrame
        return NSRect(x: area.minX + 40, y: area.minY + 40, width: width, height: height)
    }

    func testStreamEndsBeforeSleepAndComesBackAfterwards() async throws {
        let saved = try frame(width: 640, height: 360)
        let (hub, manager, panel) = try await makeStreamingWindow(frame: saved)
        defer { manager.closeAll() }
        XCTAssertEqual(panel.frame, saved)
        // The user resized the window since.
        let resized = NSRect(x: saved.minX + 30, y: saved.minY + 20, width: 480, height: 270)
        panel.setFrame(resized, display: false)

        manager.suspendForSleep()
        try await wait("release") { ConsoleStub.streamCalls == ["POST", "DELETE"] }
        XCTAssertTrue(panel.isVisible)

        manager.resumeAfterSleep()
        try await wait("new stream") { ConsoleStub.streamCalls == ["POST", "DELETE", "POST"] }
        try await Task.sleep(for: .milliseconds(200))

        // The console is reported reachable a little later: already streaming.
        manager.resumeAfterSleep(siteID: settings.sites[0].id)
        try await Task.sleep(for: .milliseconds(200))
        XCTAssertEqual(ConsoleStub.streamCalls, ["POST", "DELETE", "POST"])

        XCTAssertTrue(panel.isVisible)
        XCTAssertEqual(panel.frame, resized)
        XCTAssertEqual(settings.pinnedCameras(), [PinnedCameraState(cameraId: "cam1", frame: resized)])
        withExtendedLifetime(hub) {}
    }

    /// An alert's window for a camera that isn't pinned.
    func testAnAlertsWindowGivesItsStreamBack() async throws {
        try await wait("local port") { (listener.port?.rawValue ?? 0) != 0 }
        ConsoleStub.streamPort = listener.port?.rawValue ?? 0
        let site = settings.sites[0]
        site.ipAddress = "10.0.0.1"
        site.apiKey = "k"
        let pins = CertificateTrust.Store(defaults: try XCTUnwrap(UserDefaults(suiteName: pinSuite)))
        let service = ProtectService(settings: site, siteID: site.id, urlProtocolClasses: [ConsoleStub.self],
                                     certificateStore: pins)
        let camera = try JSONDecoder().decode(
            Camera.self, from: Data(#"{"id":"cam1","name":"Front Door","state":"CONNECTED"}"#.utf8))
        let alert = CameraAlert(eventID: "e", camera: camera, kind: .person, startedAt: Date())
        let manager = LiveAlertManager(settings: settings)
        defer { manager.closeAll() }

        manager.show(alert, service: service)
        try await wait("stream") { ConsoleStub.streamCalls == ["POST"] }
        try await Task.sleep(for: .milliseconds(200))
        manager.close("cam1")
        try await wait("release") { ConsoleStub.streamCalls == ["POST", "DELETE"] }

        // Closed while the console is still answering.
        ConsoleStub.answerDelay = 0.3
        manager.show(alert, service: service)
        try await wait("second stream") { ConsoleStub.streamCalls == ["POST", "DELETE", "POST"] }
        manager.close("cam1")
        try await wait("second release") { ConsoleStub.streamCalls == ["POST", "DELETE", "POST", "DELETE"] }
    }
}

// MARK: - Stub console

/// Answers the camera list with one camera and every stream request with a URL
/// on `streamPort`, and records the stream requests.
private final class ConsoleStub: URLProtocol {
    private static let lock = NSLock()
    nonisolated(unsafe) private static var _streamPort: UInt16 = 0   // guarded by `lock`
    nonisolated(unsafe) private static var _streamCalls: [String] = []

    static var streamPort: UInt16 {
        get { lock.lock(); defer { lock.unlock() }; return _streamPort }
        set { lock.lock(); _streamPort = newValue; lock.unlock() }
    }

    /// Methods of the stream requests so far: POST asks for one, DELETE ends it.
    static var streamCalls: [String] {
        lock.lock(); defer { lock.unlock() }; return _streamCalls
    }

    /// How long a stream request waits for its answer.
    nonisolated(unsafe) private static var _answerDelay: TimeInterval = 0
    static var answerDelay: TimeInterval {
        get { lock.lock(); defer { lock.unlock() }; return _answerDelay }
        set { lock.lock(); _answerDelay = newValue; lock.unlock() }
    }

    static func reset() {
        lock.lock(); _streamPort = 0; _streamCalls = []; _answerDelay = 0; lock.unlock()
    }

    override static func canInit(with request: URLRequest) -> Bool { true }
    override static func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        guard let url = request.url else {
            client?.urlProtocol(self, didFailWithError: URLError(.badURL))
            return
        }
        var (status, body) = (404, "")
        if url.path.hasSuffix("/rtsps-stream") {
            Self.lock.lock()
            Self._streamCalls.append(request.httpMethod ?? "")
            let port = Self._streamPort
            Self.lock.unlock()
            Thread.sleep(forTimeInterval: Self.answerDelay)
            let stream = "rtsps://127.0.0.1:\(port)/stream"
            (status, body) = (200, #"{"high":"\#(stream)","medium":"\#(stream)","low":"\#(stream)"}"#)
        } else if url.path.hasSuffix("/integration/v1/cameras") {
            (status, body) = (200, #"{"data":[{"id":"cam1","name":"Front Door","state":"CONNECTED"}]}"#)
        }
        guard let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1",
                                             headerFields: ["Content-Type": "application/json"]) else {
            client?.urlProtocol(self, didFailWithError: URLError(.badServerResponse))
            return
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}
