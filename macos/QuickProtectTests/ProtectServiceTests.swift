import Combine
import XCTest

/// Exercises `ProtectService` against a stubbed controller: a `URLProtocol`
/// answers every request in-process, so the tests cover URL construction,
/// headers, JSON handling, the 429 retry, the quality-fallback ladder and
/// stream release without a network, a Keychain or `AppSettings`.
@MainActor
final class ProtectServiceTests: XCTestCase {

    private final class Credentials: ProtectCredentialSource {
        var ipAddress = "192.168.1.10"
        var apiKey = "test-api-key"
        var username = ""
        var password = ""
    }

    private var credentials: Credentials!
    private var service: ProtectService!

    // No super calls: XCTest's async setUp/tearDown defaults are empty, and
    // Swift 6.1 (CI's Xcode 16.4) rejects sending the non-Sendable test case
    // to them from a main-actor class.
    override func setUp() async throws {
        StubController.reset()
        await MainActor.run {
            credentials = Credentials()
            service = ProtectService(settings: credentials, urlProtocolClasses: [StubController.self])
        }
    }

    override func tearDown() async throws {
        StubController.reset()
        await MainActor.run { service = nil }
    }

    // MARK: - Event feed

    func testEventSocketTargetsTheConsoleWithItsKey() throws {
        credentials.apiKey = " test-api-key\n"
        let request = try XCTUnwrap(service.makeEventSocket()?.originalRequest)
        XCTAssertEqual(request.url?.absoluteString, "wss://192.168.1.10/proxy/protect/integration/v1/subscribe/events")
        XCTAssertEqual(request.value(forHTTPHeaderField: "X-API-Key"), "test-api-key")
        credentials.apiKey = ""
        XCTAssertNil(service.makeEventSocket())
    }

    // MARK: - Alert images

    private func alertCamera() throws -> Camera {
        try JSONDecoder().decode(Camera.self, from: Data(#"{"id":"cam1","name":"Front Door"}"#.utf8))
    }

    func testAnAlertImageIsOneSnapshotRequest() async throws {
        StubController.respond { _ in (200, Data("jpeg".utf8)) }
        let image = await service.fetchAlertImage(for: try alertCamera())
        XCTAssertEqual(image, Data("jpeg".utf8))
        XCTAssertEqual(StubController.requests.map(\.url?.path), ["/proxy/protect/integration/v1/cameras/cam1/snapshot"])
    }

    func testABusyControllerIsNotAskedAgain() async throws {
        StubController.respond { _ in (429, Data()) }
        let image = await service.fetchAlertImage(for: try alertCamera())
        XCTAssertNil(image)
        XCTAssertEqual(StubController.requests.count, 1)
    }

    func testASlowImageIsGivenUp() async throws {
        StubController.respond { _ in (200, Data("jpeg".utf8)) }
        StubController.delay(6)
        let started = Date()
        let image = await service.fetchAlertImage(for: try alertCamera())
        XCTAssertNil(image)
        XCTAssertLessThan(Date().timeIntervalSince(started), 5)
    }

    // MARK: - Redirects

    /// A followed redirect repeats the request's headers, the API key among
    /// them, so only the console itself may be the target. App Transport
    /// Security no longer blocks plain HTTP either.
    func testRedirectsAreFollowedWithinTheConsoleOnly() throws {
        func follows(_ location: String, from address: String = "https://nvr.example.com/proxy") throws -> Bool {
            let origin = try XCTUnwrap(URL(string: address))
            let session = URLSession(configuration: .ephemeral)
            defer { session.invalidateAndCancel() }
            let response = try XCTUnwrap(HTTPURLResponse(url: origin, statusCode: 302, httpVersion: nil, headerFields: nil))
            var followed: URLRequest?
            PinningSessionDelegate().urlSession(
                session, task: session.dataTask(with: origin), willPerformHTTPRedirection: response,
                newRequest: URLRequest(url: try XCTUnwrap(URL(string: location)))) { followed = $0 }
            return followed != nil
        }
        XCTAssertTrue(try follows("https://nvr.example.com/login"))
        XCTAssertTrue(try follows("https://NVR.example.com:443/login"))
        XCTAssertTrue(try follows("https://192.168.1.10:8443/login", from: "https://192.168.1.10:8443/proxy"))
        XCTAssertTrue(try follows("https://[fd00::1]/login", from: "https://[fd00::1]/proxy"))
        XCTAssertTrue(try follows("https://nvr.example.com/login", from: "wss://nvr.example.com/events"))

        XCTAssertFalse(try follows("http://nvr.example.com/login"), "plain HTTP")
        XCTAssertFalse(try follows("http://nvr.example.com:443/login"), "plain HTTP on the same port")
        XCTAssertFalse(try follows("https://other.example.com/login"), "another host")
        XCTAssertFalse(try follows("https://nvr.example.com.evil.test/login"), "a host that only starts the same")
        XCTAssertFalse(try follows("https://nvr.example.com@evil.test/login"), "the console as a user name")
        XCTAssertFalse(try follows("https://nvr.example.com:8443/login"), "another port")
        XCTAssertFalse(try follows("https://other.example.com/login", from: "wss://nvr.example.com/events"), "event socket")
    }

    /// The whole way through a session: the other host never sees a request.
    func testARefusedRedirectEndsTheRequestWithTheRedirectItself() async throws {
        RedirectingConsole.requested = []
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [RedirectingConsole.self]
        let session = URLSession(configuration: config, delegate: PinningSessionDelegate(), delegateQueue: nil)
        defer { session.invalidateAndCancel() }

        var request = URLRequest(url: try XCTUnwrap(URL(string: "https://nvr.example.com/elsewhere")))
        request.setValue("test-api-key", forHTTPHeaderField: "X-API-Key")
        let (_, response) = try await session.data(for: request)
        XCTAssertEqual((response as? HTTPURLResponse)?.statusCode, 302)
        XCTAssertEqual(RedirectingConsole.requested, ["https://nvr.example.com/elsewhere"])

        request.url = URL(string: "https://nvr.example.com/within")
        let (_, followed) = try await session.data(for: request)
        XCTAssertEqual((followed as? HTTPURLResponse)?.statusCode, 200)
        XCTAssertEqual(RedirectingConsole.requested.last, "https://nvr.example.com/target")
    }

    // MARK: - Certificate change

    /// A service reading pins from a scratch store, plus that store.
    private func makeServiceWithScratchPins() -> (ProtectService, CertificateTrust.Store, () -> Void) {
        let suite = "ProtectServiceTests.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suite)!
        let store = CertificateTrust.Store(defaults: defaults)
        let service = ProtectService(settings: credentials, urlProtocolClasses: [StubController.self],
                                     certificateStore: store)
        return (service, store, { defaults.removePersistentDomain(forName: suite) })
    }

    /// The reported bug: a rejected certificate reaches the fetch as
    /// `URLError.cancelled`, which used to be swallowed as a teardown and left
    /// a stale "can't connect" error on screen.
    func testCancelledFetchWithPendingCertificateReportsCertificateChange() async {
        let (service, store, cleanup) = makeServiceWithScratchPins()
        defer { cleanup() }
        _ = CertificateTrust.evaluate(host: "192.168.1.10", fingerprint: "aa", store: store)
        _ = CertificateTrust.evaluate(host: "192.168.1.10", fingerprint: "bb", store: store)
        StubController.fail(with: URLError(.cancelled))

        await service.fetchCameras(forced: true)

        XCTAssertEqual(service.certificateChange,
                       CertificateTrust.Change(host: "192.168.1.10", trustedFingerprint: "aa", newFingerprint: "bb"))
        XCTAssertEqual(service.errorMessage, ProtectService.certificateChangedMessage)
        XCTAssertFalse(service.isLoading)
    }

    func testCancelledFetchWithoutPendingCertificateStaysSilent() async {
        let (service, _, cleanup) = makeServiceWithScratchPins()
        defer { cleanup() }
        StubController.fail(with: URLError(.cancelled))

        await service.fetchCameras(forced: true)

        XCTAssertNil(service.certificateChange)
        XCTAssertNil(service.errorMessage)
        XCTAssertFalse(service.isLoading)
    }

    func testCertificateChangeFollowsTheConfiguredController() {
        let (service, store, cleanup) = makeServiceWithScratchPins()
        defer { cleanup() }
        _ = CertificateTrust.evaluate(host: "10.0.0.5", fingerprint: "aa", store: store)
        _ = CertificateTrust.evaluate(host: "10.0.0.5", fingerprint: "bb", store: store)
        service.refreshCertificateChange()
        XCTAssertNil(service.certificateChange, "another controller's pending key is not ours")

        credentials.ipAddress = "10.0.0.5"
        service.refreshCertificateChange()
        XCTAssertEqual(service.certificateChange?.newFingerprint, "bb")
    }

    func testTrustingPendingCertificateClearsTheChange() {
        let (service, store, cleanup) = makeServiceWithScratchPins()
        defer { cleanup() }
        _ = CertificateTrust.evaluate(host: "192.168.1.10", fingerprint: "aa", store: store)
        _ = CertificateTrust.evaluate(host: "192.168.1.10", fingerprint: "bb", store: store)
        service.refreshCertificateChange()
        XCTAssertNotNil(service.certificateChange)

        service.trustPendingCertificate(host: "192.168.1.10")

        XCTAssertNil(service.certificateChange)
        XCTAssertEqual(store.pinned(host: "192.168.1.10"), "bb")
    }

    /// Rejections happen on URLSession's and the RTSP clients' queues; the
    /// published state must follow without anyone calling refresh.
    func testRejectionOnAnotherQueuePublishesTheChange() async {
        let (service, store, cleanup) = makeServiceWithScratchPins()
        defer { cleanup() }
        _ = CertificateTrust.evaluate(host: "192.168.1.10", fingerprint: "aa", store: store)
        let published = expectation(description: "certificateChange published")
        let subscription = service.$certificateChange.dropFirst().sink { change in
            if change != nil { published.fulfill() }
        }
        DispatchQueue.global().async {
            _ = CertificateTrust.evaluate(host: "192.168.1.10", fingerprint: "bb", store: store)
        }
        await fulfillment(of: [published], timeout: 2)
        subscription.cancel()
    }

    func testTransientFailures() {
        typealias Svc = ProtectService
        for code in [URLError.Code.notConnectedToInternet, .timedOut, .cannotConnectToHost, .networkConnectionLost] {
            XCTAssertTrue(Svc.isTransient(URLError(code)), "\(code)")
        }
        for status in [429, 500, 503] { XCTAssertTrue(Svc.isTransient(Svc.APIError.http(status, "")), "\(status)") }
        for status in [401, 403, 404] { XCTAssertFalse(Svc.isTransient(Svc.APIError.http(status, "")), "\(status)") }
        XCTAssertFalse(Svc.isTransient(URLError(.badURL)))
        XCTAssertFalse(Svc.isTransient(Svc.APIError.notJSON("")))
    }

    func testFetchFailureClassification() {
        let cancelled = URLError(.cancelled)
        let offline = URLError(.cannotConnectToHost)
        typealias Svc = ProtectService
        XCTAssertEqual(Svc.classifyFetchFailure(cancelled, taskCancelled: true, certificateChanged: true), .ignore)
        XCTAssertEqual(Svc.classifyFetchFailure(CancellationError(), taskCancelled: false, certificateChanged: true), .ignore)
        XCTAssertEqual(Svc.classifyFetchFailure(cancelled, taskCancelled: false, certificateChanged: true), .certificateChanged)
        XCTAssertEqual(Svc.classifyFetchFailure(cancelled, taskCancelled: false, certificateChanged: false), .ignore)
        XCTAssertEqual(Svc.classifyFetchFailure(offline, taskCancelled: false, certificateChanged: true), .certificateChanged)
        XCTAssertEqual(Svc.classifyFetchFailure(offline, taskCancelled: false, certificateChanged: false), .failed)
    }

    // MARK: - Camera list

    func testFetchCamerasDecodesWrappedListAndSendsAPIKey() async {
        StubController.respond { _ in
            (200, Data(#"{"data":[{"id":"cam1","name":"Front","state":"CONNECTED","hasPackageCamera":true}]}"#.utf8))
        }
        await service.fetchCameras(forced: true)

        let request = StubController.requests.first
        XCTAssertEqual(request?.url?.absoluteString,
                       "https://192.168.1.10/proxy/protect/integration/v1/cameras")
        XCTAssertEqual(request?.value(forHTTPHeaderField: "X-API-Key"), "test-api-key")
        XCTAssertEqual(service.cameras.map(\.id), ["cam1"])
        XCTAssertEqual(service.cameras.first?.secondaryLens?.quality, "package")
        XCTAssertNil(service.errorMessage)
        XCTAssertFalse(service.isLoading)
    }

    /// A key pasted with a trailing newline/space must not read as a wrong key.
    func testAPIKeyIsSentWithoutSurroundingWhitespace() async {
        credentials.apiKey = "  test-api-key\n"
        StubController.respond { _ in (200, Data("[]".utf8)) }
        await service.fetchCameras(forced: true)
        XCTAssertEqual(StubController.requests.first?.value(forHTTPHeaderField: "X-API-Key"), "test-api-key")
        XCTAssertNil(service.errorMessage)
    }

    func testFetchCamerasUsesConfiguredPort() async {
        credentials.ipAddress = "protect.local:8443"
        StubController.respond { _ in (200, Data("[]".utf8)) }
        await service.fetchCameras(forced: true)
        XCTAssertEqual(StubController.requests.first?.url?.absoluteString,
                       "https://protect.local:8443/proxy/protect/integration/v1/cameras")
    }

    func testFetchCamerasRetriesOnceAfter429() async {
        StubController.respond { _ in
            StubController.requests.count == 1 ? (429, Data()) : (200, Data(#"[{"id":"a","name":"A"}]"#.utf8))
        }
        await service.fetchCameras(forced: true)
        XCTAssertEqual(StubController.requests.count, 2)
        XCTAssertEqual(service.cameras.map(\.id), ["a"])
        XCTAssertNil(service.errorMessage)
    }

    func testFetchCamerasReportsHTTPErrorAndKeepsList() async {
        StubController.respond { _ in (200, Data(#"[{"id":"a","name":"A"}]"#.utf8)) }
        await service.fetchCameras(forced: true)
        StubController.respond { _ in (401, Data("Unauthorized".utf8)) }
        await service.fetchCameras(forced: true)

        XCTAssertEqual(service.cameras.map(\.id), ["a"], "a failed refresh must not blank the grid")
        XCTAssertEqual(service.errorMessage, ControllerErrors.apiKeyRejected,
                       "a catalog message, not the raw status and JSON body")
        XCTAssertFalse(service.isLoading)
    }

    func testFetchCamerasFromACameraWebServerAsksForTheConsoleAddress() async {
        let page = Data(#"<?xml version="1.0" encoding="iso-8859-1"?><html><title>404 Not Found</title></html>"#.utf8)
        StubController.respond { _ in (404, page) }
        await service.fetchCameras(forced: true)
        XCTAssertEqual(service.errorMessage, ControllerErrors.notAConsole)

        StubController.respond { _ in (200, Data("<html><body>Login</body></html>".utf8)) }
        await service.fetchCameras(forced: true)
        XCTAssertEqual(service.errorMessage, ControllerErrors.notAConsole,
                       "an HTML page with 200 is a web UI, not the Integration API")
    }

    func testFetchCamerasWithoutAPIKeyFailsBeforeAnyRequest() async {
        credentials.apiKey = ""
        StubController.respond { _ in (200, Data("[]".utf8)) }
        await service.fetchCameras(forced: true)
        XCTAssertTrue(StubController.requests.isEmpty)
        XCTAssertNotNil(service.errorMessage)
    }

    func testThrottledFetchIsSkippedUnlessForced() async {
        StubController.respond { _ in (200, Data("[]".utf8)) }
        await service.fetchCameras(forced: true)
        await service.fetchCameras()
        XCTAssertEqual(StubController.requests.count, 1)
        await service.fetchCameras(forced: true)
        XCTAssertEqual(StubController.requests.count, 2)
    }

    // MARK: - Stream URLs

    func testCreateStreamPostsQualityAndStripsSrtpFlag() async {
        StubController.respond { request in
            XCTAssertEqual(request.httpMethod, "POST")
            XCTAssertEqual(request.value(forHTTPHeaderField: "X-API-Key"), "test-api-key")
            let body = request.bodyJSON as? [String: [String]]
            XCTAssertEqual(body?["qualities"], ["high"])
            return (200, Data(#"{"high":"rtsps://192.168.1.10:7441/AbC123?enableSrtp"}"#.utf8))
        }
        let result = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "high")

        XCTAssertEqual(StubController.requests.first?.url?.absoluteString,
                       "https://192.168.1.10/proxy/protect/integration/v1/cameras/cam1/rtsps-stream")
        XCTAssertEqual(result?.quality, "high")
        XCTAssertEqual(result?.url.absoluteString, "rtsps://192.168.1.10:7441/AbC123")
    }

    func testCreateStreamFallsThroughQualityLadder() async {
        StubController.respond { request in
            let quality = (request.bodyJSON as? [String: [String]])?["qualities"]?.first
            return quality == "low"
                ? (200, Data(#"{"low":"rtsps://192.168.1.10:7441/low"}"#.utf8))
                : (400, Data("no such quality".utf8))
        }
        let result = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "high")
        XCTAssertEqual(result?.quality, "low")
        XCTAssertEqual(StubController.requests.count, 3, "high → medium → low")
    }

    func testCreateStreamAbortsLadderOnRateLimit() async {
        StubController.respond { _ in (429, Data()) }
        let result = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "high")
        XCTAssertNil(result)
        // One retry of the same tier after the limiter window, never the other
        // tiers: 429 must not multiply requests against the limiter.
        XCTAssertEqual(StubController.requests.count, 2)
        let tiers = StubController.requests.map { ($0.bodyJSON as? [String: [String]])?["qualities"]?.first }
        XCTAssertEqual(tiers, ["high", "high"])
    }

    func testCreateStreamRetriesOnceAfter429() async {
        StubController.respond { _ in
            StubController.requests.count == 1
                ? (429, Data())
                : (200, Data(#"{"medium":"rtsps://192.168.1.10:7441/med"}"#.utf8))
        }
        let result = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "medium")
        XCTAssertEqual(result?.quality, "medium")
        XCTAssertEqual(StubController.requests.count, 2)
    }

    func testSecondaryLensQualityIsNeverSubstituted() async {
        StubController.respond { _ in (400, Data()) }
        let result = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "package")
        XCTAssertNil(result)
        XCTAssertEqual(StubController.requests.count, 1)
    }

    func testReleaseStreamDeletesMatchingQualityOnce() async {
        StubController.respond { _ in (200, Data(#"{"medium":"rtsps://192.168.1.10:7441/m"}"#.utf8)) }
        _ = await service.createRtspStreamURL(for: Self.camera("cam 1"), quality: "medium")

        service.releaseStream(for: "cam 1", quality: "medium")
        service.waitForStreamReleases(timeout: 5)
        service.releaseStream(for: "cam 1", quality: "medium")
        service.waitForStreamReleases(timeout: 5)

        let deletes = StubController.requests.filter { $0.httpMethod == "DELETE" }
        XCTAssertEqual(deletes.count, 1, "an allocation is released exactly once")
        XCTAssertEqual(deletes.first?.url?.absoluteString,
                       "https://192.168.1.10/proxy/protect/integration/v1/cameras/cam%201/rtsps-stream?qualities=medium")
        XCTAssertEqual(deletes.first?.value(forHTTPHeaderField: "X-API-Key"), "test-api-key")
    }

    func testCleanupStreamsReleasesActiveButNotPinned() async {
        StubController.respond { request in
            let quality = (request.bodyJSON as? [String: [String]])?["qualities"]?.first ?? "x"
            return (200, Data("{\"\(quality)\":\"rtsps://192.168.1.10:7441/\(quality)\"}".utf8))
        }
        _ = await service.createRtspStreamURL(for: Self.camera("grid"), quality: "medium")
        _ = await service.createPinnedStreamURL(for: Self.camera("pinned"), quality: "high")

        service.cleanupStreams()
        service.waitForStreamReleases(timeout: 5)
        var deletes = StubController.requests.filter { $0.httpMethod == "DELETE" }
        XCTAssertEqual(deletes.map { $0.url?.path }, ["/proxy/protect/integration/v1/cameras/grid/rtsps-stream"])

        service.cleanupPinnedStreams()
        service.waitForStreamReleases(timeout: 5)
        deletes = StubController.requests.filter { $0.httpMethod == "DELETE" }
        XCTAssertEqual(deletes.count, 2)
        XCTAssertEqual(deletes.last?.url?.path, "/proxy/protect/integration/v1/cameras/pinned/rtsps-stream")
    }

    func testPopoverCleanupKeepsAnAllocationAPinnedWindowHolds() async {
        StubController.respond { _ in (200, Data(#"{"high":"rtsps://192.168.1.10:7441/h"}"#.utf8)) }
        _ = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "high")
        _ = await service.createPinnedStreamURL(for: Self.camera("cam1"), quality: "high")

        service.cleanupStreams()
        service.waitForStreamReleases(timeout: 5)
        XCTAssertTrue(Self.deletes.isEmpty, "the pinned window still plays cam1:high")

        service.releasePinnedStream(for: "cam1", quality: "high")
        service.waitForStreamReleases(timeout: 5)
        XCTAssertEqual(Self.deletes.map { $0.url?.query }, ["qualities=high"])
    }

    func testPopoverCleanupRacingAnInFlightPinnedPostDoesNotDelete() async throws {
        // Pin a camera open in focus with keep-alive off: the panel hides and
        // cleans up while the pin's POST for the same key is still in flight.
        let gate = DispatchSemaphore(value: 0)
        StubController.respond { _ in (200, Data(#"{"high":"rtsps://192.168.1.10:7441/h"}"#.utf8)) }
        _ = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "high")
        StubController.respond { _ in
            _ = gate.wait(timeout: .now() + 5)
            return (200, Data(#"{"high":"rtsps://192.168.1.10:7441/h"}"#.utf8))
        }

        let service = self.service!
        let pin = Task { await service.createPinnedStreamURL(for: Self.camera("cam1"), quality: "high") }
        try await Self.waitForPosts(2)

        service.cleanupStreams()
        service.waitForStreamReleases(timeout: 5)
        XCTAssertTrue(Self.deletes.isEmpty, "the pin's creation is in flight")

        gate.signal()
        let pinned = await pin.value
        service.waitForStreamReleases(timeout: 5)
        XCTAssertEqual(pinned?.quality, "high")
        XCTAssertTrue(Self.deletes.isEmpty, "the pin now owns the allocation")

        service.cleanupPinnedStreams()
        service.waitForStreamReleases(timeout: 5)
        XCTAssertEqual(Self.deletes.count, 1)
    }

    func testPopoverReleaseDeferredByAFailedPinnedPostIsSentAfterwards() async throws {
        let gate = DispatchSemaphore(value: 0)
        StubController.respond { _ in (200, Data(#"{"high":"rtsps://192.168.1.10:7441/h"}"#.utf8)) }
        _ = await service.createRtspStreamURL(for: Self.camera("cam1"), quality: "high")
        StubController.respond { request in
            guard request.httpMethod == "POST" else { return (200, Data()) }
            _ = gate.wait(timeout: .now() + 5)
            return (429, Data())
        }

        let service = self.service!
        let pin = Task { await service.createPinnedStreamURL(for: Self.camera("cam1"), quality: "high") }
        try await Self.waitForPosts(2)

        service.cleanupStreams()
        service.waitForStreamReleases(timeout: 5)
        XCTAssertTrue(Self.deletes.isEmpty)

        gate.signal()
        let pinned = await pin.value
        service.waitForStreamReleases(timeout: 5)
        XCTAssertNil(pinned)
        XCTAssertEqual(Self.deletes.count, 1, "nobody holds cam1:high any more")
    }

    // MARK: - Connection change

    nonisolated private static let camerasA = Data(#"[{"id":"a1","name":"A1"},{"id":"a2","name":"A2"}]"#.utf8)
    nonisolated private static let camerasB = Data(#"[{"id":"b1","name":"B1"}]"#.utf8)

    /// Answers the camera list per controller host; anything else is a 404.
    /// Nonisolated: the stub calls the handler on URLSession's loading thread.
    nonisolated private static func respondPerHost(_ lists: [String: Data]) {
        StubController.respond { request in
            guard let body = request.url?.host.flatMap({ lists[$0] }) else { return (404, Data()) }
            return (200, body)
        }
    }

    func testConnectionChangeReplacesTheOldErrorAndCameras() async {
        StubController.respond { _ in (200, Self.camerasA) }
        await service.fetchCameras(forced: true)
        XCTAssertEqual(service.cameras.map(\.id), ["a1", "a2"])

        credentials.ipAddress = "qp-test.invalid"
        StubController.fail(with: URLError(.cannotFindHost))
        await service.refetchForNewConnection()

        XCTAssertTrue(service.cameras.isEmpty, "the old controller's cameras are not at the new address")
        XCTAssertEqual(service.errorMessage, ControllerErrors.hostNotFound)
        XCTAssertEqual(StubController.requests.last?.url?.host, "qp-test.invalid")

        StubController.reset()
        credentials.ipAddress = "192.168.1.10"
        StubController.respond { _ in (200, Self.camerasA) }
        await service.refetchForNewConnection()

        XCTAssertNil(service.errorMessage, "switching back clears the error without Refresh")
        XCTAssertEqual(service.cameras.map(\.id), ["a1", "a2"])
    }

    func testConnectionChangeToAnotherControllerShowsItsCameras() async {
        Self.respondPerHost(["192.168.1.10": Self.camerasA, "10.0.0.5": Self.camerasB])
        await service.fetchCameras(forced: true)
        credentials.ipAddress = "10.0.0.5"
        await service.refetchForNewConnection()
        XCTAssertEqual(service.cameras.map(\.id), ["b1"])
    }

    func testReapplyingTheSameConnectionKeepsTheCameras() async {
        StubController.respond { _ in (200, Self.camerasA) }
        await service.fetchCameras(forced: true)

        // Edited and reverted before the debounced refetch ran.
        StubController.fail(with: URLError(.timedOut))
        await service.refetchForNewConnection()

        XCTAssertEqual(service.cameras.map(\.id), ["a1", "a2"], "same controller: a failed refetch keeps the list")
        XCTAssertEqual(service.errorMessage, ControllerErrors.timedOut)
    }

    func testAPIKeyChangeCountsAsANewConnection() async {
        StubController.respond { _ in (200, Self.camerasA) }
        await service.fetchCameras(forced: true)

        credentials.apiKey = "other-key"
        StubController.respond { _ in (401, Data(#"{"error":"unauthorized"}"#.utf8)) }
        await service.refetchForNewConnection()

        XCTAssertTrue(service.cameras.isEmpty)
        XCTAssertEqual(service.errorMessage, ControllerErrors.apiKeyRejected)
        XCTAssertEqual(StubController.requests.last?.value(forHTTPHeaderField: "X-API-Key"), "other-key")
    }

    /// A fetch still talking to the old controller is cancelled and can't
    /// re-apply its cameras once the new controller's list is in.
    func testConnectionChangeCancelsAFetchForTheOldController() async throws {
        Self.respondPerHost(["192.168.1.10": Self.camerasA, "10.0.0.5": Self.camerasB])
        StubController.delay(0.3)
        let oldFetch = Task { await service.fetchCameras(forced: true) }
        try await Self.waitForRequests(1)

        credentials.ipAddress = "10.0.0.5"
        await service.refetchForNewConnection()
        await oldFetch.value

        XCTAssertEqual(service.cameras.map(\.id), ["b1"])
        XCTAssertNil(service.errorMessage)
        XCTAssertFalse(service.isLoading)
        XCTAssertEqual(StubController.requests.map { $0.url?.host }, ["192.168.1.10", "10.0.0.5"])
    }

    /// Test Connection already fetching for the new address is joined, so its
    /// caller sees the real result and the controller isn't asked twice.
    func testConnectionChangeJoinsAFetchForTheNewConnection() async throws {
        credentials.ipAddress = "10.0.0.5"
        Self.respondPerHost(["10.0.0.5": Self.camerasB])
        StubController.delay(0.3)
        let testConnection = Task { await service.fetchCameras(forced: true) }
        try await Self.waitForRequests(1)

        await service.refetchForNewConnection()
        await testConnection.value

        XCTAssertEqual(StubController.requests.count, 1)
        XCTAssertEqual(service.cameras.map(\.id), ["b1"])
    }

    func testConnectionChangeBypassesTheFetchThrottle() async {
        StubController.respond { _ in (200, Self.camerasA) }
        await service.fetchCameras(forced: true)
        await service.refetchForNewConnection()
        await service.fetchCameras()   // automatic refresh right after
        XCTAssertEqual(StubController.requests.count, 2, "the refetch itself is forced; the throttle then holds")
    }

    // MARK: - Helpers

    private static var deletes: [URLRequest] {
        StubController.requests.filter { $0.httpMethod == "DELETE" }
    }

    /// Yields until the stub has seen `count` POSTs (bounded at ~5 s).
    private static func waitForPosts(_ count: Int) async throws {
        for _ in 0..<500 {
            if StubController.requests.filter({ $0.httpMethod == "POST" }).count >= count { return }
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        XCTFail("expected \(count) POSTs")
    }

    /// Yields until the stub has seen `count` requests (bounded at ~5 s).
    private static func waitForRequests(_ count: Int) async throws {
        for _ in 0..<500 {
            if StubController.requests.count >= count { return }
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        XCTFail("expected \(count) requests")
    }

    private static func camera(_ id: String) -> Camera {
        // swiftlint:disable:next force_try
        try! JSONDecoder().decode(Camera.self, from: Data("{\"id\":\"\(id)\",\"name\":\"\(id)\"}".utf8))
    }
}

private extension URLRequest {
    /// `httpBody` is dropped when a request crosses into a `URLProtocol`; the
    /// stream survives, so read the body back from it.
    var bodyJSON: Any? {
        var data = Data()
        if let body = httpBody {
            data = body
        } else if let stream = httpBodyStream {
            stream.open(); defer { stream.close() }
            var chunk = [UInt8](repeating: 0, count: 4096)
            while stream.hasBytesAvailable {
                let n = stream.read(&chunk, maxLength: chunk.count)
                if n <= 0 { break }
                data.append(chunk, count: n)
            }
        }
        return try? JSONSerialization.jsonObject(with: data)
    }
}

/// In-process stand-in for the controller. Records every request and answers
/// with whatever the current test's handler returns.
private class StubController: URLProtocol {
    typealias Handler = (URLRequest) -> (status: Int, body: Data)

    private static let lock = NSLock()
    nonisolated(unsafe) private static var _handler: Handler?   // guarded by `lock`
    nonisolated(unsafe) private static var _requests: [URLRequest] = []
    nonisolated(unsafe) private static var _failure: URLError?
    nonisolated(unsafe) private static var _delay: TimeInterval = 0

    static var requests: [URLRequest] {
        lock.lock(); defer { lock.unlock() }
        return _requests
    }

    static func respond(_ handler: @escaping Handler) {
        lock.lock(); defer { lock.unlock() }
        _handler = handler
    }

    /// Fail every request with `error` instead of answering.
    static func fail(with error: URLError) {
        lock.lock(); defer { lock.unlock() }
        _failure = error
    }

    /// Answer every request only after `seconds`, so a test can act while a
    /// request is in flight.
    static func delay(_ seconds: TimeInterval) {
        lock.lock(); defer { lock.unlock() }
        _delay = seconds
    }

    static func reset() {
        lock.lock(); defer { lock.unlock() }
        _handler = nil
        _requests = []
        _failure = nil
        _delay = 0
    }

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        Self.lock.lock()
        Self._requests.append(request)
        let handler = Self._handler
        let failure = Self._failure
        let delay = Self._delay
        Self.lock.unlock()

        guard delay == 0 else {
            DispatchQueue.global().asyncAfter(deadline: .now() + delay) { [self] in answer(failure: failure) }
            return
        }
        answer(failure: failure)
    }

    private func answer(failure: URLError?) {
        Self.lock.lock()
        let handler = Self._handler
        Self.lock.unlock()

        if let failure {
            client?.urlProtocol(self, didFailWithError: failure)
            return
        }

        guard let handler, let url = request.url else {
            client?.urlProtocol(self, didFailWithError: URLError(.cannotConnectToHost))
            return
        }
        let (status, body) = handler(request)
        let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1",
                                       headerFields: ["Content-Type": "application/json"])!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: body)
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}

/// Redirects `/elsewhere` to another host and `/within` to itself; answers
/// everything else with 200.
private final class RedirectingConsole: URLProtocol {
    private static let lock = NSLock()
    nonisolated(unsafe) private static var _requested: [String] = []
    static var requested: [String] {
        get { lock.withLock { _requested } }
        set { lock.withLock { _requested = newValue } }
    }

    override static func canInit(with request: URLRequest) -> Bool { true }
    override static func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        guard let url = request.url else { return }
        Self.lock.withLock { Self._requested.append(url.absoluteString) }
        let targets = ["/elsewhere": "https://other.example.com/target", "/within": "https://nvr.example.com/target"]
        let target = targets[url.path].flatMap(URL.init(string:))
        guard let response = HTTPURLResponse(url: url, statusCode: target == nil ? 200 : 302, httpVersion: nil,
                                             headerFields: target.map { ["Location": $0.absoluteString] }) else { return }
        if let target {
            var next = request
            next.url = target
            client?.urlProtocol(self, wasRedirectedTo: next, redirectResponse: response)
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocolDidFinishLoading(self)
    }
}
