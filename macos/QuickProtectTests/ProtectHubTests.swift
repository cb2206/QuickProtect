import Combine
import XCTest

/// `ProtectHub` over two stubbed consoles: merging, per-site failure
/// handling, routing of per-camera calls, and site removal.
@MainActor
final class ProtectHubTests: XCTestCase {

    private final class InMemorySecretStore: SecretStoring {
        var values: [String: String] = [:]
        func get(_ account: String) -> String? { values[account] }
        func set(_ value: String, account: String) -> Bool { values[account] = value; return true }
        func remove(_ account: String) -> Bool { values.removeValue(forKey: account) != nil }
    }

    private var suiteName: String!
    private var defaults: UserDefaults!
    private var pinSuite: String!
    private var settings: AppSettings!

    override func setUp() async throws {
        HubStub.reset()
        try await MainActor.run {
            suiteName = "com.cb.quickprotect.hubtests.\(UUID().uuidString)"
            defaults = try XCTUnwrap(UserDefaults(suiteName: suiteName))
            pinSuite = "com.cb.quickprotect.hubpins.\(UUID().uuidString)"
            settings = AppSettings(defaults: defaults, secrets: InMemorySecretStore())
        }
    }

    override func tearDown() async throws {
        HubStub.reset()
        await MainActor.run {
            defaults.removePersistentDomain(forName: suiteName)
            UserDefaults().removePersistentDomain(forName: pinSuite)
        }
    }

    /// Two configured sites — Home (10.0.0.1) and Cabin (10.0.0.2) — and a
    /// hub whose services talk to the stub with a scratch pin store.
    private func makeHub() throws -> (ProtectHub, home: ControllerSite, bc: ControllerSite) {
        let home = settings.sites[0]
        home.name = "Home"
        home.ipAddress = "10.0.0.1"
        home.apiKey = "home-key"
        let bc = settings.addSite(name: "Cabin")
        bc.ipAddress = "10.0.0.2"
        bc.apiKey = "bc-key"
        let pins = CertificateTrust.Store(defaults: try XCTUnwrap(UserDefaults(suiteName: pinSuite)))
        let hub = ProtectHub(settings: settings) { site in
            ProtectService(settings: site, siteID: site.id, urlProtocolClasses: [HubStub.self],
                           certificateStore: pins)
        }
        return (hub, home, bc)
    }

    private static func list(_ ids: String...) -> HubStub.Reply {
        let items = ids.map { #"{"id":"\#($0)","name":"\#($0)","state":"CONNECTED"}"# }
        return .ok(Data(#"{"data":[\#(items.joined(separator: ","))]}"#.utf8))
    }

    func testRefreshWithCamerasOnScreenKeepsTheGrid() async throws {
        let (hub, home, bc) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": Self.list("b1")]
        await hub.fetchCameras(forced: true)

        // Every site refetching at once (each panel open) must not replace the
        // live tiles with the loading card.
        hub.service(forSite: home.id)?.isLoading = true
        hub.service(forSite: bc.id)?.isLoading = true
        hub.recompute()

        XCTAssertTrue(hub.isLoadingAll)
        XCTAssertEqual(hub.gridState, .cameras)
    }

    func testFirstLoadWithoutCamerasShowsLoading() async throws {
        let (hub, home, _) = try makeHub()
        hub.service(forSite: home.id)?.isLoading = true
        hub.recompute()

        XCTAssertEqual(hub.gridState, .loading)
    }

    func testMergesBothSitesAndStampsEachCameraWithItsSite() async throws {
        let (hub, home, bc) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("i1", "i2"), "10.0.0.2": Self.list("b1")]

        await hub.fetchCameras(forced: true)

        XCTAssertEqual(hub.cameras.map(\.id), ["i1", "i2", "b1"])
        XCTAssertEqual(hub.cameras.map(\.siteID), [home.id, home.id, bc.id])
        XCTAssertEqual(hub.gridState, .cameras)
        XCTAssertTrue(hub.siteIssues.isEmpty)
        XCTAssertEqual(hub.service(forCameraID: "b1")?.siteID, bc.id)
        XCTAssertEqual(hub.siteBadge(for: hub.cameras[2]), "Cabin")
        XCTAssertEqual(Set(HubStub.requests.compactMap { $0.value(forHTTPHeaderField: "X-API-Key") }),
                       ["home-key", "bc-key"], "each console gets its own key")
    }

    /// A first fetch of the added site hides its cameras in other profiles.
    func testFirstFetchOfAnAddedSiteSeedsTheProfiles() async throws {
        let other = settings.createProfile(named: "Home only")
        settings.switchProfile(to: AppSettings.defaultProfileID)
        let (hub, _, _) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": Self.list("b1")]

        await hub.fetchCameras(forced: true)

        XCTAssertFalse(settings.isHidden("b1"))
        settings.switchProfile(to: other)
        XCTAssertTrue(settings.isHidden("b1"))
        XCTAssertFalse(settings.isHidden("i1"), "the migrated site was already seeded")
    }

    /// The same console added as a second site must not hide the first
    /// site's cameras in the other profiles.
    func testAddingTheSameConsoleTwiceDoesNotHideItsCamerasElsewhere() async throws {
        let other = settings.createProfile(named: "Home only")
        settings.switchProfile(to: AppSettings.defaultProfileID)
        let (hub, _, bc) = try makeHub()
        bc.ipAddress = "10.0.0.1"
        HubStub.replies = ["10.0.0.1": Self.list("i1")]

        await hub.fetchCameras(forced: true)

        settings.switchProfile(to: other)
        XCTAssertFalse(settings.isHidden("i1"))
    }

    func testAFailingSiteBecomesAnIssueWhileTheOtherKeepsStreaming() async throws {
        let (hub, _, bc) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": .status(401)]

        await hub.fetchCameras(forced: true)

        XCTAssertEqual(hub.cameras.map(\.id), ["i1"])
        XCTAssertEqual(hub.gridState, .cameras)
        XCTAssertEqual(hub.siteIssues.map(\.siteID), [bc.id])
        XCTAssertEqual(hub.siteIssues.first?.siteName, "Cabin")
        XCTAssertEqual(hub.siteIssues.first?.message, ControllerErrors.apiKeyRejected)
    }

    /// While Cabin is down only equal sizes are in sight. Settling on Fit then
    /// would drop the arrangement that shows once Cabin is back.
    func testAFailingSiteDoesNotSettleTheGridMode() async throws {
        let (hub, _, _) = try makeHub()
        settings.setCameraSize(.large, for: "b1")
        settings.markSiteSeeded(settings.sites[1].id)
        HubStub.replies = ["10.0.0.1": Self.list("i1", "i2")]
        await hub.fetchCameras(forced: true)
        XCTAssertFalse(hub.siteIssues.isEmpty)
        XCTAssertNil(settings.profileLayout(settings.activeProfileID)["mode"])

        HubStub.replies["10.0.0.2"] = Self.list("b1")
        await hub.fetchCameras(forced: true)
        XCTAssertEqual(settings.profileLayout(settings.activeProfileID)["mode"] as? String, GridMode.custom.rawValue)
    }

    func testEverySiteFailingShowsOneLinePerSite() async throws {
        let (hub, _, _) = try makeHub()
        HubStub.replies = ["10.0.0.1": .status(401), "10.0.0.2": .status(401)]

        await hub.fetchCameras(forced: true)

        let expected = "Home: \(ControllerErrors.apiKeyRejected)\nCabin: \(ControllerErrors.apiKeyRejected)"
        XCTAssertEqual(hub.gridState, .error(expected))
    }

    /// With one site the grid behaves exactly like the single-controller app.
    func testASingleFailingSiteShowsTheBareMessage() async {
        let site = settings.sites[0]
        site.ipAddress = "10.0.0.1"
        site.apiKey = "k"
        let hub = ProtectHub(settings: settings) {
            ProtectService(settings: $0, siteID: $0.id, urlProtocolClasses: [HubStub.self])
        }
        HubStub.replies = ["10.0.0.1": .status(401)]

        await hub.fetchCameras(forced: true)

        XCTAssertEqual(hub.gridState, .error(ControllerErrors.apiKeyRejected))
        XCTAssertNil(hub.siteBadge(for: Camera(id: "x", name: "x", state: "CONNECTED", channels: [])))
    }

    func testStreamCallsGoToTheCamerasOwnConsole() async throws {
        let (hub, _, _) = try makeHub()
        HubStub.replies = [
            "10.0.0.1": Self.list("i1"),
            "10.0.0.2": Self.list("b1")
        ]
        await hub.fetchCameras(forced: true)
        let bcCamera = try XCTUnwrap(hub.cameras.first { $0.id == "b1" })
        HubStub.replies["10.0.0.2"] = .ok(Data(#"{"low":"rtsps://10.0.0.2:7441/abc?enableSrtp"}"#.utf8))

        let stream = await hub.createRtspStreamURL(for: bcCamera, quality: "low")
        XCTAssertEqual(stream?.url.host, "10.0.0.2")
        hub.releaseStream(for: "b1", quality: "low")
        hub.waitForStreamReleases(timeout: 2)

        let delete = HubStub.requests.last { $0.httpMethod == "DELETE" }
        XCTAssertEqual(delete?.url?.host, "10.0.0.2")
        XCTAssertEqual(delete?.value(forHTTPHeaderField: "X-API-Key"), "bc-key")
        XCTAssertEqual(hub.controllerAddress(for: bcCamera)?.host, "10.0.0.2")
    }

    func testRemovingASiteDropsItsCamerasAndAnnouncesIt() async throws {
        let (hub, _, bc) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": Self.list("b1")]
        await hub.fetchCameras(forced: true)
        var removed: [String] = []
        let sub = hub.siteRemoved.sink { removed.append($0) }

        settings.removeSite(id: bc.id)

        XCTAssertEqual(removed, [bc.id])
        XCTAssertNil(hub.service(forSite: bc.id))
        XCTAssertEqual(hub.cameras.map(\.id), ["i1"])
        sub.cancel()
    }

    // MARK: - Sleep

    /// Ends each wait between two attempts when the test says so.
    @MainActor
    private final class Waits {
        private(set) var delays: [TimeInterval] = []
        private var continuation: CheckedContinuation<Void, Never>?

        func sleep(_ seconds: TimeInterval) async throws {
            delays.append(seconds)
            await withCheckedContinuation { continuation = $0 }
            try Task.checkCancellation()
        }

        func finish() {
            continuation?.resume()
            continuation = nil
        }
    }

    private func wait(_ what: String, until condition: () -> Bool) async throws {
        for _ in 0..<300 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTFail("timed out: \(what)")
    }

    /// A hub with one configured site whose camera is on screen.
    private func makeStreamingHub(address: String = "10.0.0.1") async throws -> (ProtectHub, ControllerSite, Waits) {
        let site = settings.sites[0]
        site.ipAddress = address
        site.apiKey = "k"
        let pins = CertificateTrust.Store(defaults: try XCTUnwrap(UserDefaults(suiteName: pinSuite)))
        let hub = ProtectHub(settings: settings) {
            ProtectService(settings: $0, siteID: $0.id, urlProtocolClasses: [HubStub.self], certificateStore: pins)
        }
        let waits = Waits()
        hub.reconnectSleep = { try await waits.sleep($0) }
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "127.0.0.1": Self.list("i1")]
        await hub.fetchCameras(forced: true)
        XCTAssertEqual(hub.cameras.map(\.id), ["i1"])
        return (hub, site, waits)
    }

    /// The fetch throttle would answer for a request just before sleep.
    private func outlastTheFetchThrottle() async throws {
        try await Task.sleep(for: .seconds(ControllerRequestPolicy.fetchInterval + 0.2))
    }

    func testAfterSleepTheTilesStayUntilTheNetworkIsBack() async throws {
        let (hub, site, waits) = try await makeStreamingHub()
        var reconnected: [String] = []
        let sub = hub.siteReconnected.sink { reconnected.append($0) }
        defer { sub.cancel() }
        hub.isPopoverOpen = true
        try await outlastTheFetchThrottle()

        hub.suspendForSleep()
        XCTAssertTrue(hub.streamHold(for: hub.cameras[0]).isHeld)
        HubStub.replies = ["10.0.0.1": .offline]
        hub.resumeAfterWake()

        for attempt in 1...4 {
            try await wait("attempt \(attempt)") { waits.delays.count == attempt }
            // Past the run-loop hop a published error takes to the hub.
            try await Task.sleep(for: .milliseconds(50))
            XCTAssertEqual(hub.cameras.map(\.id), ["i1"], "after \(attempt) failed attempts")
            XCTAssertEqual(hub.gridState, .cameras)
            XCTAssertTrue(hub.isHeld(site.id))
            XCTAssertEqual(hub.siteIssues.isEmpty, attempt < ProtectHub.quietReconnects, "after \(attempt) failed attempts")
            if attempt < 4 { waits.finish() }
        }
        XCTAssertEqual(waits.delays, [1, 2, 4, 8])
        XCTAssertEqual(reconnected, [])

        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        waits.finish()
        try await wait("release") { !hub.isHeld(site.id) }
        try await wait("no notice") { hub.siteIssues.isEmpty }
        XCTAssertEqual(reconnected, [site.id])
        XCTAssertEqual(hub.cameras.map(\.id), ["i1"])
    }

    /// The Retry button found the console first.
    func testAnyAnsweredFetchEndsTheWait() async throws {
        let (hub, site, waits) = try await makeStreamingHub()
        hub.isPopoverOpen = true
        try await outlastTheFetchThrottle()
        hub.suspendForSleep()
        HubStub.replies = ["10.0.0.1": .offline]
        hub.resumeAfterWake()
        try await wait("first attempt") { waits.delays.count == 1 }
        XCTAssertTrue(hub.isHeld(site.id))

        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        await hub.service(forSite: site.id)?.fetchCameras(forced: true)
        try await wait("release") { !hub.isHeld(site.id) }
        XCTAssertEqual(waits.delays, [1], "without waiting for the next attempt")
        waits.finish()
    }

    /// The answer from before sleep says nothing about the network now.
    func testAnAnswerFromBeforeSleepDoesNotEndTheWait() async throws {
        let (hub, site, waits) = try await makeStreamingHub()
        hub.isPopoverOpen = true
        hub.suspendForSleep()
        HubStub.replies = ["10.0.0.1": .offline]
        hub.resumeAfterWake()
        hub.recompute()
        try await wait("first attempt") { waits.delays.count == 1 }
        XCTAssertTrue(hub.isHeld(site.id))
        hub.isPopoverOpen = false
        waits.finish()
    }

    /// The console is there but refuses: waiting won't help, so the reason shows.
    func testAfterSleepARejectionEndsTheWait() async throws {
        let (hub, site, waits) = try await makeStreamingHub()
        hub.isPopoverOpen = true
        try await outlastTheFetchThrottle()
        hub.suspendForSleep()
        HubStub.replies = ["10.0.0.1": .status(401)]
        hub.resumeAfterWake()

        try await wait("release") { !hub.isHeld(site.id) }
        try await wait("error card") { hub.gridState == .error(ControllerErrors.apiKeyRejected) }
        XCTAssertEqual(waits.delays, [])
    }

    func testWithThePanelClosedNobodyAsksTheConsole() async throws {
        let (hub, site, waits) = try await makeStreamingHub()
        try await outlastTheFetchThrottle()
        hub.suspendForSleep()
        let before = HubStub.requests.count
        hub.resumeAfterWake()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(HubStub.requests.count, before)
        XCTAssertTrue(hub.isHeld(site.id))

        HubStub.replies = ["10.0.0.1": .offline]
        hub.isPopoverOpen = true
        try await wait("first attempt") { waits.delays.count == 1 }
        hub.isPopoverOpen = false
        let asked = HubStub.requests.count
        waits.finish()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(HubStub.requests.count, asked, "closing the panel ends the attempts")

        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        hub.isPopoverOpen = true
        try await wait("release") { !hub.isHeld(site.id) }
    }

    func testSleepHoldsTheSitesEvenWithThePanelOpen() async throws {
        let (hub, site, _) = try await makeStreamingHub()
        hub.suspendForSleep()
        let before = HubStub.requests.count
        hub.isPopoverOpen = true
        hub.releaseStreams()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertTrue(hub.isHeld(site.id))
        XCTAssertEqual(HubStub.requests.count, before)
    }

    /// Streams wait for somebody to open the panel; alerts can't.
    func testAlertsResumeOnWakingWithThePanelClosed() async throws {
        // Nothing listens there, in case an event socket bypasses the stub.
        let (hub, site, _) = try await makeStreamingHub(address: "127.0.0.1:9")
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1"])
        XCTAssertEqual(hub.followedSites, [site.id])
        hub.suspendForSleep()
        XCTAssertEqual(hub.followedSites, [])

        // None of this wakes the feed: a new list, alerts switched off and on,
        // another site, an address edit that ends.
        hub.recompute()
        hub.watchActivity(highlights: false, alerts: [])
        hub.watchActivity(highlights: false, alerts: ["i1"])
        let added = settings.addSite(name: "Cabin")
        hub.holdStreams(editing: site.id)
        hub.releaseStreams()
        XCTAssertEqual(hub.followedSites, [], "not while asleep")
        settings.removeSite(id: added.id)

        hub.resumeAfterWake()
        XCTAssertEqual(hub.followedSites, [site.id])
        XCTAssertTrue(hub.isHeld(site.id))
    }

    /// A half-typed address gets no connection; the other sites' alerts go on.
    func testEditingASitePausesOnlyItsAlerts() async throws {
        let (hub, home, bc) = try makeHub()
        home.ipAddress = "127.0.0.1:9"
        bc.ipAddress = "localhost:9"
        HubStub.replies = ["127.0.0.1": Self.list("i1"), "localhost": Self.list("b1")]
        await hub.fetchCameras(forced: true)
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1", "b1"])
        hub.holdStreams(editing: home.id)
        hub.recompute()
        XCTAssertEqual(hub.followedSites, [bc.id])
        XCTAssertTrue(hub.isHeld(bc.id), "streams all wait")
        hub.releaseStreams()
        XCTAssertEqual(hub.followedSites, [home.id, bc.id])
    }

    /// Nobody is told anything, so nothing is asked: as without alerts at all.
    func testSitesWithoutAlertsStayQuietAfterWaking() async throws {
        let (hub, home, bc) = try makeHub()
        home.ipAddress = "127.0.0.1:9"
        bc.ipAddress = "localhost:9"
        HubStub.replies = ["127.0.0.1": Self.list("i1"), "localhost": Self.list("b1")]
        await hub.fetchCameras(forced: true)
        defer { hub.watchActivity(highlights: false, alerts: []) }

        for (alerts, followed) in [([], []), (["b1"], [bc.id])] as [(Set<String>, Set<String>)] {
            hub.watchActivity(highlights: false, alerts: alerts)
            hub.suspendForSleep()
            let before = HubStub.requests.count
            hub.resumeAfterWake()
            try await Task.sleep(for: .milliseconds(100))
            XCTAssertEqual(hub.followedSites, followed)
            let opened = Set(HubStub.requests.dropFirst(before).compactMap { $0.url }.map { "\($0.scheme ?? "")://\($0.host ?? "")" })
            XCTAssertEqual(opened, alerts.isEmpty ? [] : ["wss://localhost"], "nothing but the event feed")
            XCTAssertTrue(hub.isHeld(home.id))
            XCTAssertTrue(hub.isHeld(bc.id), "no streams either")
        }
    }

    func testHighlightsWaitForTheHoldToEnd() async throws {
        let (hub, site, _) = try await makeStreamingHub(address: "127.0.0.1:9")
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: true, alerts: [])
        hub.suspendForSleep()
        hub.resumeAfterWake()
        XCTAssertEqual(hub.followedSites, [])
        hub.releaseStreams()
        XCTAssertEqual(hub.followedSites, [site.id])
    }

    /// An edited address: the hold ends when the app says so, and a tile can
    /// tell a second hold from the first.
    func testAHoldWithoutSleepIsReleasedByHand() async throws {
        let (hub, site, _) = try await makeStreamingHub()
        hub.holdStreams(editing: site.id)
        hub.holdStreams(editing: site.id)
        XCTAssertEqual(hub.streamHolds[site.id], .init(isHeld: true, count: 1))
        hub.releaseStreams()
        XCTAssertEqual(hub.streamHolds[site.id], .init(isHeld: false, count: 1))
        hub.holdStreams(editing: site.id)
        XCTAssertEqual(hub.streamHolds[site.id]?.count, 2)
    }

    // MARK: - Starting without a network

    /// A hub whose only site has never answered.
    private func makeUnreachedHub() throws -> (ProtectHub, ControllerSite, Waits) {
        let site = settings.sites[0]
        site.ipAddress = "10.0.0.1"
        site.apiKey = "k"
        let pins = CertificateTrust.Store(defaults: try XCTUnwrap(UserDefaults(suiteName: pinSuite)))
        let hub = ProtectHub(settings: settings) {
            ProtectService(settings: $0, siteID: $0.id, urlProtocolClasses: [HubStub.self], certificateStore: pins)
        }
        let waits = Waits()
        hub.reconnectSleep = { try await waits.sleep($0) }
        HubStub.replies = ["10.0.0.1": .offline]
        return (hub, site, waits)
    }

    func testTheErrorCardClearsByItselfOnceTheNetworkIsUp() async throws {
        let (hub, _, waits) = try makeUnreachedHub()
        hub.isPopoverOpen = true
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }
        guard case .error = hub.gridState else { return XCTFail("\(hub.gridState)") }

        // The card must not blink with every attempt.
        var loading: [Bool] = []
        let sub = hub.$isLoading.dropFirst().sink { loading.append($0) }
        defer { sub.cancel() }
        for attempt in 2...6 {
            waits.finish()
            try await wait("attempt \(attempt)") { waits.delays.count == attempt }
        }
        XCTAssertEqual(waits.delays, [1, 2, 4, 8, 16, 30])
        XCTAssertEqual(HubStub.requests.count, 6)
        XCTAssertEqual(loading, [])

        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        waits.finish()
        try await wait("cameras") { hub.gridState == .cameras }
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(waits.delays.count, 6, "reached: no more attempts")
        XCTAssertEqual(HubStub.requests.count, 7)
    }

    /// However the quiet attempts end, the next fetch is the user's.
    func testTheSpinnerIsBackAfterTheQuietAttempts() async throws {
        for endsByHold in [false, true] {
            let (hub, site, waits) = try makeUnreachedHub()
            hub.isPopoverOpen = true
            await hub.fetchCameras()
            try await wait("first wait") { waits.delays.count == 1 }
            HubStub.replies = ["10.0.0.1": .hang]
            waits.finish()
            try await wait("quiet attempt") { HubStub.requests.count == 2 }
            XCTAssertFalse(hub.isLoading)

            if endsByHold {
                hub.holdStreams(editing: site.id)
            } else {
                hub.releaseStreams()
            }
            hub.recompute()
            XCTAssertTrue(hub.isLoading, "by hold: \(endsByHold)")
            hub.cancelFetch()
            hub.isPopoverOpen = false
            waits.finish()
            HubStub.reset()
        }
    }

    /// Retry joins the attempt under way, and has to show that it does
    /// something: the one on the error card, and the one of a single site.
    func testRetryDuringAQuietAttemptShowsTheSpinner() async throws {
        for retriesOneSite in [false, true] {
            let (hub, site, waits) = try makeUnreachedHub()
            hub.isPopoverOpen = true
            await hub.fetchCameras()
            try await wait("first wait") { waits.delays.count == 1 }
            HubStub.replies = ["10.0.0.1": .hang]
            waits.finish()
            try await wait("quiet attempt") { HubStub.requests.count == 2 }
            XCTAssertFalse(hub.isLoading)

            let retry = Task { await hub.fetchCameras(siteID: retriesOneSite ? site.id : nil, forced: true) }
            try await wait("spinner") { hub.isLoading }
            hub.isPopoverOpen = false
            try await Task.sleep(for: .milliseconds(50))
            hub.cancelFetch()
            await retry.value
            XCTAssertEqual(HubStub.requests.count, 2, "joined, not asked again")
            HubStub.reset()
        }
    }

    func testASitesOwnRetryLeavesTheOthersAlone() async throws {
        let (hub, _, bc) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": Self.list("b1")]
        await hub.fetchCameras(siteID: bc.id, forced: true)
        XCTAssertEqual(hub.cameras.map(\.id), ["b1"])
        XCTAssertEqual(HubStub.requests.compactMap { $0.url?.host }, ["10.0.0.2"])
    }

    func testOpeningThePanelDoesNotSitOutALongWait() async throws {
        let (hub, _, waits) = try makeUnreachedHub()
        hub.needsCamerasInBackground = { true }
        await hub.fetchCameras()
        for attempt in 1...4 {
            try await wait("wait \(attempt)") { waits.delays.count == attempt }
            if attempt < 4 { waits.finish() }
        }
        hub.isPopoverOpen = true
        waits.finish()
        try await wait("new wait") { waits.delays.count == 5 }
        XCTAssertEqual(waits.delays, [1, 2, 4, 8, 1])
        hub.needsCamerasInBackground = { false }
        hub.isPopoverOpen = false
        waits.finish()
    }

    func testWithThePanelClosedOnlyAMissingPinnedWindowKeepsAsking() async throws {
        let (hub, _, waits) = try makeUnreachedHub()
        await hub.fetchCameras()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(waits.delays, [], "nobody is waiting")

        hub.needsCamerasInBackground = { true }
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }
        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        waits.finish()
        try await wait("cameras") { !hub.cameras.isEmpty }
    }

    /// The camera-list requests, without the event feed's.
    private var listRequests: Int { HubStub.requests.filter { $0.url?.scheme == "https" }.count }

    /// Started at login before Wi-Fi was up, and never opened.
    func testAlertsGetTheirCamerasWithThePanelClosed() async throws {
        let (hub, site, waits) = try makeUnreachedHub()
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1"])
        XCTAssertEqual(hub.followedSites, [site.id], "the feed tries on its own")
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }
        waits.finish()
        try await wait("second wait") { waits.delays.count == 2 }
        XCTAssertEqual(listRequests, 2, "one series of attempts")

        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        waits.finish()
        try await wait("cameras") { !hub.cameras.isEmpty }
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(waits.delays, [1, 2], "the site has answered")
        XCTAssertEqual(hub.followedSites, [site.id])
    }

    func testWithoutAlertsNobodyAsksWithThePanelClosed() async throws {
        let (hub, _, waits) = try makeUnreachedHub()
        hub.watchActivity(highlights: false, alerts: [])
        await hub.fetchCameras()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(waits.delays, [])
        XCTAssertEqual(listRequests, 1)

        // Switched on, then paused, while the console is still away.
        hub.watchActivity(highlights: false, alerts: ["i1"])
        try await wait("first wait") { waits.delays.count == 1 }
        hub.watchActivity(highlights: false, alerts: [])
        waits.finish()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(waits.delays.count, 1)
        XCTAssertEqual(listRequests, 1)
    }

    /// Asleep before the console ever answered: waking asks at once.
    func testAlertsGetTheirCamerasAfterWaking() async throws {
        let (hub, site, waits) = try makeUnreachedHub()
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1"])
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }
        hub.suspendForSleep()
        waits.finish()
        HubStub.replies = ["10.0.0.1": Self.list("i1")]
        try await outlastTheFetchThrottle()
        XCTAssertEqual(listRequests, 1, "not while asleep")

        hub.resumeAfterWake()
        try await wait("cameras") { !hub.cameras.isEmpty }
        XCTAssertEqual(waits.delays.count, 1, "without a wait")
        XCTAssertFalse(hub.isHeld(site.id))
    }

    /// The feed is all alerts need then; the list is fetched with the panel.
    func testWakingWithACameraListAsksForNoOther() async throws {
        let (hub, site, waits) = try await makeStreamingHub()
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1"])
        hub.suspendForSleep()
        HubStub.replies = ["10.0.0.1": .offline]
        hub.resumeAfterWake()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(hub.followedSites, [site.id])
        XCTAssertEqual(listRequests, 1, "the one before sleep")
        XCTAssertEqual(waits.delays, [])
    }

    /// Two sites, of which only Home (10.0.0.1) answers.
    private func makeHalfReachedHub() async throws -> (ProtectHub, home: ControllerSite, cabin: ControllerSite, Waits) {
        let (hub, home, cabin) = try makeHub()
        let waits = Waits()
        hub.reconnectSleep = { try await waits.sleep($0) }
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": .offline]
        await hub.fetchCameras(forced: true)
        return (hub, home, cabin, waits)
    }

    private func listRequests(to host: String) -> Int {
        HubStub.requests.filter { $0.url?.scheme == "https" && $0.url?.host == host }.count
    }

    /// Neither site answers, so whichever is released last shows whether it
    /// kept its attempts.
    func testEverySitesAttemptsGoOnAfterAnEdit() async throws {
        let (hub, home, cabin) = try makeHub()
        var waiting = 0
        hub.reconnectSleep = { _ in
            waiting += 1
            try await Task.sleep(for: .seconds(60))
        }
        HubStub.replies = ["10.0.0.1": .offline, "10.0.0.2": .offline]
        hub.isPopoverOpen = true
        defer { hub.isPopoverOpen = false }
        await hub.fetchCameras(forced: true)
        try await wait("first waits") { waiting == 2 }

        hub.holdStreams(editing: home.id)
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(HubStub.requests.count, 2, "no site is asked during the edit")
        hub.releaseStreams()
        try await wait("both go on") { waiting == 4 }
        XCTAssertFalse(hub.isHeld(home.id))
        XCTAssertFalse(hub.isHeld(cabin.id))
    }

    func testASiteIsLeftAloneWhenAnotherHasTheAlertCameras() async throws {
        let (hub, home, _, waits) = try await makeHalfReachedHub()
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1"])
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(hub.followedSites, [home.id])
        XCTAssertEqual(waits.delays, [])
        XCTAssertEqual(listRequests(to: "10.0.0.2"), 1)
    }

    func testAnAlertsCameraSearchSkipsAnEditedAddress() async throws {
        let (hub, home, _, _) = try await makeHalfReachedHub()
        hub.holdStreams(editing: home.id)
        try await outlastTheFetchThrottle()
        await hub.fetchCamerasForAlert()
        XCTAssertEqual(listRequests(to: "10.0.0.1"), 1)
        XCTAssertEqual(listRequests(to: "10.0.0.2"), 2)
    }

    /// The edited site is gone before its edit ends.
    func testRemovingASiteDuringItsEditLeavesNothingStuck() async throws {
        let (hub, home, cabin, _) = try await makeHalfReachedHub()
        defer { hub.watchActivity(highlights: false, alerts: []) }
        hub.watchActivity(highlights: false, alerts: ["i1"])
        hub.holdStreams(editing: cabin.id)
        settings.removeSite(id: cabin.id)
        hub.releaseStreams()
        XCTAssertFalse(hub.isHeld(home.id))
        XCTAssertEqual(hub.followedSites, [home.id])
        XCTAssertEqual(hub.streamHolds.count, 1)
    }

    func testClosingThePanelEndsTheAttempts() async throws {
        let (hub, _, waits) = try makeUnreachedHub()
        hub.isPopoverOpen = true
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }
        hub.isPopoverOpen = false
        waits.finish()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(HubStub.requests.count, 1)
        XCTAssertEqual(waits.delays.count, 1)
    }

    /// A wrong key stays wrong until the user changes it.
    func testARejectionIsNotRepeated() async throws {
        let (hub, _, waits) = try makeUnreachedHub()
        HubStub.replies = ["10.0.0.1": .status(401)]
        hub.isPopoverOpen = true
        await hub.fetchCameras()
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(waits.delays, [])
        XCTAssertEqual(HubStub.requests.count, 1)
    }

    /// Nothing is sent to an address that is still being typed.
    func testNoAttemptsWhileTheConnectionIsEdited() async throws {
        let (hub, site, waits) = try makeUnreachedHub()
        hub.isPopoverOpen = true
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }

        hub.holdStreams(editing: site.id)
        waits.finish()
        hub.isPopoverOpen = false
        hub.isPopoverOpen = true
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(HubStub.requests.count, 1)

        hub.releaseStreams()
        try await wait("attempts go on") { waits.delays.count == 2 }
        hub.isPopoverOpen = false
        waits.finish()
    }

    /// The other site's tiles and the notice stay as they are meanwhile.
    func testOneSiteIsTriedAgainWhileTheOtherPlays() async throws {
        let (hub, _, bc) = try makeHub()
        let waits = Waits()
        hub.reconnectSleep = { try await waits.sleep($0) }
        HubStub.replies = ["10.0.0.1": Self.list("i1"), "10.0.0.2": .offline]
        hub.isPopoverOpen = true
        await hub.fetchCameras()
        try await wait("first wait") { waits.delays.count == 1 }
        XCTAssertEqual(hub.cameras.map(\.id), ["i1"])
        XCTAssertEqual(hub.siteIssues.map(\.siteID), [bc.id])

        HubStub.replies["10.0.0.2"] = Self.list("b1")
        waits.finish()
        try await wait("both") { hub.cameras.map(\.id) == ["i1", "b1"] }
        XCTAssertEqual(HubStub.requests.filter { $0.url?.host == "10.0.0.1" }.count, 1)
    }

    /// Outside a hold an unreachable site still drops out, as it always did.
    func testWithoutSleepAnUnreachableSiteDropsOut() async throws {
        let (hub, _, _) = try await makeStreamingHub()
        HubStub.replies = ["10.0.0.1": .offline]
        await hub.fetchCameras(forced: true)
        XCTAssertTrue(hub.cameras.isEmpty)
        XCTAssertFalse(hub.siteIssues.isEmpty)
    }

    func testReconnectDelaysAreCapped() {
        XCTAssertEqual((1...6).map { ProtectHub.reconnectDelay(afterFailures: $0, longest: 10) }, [1, 2, 4, 8, 10, 10])
        XCTAssertEqual((1...8).map { ProtectHub.reconnectDelay(afterFailures: $0, longest: 60) }, [1, 2, 4, 8, 16, 32, 60, 60])
    }

    func testConnectionChangeIsAnnouncedPerSite() throws {
        let (hub, _, bc) = try makeHub()
        var changed: [String] = []
        let sub = hub.connectionWillChange.sink { changed.append($0) }
        bc.apiKey = "rotated"
        bc.name = "BC 285"
        sub.cancel()
        XCTAssertEqual(changed, [bc.id])
    }

    // MARK: - Event feeds

    /// While the panel is closed only a site with an alerting camera is followed.
    func testFeedsRunOnlyWhereTheyAreNeeded() async throws {
        let (hub, home, bc) = try makeHub()
        // Nothing listens there, in case an event socket bypasses the stub.
        home.ipAddress = "127.0.0.1:9"
        bc.ipAddress = "localhost:9"
        HubStub.replies = ["127.0.0.1": Self.list("i1"), "localhost": Self.list("b1")]
        XCTAssertEqual(hub.followedSites, [])

        // Before the lists are there, either site may have the camera.
        hub.watchActivity(highlights: false, alerts: ["b1"])
        XCTAssertEqual(hub.followedSites, [home.id, bc.id])
        await hub.fetchCameras(forced: true)
        XCTAssertEqual(hub.followedSites, [bc.id])

        hub.watchActivity(highlights: true, alerts: ["b1"])
        XCTAssertEqual(hub.followedSites, [home.id, bc.id])
        hub.watchActivity(highlights: false, alerts: [])
        XCTAssertEqual(hub.followedSites, [])
        // A camera of a removed site keeps no feed open.
        hub.watchActivity(highlights: false, alerts: ["gone"])
        XCTAssertEqual(hub.followedSites, [])
    }

    func testARemovedSiteTakesItsAlertChoicesAlong() async throws {
        let (hub, _, bc) = try makeHub()
        HubStub.replies = ["10.0.0.1": Self.list("a1", "shared"), "10.0.0.2": Self.list("b1", "shared")]
        await hub.fetchCameras(forced: true)
        settings.setAlertMode(.notification, for: ["a1", "b1", "shared"])
        settings.noteRing("b1")
        settings.removeSite(id: bc.id)
        XCTAssertEqual(settings.alertingCameraIDs, ["a1", "shared"])
        XCTAssertFalse(settings.hasRung("b1"))
    }

    func testAClickedAlertIsForgottenAfterAWhile() {
        let request = ProtectHub.FocusRequest(cameraID: "a", madeAt: Date(timeIntervalSince1970: 100))
        XCTAssertTrue(request.isCurrent(at: Date(timeIntervalSince1970: 115)))
        XCTAssertFalse(request.isCurrent(at: Date(timeIntervalSince1970: 131)))
    }
}

// MARK: - Stub consoles

/// Answers each request by host from `replies`; records every request.
private final class HubStub: URLProtocol {
    enum Reply {
        case ok(Data)
        case status(Int)
        case offline
        case hang
    }

    private static let lock = NSLock()
    nonisolated(unsafe) private static var _replies: [String: Reply] = [:]   // guarded by `lock`
    nonisolated(unsafe) private static var _requests: [URLRequest] = []

    static var replies: [String: Reply] {
        get { lock.lock(); defer { lock.unlock() }; return _replies }
        set { lock.lock(); _replies = newValue; lock.unlock() }
    }

    static var requests: [URLRequest] {
        lock.lock(); defer { lock.unlock() }; return _requests
    }

    static func reset() {
        lock.lock(); _replies = [:]; _requests = []; lock.unlock()
    }

    override static func canInit(with request: URLRequest) -> Bool { true }
    override static func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        Self.lock.lock()
        Self._requests.append(request)
        let reply = request.url?.host.flatMap { Self._replies[$0] }
        Self.lock.unlock()

        let (status, body): (Int, Data)
        switch reply {
        case .offline?:
            client?.urlProtocol(self, didFailWithError: URLError(.notConnectedToInternet))
            return
        case .hang?:
            return  // until the request is cancelled
        case .ok(let data)?:      (status, body) = (200, data)
        case .status(let code)?:  (status, body) = (code, Data())
        case nil:                 (status, body) = (404, Data())
        }
        guard let url = request.url,
              let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1",
                                             headerFields: ["Content-Type": "application/json"]) else {
            client?.urlProtocol(self, didFailWithError: URLError(.badURL))
            return
        }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: body)
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}
