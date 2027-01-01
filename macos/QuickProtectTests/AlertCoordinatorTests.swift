import XCTest

/// Which detections become an alert, fed through the same tracker the app uses.
@MainActor
final class AlertCoordinatorTests: XCTestCase {

    private final class NoSecrets: SecretStoring {
        func get(_ account: String) -> String? { nil }
        func set(_ value: String, account: String) -> Bool { true }
        func remove(_ account: String) -> Bool { true }
    }

    private var suiteName = ""
    private var settings: AppSettings!
    private var coordinator: AlertCoordinator!
    private var tracker = ActivityTracker()
    private var cameras: [Camera] = []
    private var camerasAfterRefresh: [Camera] = []
    private var refreshes = 0
    private var inView: Set<String> = []
    /// "camera kind" per alert.
    private var alerts: [String] = []
    private var now = Date(timeIntervalSince1970: 1_000_000)

    override func setUp() async throws {
        suiteName = "AlertCoordinatorTests-\(UUID().uuidString)"
        settings = AppSettings(defaults: try XCTUnwrap(UserDefaults(suiteName: suiteName)), secrets: NoSecrets())
        cameras = [try camera("door"), try camera("yard"), try camera("quiet")]
        coordinator = AlertCoordinator(
            settings: settings,
            camera: { [unowned self] id in self.cameras.first { $0.id == id } },
            refreshCameras: { [unowned self] in
                self.refreshes += 1
                self.cameras += self.camerasAfterRefresh
            },
            isInView: { [unowned self] in self.inView.contains($0) },
            present: { [unowned self] alert, mode in
                XCTAssertEqual(mode, .notification)
                self.alerts.append("\(alert.camera.id) \(alert.kind.rawValue)")
            }
        )
        settings.setAlertMode(.notification, for: ["door", "yard"])
    }

    override func tearDown() async throws {
        UserDefaults().removePersistentDomain(forName: suiteName)
    }

    private func camera(_ id: String) throws -> Camera {
        try JSONDecoder().decode(Camera.self, from: Data(#"{"id":"\#(id)","name":"\#(id)","state":"CONNECTED"}"#.utf8))
    }

    private func send(_ id: String, _ type: String? = "smartDetectZone", _ detected: [String] = [],
                      camera: String? = "door", ended: Bool = false) {
        let event = ProtectEvent(id: id, type: type, cameraID: camera, ended: ended, detected: detected)
        if let detection = tracker.apply(event, now: now) { coordinator.handle(detection) }
    }

    func testOneAlertPerDetection() {
        send("e1")                                  // announced, not classified yet
        XCTAssertEqual(alerts, [])
        send("e1", "smartDetectZone", ["person"])
        send("e1", "smartDetectZone", ["person", "package"])
        send("e1", nil, [], camera: nil, ended: true)
        XCTAssertEqual(alerts, ["door person"])
        send("e2", "smartDetectZone", ["person"])   // somebody else
        XCTAssertEqual(alerts, ["door person", "door person"])
    }

    func testAPartialUpdateThatOnlyNamesTheTypeAlerts() {
        send("e1")
        send("e1", nil, ["person"], camera: nil)
        XCTAssertEqual(alerts, ["door person"])
    }

    func testAnUnclassifiedDetectionIsNotMotion() {
        settings.setAlertKinds([.motion], for: "door")
        send("e1")
        send("e1", "smartDetectZone", ["somethingNew"])
        XCTAssertEqual(alerts, [])
        send("m1", "motion")
        XCTAssertEqual(alerts, ["door motion"])
    }

    func testAChosenTypeNamedLaterStillAlerts() {
        settings.setAlertKinds([.vehicle], for: "door")
        send("e1", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, [])
        send("e1", "smartDetectZone", ["person", "licensePlate"])
        XCTAssertEqual(alerts, ["door vehicle"])
    }

    func testRingSoundAndPackage() {
        settings.setAlertKinds([.ring, .sound, .package], for: "door")
        send("r", "ring", ended: true)              // a ring ends as it starts
        send("s", "smartAudioDetect", ["alrmSmoke"])
        send("p", "smartDetectZone", ["package"])
        XCTAssertEqual(alerts, ["door ring", "door sound", "door package"])
        XCTAssertTrue(settings.hasRung("door"))
        XCTAssertFalse(settings.hasRung("yard"))
    }

    func testTheMostUrgentChosenTypeNamesTheAlert() {
        settings.setAlertKinds([.animal, .vehicle], for: "door")
        send("e1", "smartDetectZone", ["animal", "person", "vehicle"])
        XCTAssertEqual(alerts, ["door vehicle"])
    }

    func testCamerasThatAreOffStayQuiet() {
        send("e1", "smartDetectZone", ["person"], camera: "quiet")
        settings.setAlertMode(.off, for: ["door"])
        send("e2", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, [])
    }

    func testAnEndedDetectionDoesNotComeBack() {
        send("e1", "smartDetectZone", ["person"])
        send("e1", "smartDetectZone", ["person"], ended: true)
        now += 60                                   // the tracker has forgotten it
        send("e1", "smartDetectZone", ["person"], ended: true)
        send("e1", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, ["door person"])
    }

    func testADetectionOutlivingTheTrackerStaysOneAlert() {
        send("e1", "smartDetectZone", ["person"])
        now += ActivityTracker.maximumDuration + 1
        send("e1", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, ["door person"])
    }

    func testWhatHappenedWhilePausedIsNotMadeUpFor() {
        settings.alertsPaused = true
        send("e1", "smartDetectZone", ["person"])
        settings.alertsPaused = false
        send("e1", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, [])
        send("e2", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, ["door person"])
    }

    /// With the panel closed the feed doesn't even run during the pause, so the
    /// first thing heard of the detection is an update after it.
    func testWhatBeganBeforeTheFeedRanIsNotMadeUpFor() {
        tracker.feedStart = now
        var event = ProtectEvent(id: "e1", type: "smartDetectZone", cameraID: "door", detected: ["person"])
        event.startedAt = now.addingTimeInterval(-20)
        for ended in [false, true] {
            event.ended = ended
            if let detection = tracker.apply(event, now: now) { coordinator.handle(detection) }
        }
        XCTAssertEqual(alerts, [])
        event = ProtectEvent(id: "e2", type: "smartDetectZone", cameraID: "door", detected: ["person"])
        event.startedAt = now.addingTimeInterval(1)
        if let detection = tracker.apply(event, now: now.addingTimeInterval(2)) { coordinator.handle(detection) }
        XCTAssertEqual(alerts, ["door person"])
    }

    func testATileInViewIsEnough() {
        inView = ["door"]
        send("e1", "smartDetectZone", ["person"])
        send("e2", "smartDetectZone", ["person"], camera: "yard")
        inView = []                                 // closing the panel is no news
        send("e1", "smartDetectZone", ["person"])
        XCTAssertEqual(alerts, ["yard person"])
    }

    func testAnUnknownCameraIsLookedUpOnce() async throws {
        settings.setAlertMode(.notification, for: ["late"])
        camerasAfterRefresh = [try camera("late")]
        send("e1", "smartDetectZone", ["person"], camera: "late")
        send("e1", "smartDetectZone", ["person"], camera: "late")
        for _ in 0..<50 where alerts.isEmpty { try await Task.sleep(for: .milliseconds(10)) }
        try await Task.sleep(for: .milliseconds(50))
        XCTAssertEqual(alerts, ["late person"])

        settings.setAlertMode(.notification, for: ["gone"])
        refreshes = 0
        send("e2", "smartDetectZone", ["person"], camera: "gone")
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(refreshes, 1)
        for event in ["e2", "e3", "e4"] {
            send(event, "smartDetectZone", ["person"], camera: "gone")
            try await Task.sleep(for: .milliseconds(20))
        }
        XCTAssertEqual(refreshes, 1, "a stream of events is no stream of requests")
        XCTAssertEqual(alerts, ["late person"])
    }
}
