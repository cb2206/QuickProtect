import AppKit
import XCTest

/// The live windows of alerts, with a console that has no streams to offer:
/// what opens, where, and when it closes again.
@MainActor
final class LiveAlertManagerTests: XCTestCase {

    private final class NoSecrets: SecretStoring {
        func get(_ account: String) -> String? { nil }
        func set(_ value: String, account: String) -> Bool { true }
        func remove(_ account: String) -> Bool { true }
    }

    private var suiteName = ""
    private var settings: AppSettings!
    private var service: ProtectService!
    private var manager: LiveAlertManager!
    private var now = Date(timeIntervalSince1970: 1_000_000)
    private var pointer = NSPoint(x: -10_000, y: -10_000)
    private var area = NSRect.zero

    // No super calls: see AppSettingsTests.
    override func setUp() async throws {
        suiteName = "LiveAlertManagerTests-\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suiteName))
        settings = AppSettings(defaults: defaults, secrets: NoSecrets())
        // No address: a stream request fails without a connection.
        let site = settings.sites[0]
        service = ProtectService(settings: site, siteID: site.id,
                                 certificateStore: CertificateTrust.Store(defaults: defaults))
        area = try XCTUnwrap(NSScreen.main ?? NSScreen.screens.first).visibleFrame
        settings.alertWindowWidth = 200
        manager = LiveAlertManager(settings: settings, now: { [unowned self] in self.now },
                                   pointer: { [unowned self] in self.pointer }, area: { [unowned self] in self.area })
    }

    override func tearDown() async throws {
        manager.closeAll()
        UserDefaults().removePersistentDomain(forName: suiteName)
    }

    private func alert(_ camera: String, _ event: String = "e", kind: ActivityKind = .person,
                       state: String = "CONNECTED") throws -> CameraAlert {
        let json = #"{"id":"\#(camera)","name":"\#(camera)","state":"\#(state)"}"#
        return CameraAlert(eventID: event, camera: try JSONDecoder().decode(Camera.self, from: Data(json.utf8)),
                           kind: kind, startedAt: now)
    }

    private func pass(_ seconds: TimeInterval) {
        now += seconds
        manager.closeExpired()
    }

    private func end(_ camera: String, _ event: String = "e") {
        manager.hear(CameraDetection(eventID: event, cameraID: camera, kinds: [.person], phase: .ended))
    }

    func testOpensInTheCornerAndClosesAfterTheDetection() throws {
        XCTAssertTrue(manager.show(try alert("door"), service: service))
        let panel = try XCTUnwrap(manager.panel(for: "door"))
        XCTAssertTrue(panel.isVisible)
        XCTAssertEqual(panel.frame.maxX, area.maxX - AlertCorner.margin)
        XCTAssertEqual(panel.frame.minY, area.minY + AlertCorner.margin)

        pass(60)
        XCTAssertEqual(manager.openCameras, ["door"])
        end("door")
        pass(9)
        XCTAssertEqual(manager.openCameras, ["door"])
        pass(1)
        XCTAssertEqual(manager.openCameras, [])
        XCTAssertFalse(panel.isVisible)
        XCTAssertEqual(settings.pinnedCameras(), [], "an alert leaves no pinned window behind")
    }

    func testASecondDetectionKeepsTheWindowInsteadOfOpeningAnother() throws {
        XCTAssertTrue(manager.show(try alert("door", "e1"), service: service))
        end("door", "e1")
        now += 15
        XCTAssertFalse(manager.show(try alert("door", "e2", kind: .ring), service: service))
        pass(10)
        XCTAssertEqual(manager.openCameras, ["door"])
        pass(10)
        XCTAssertEqual(manager.openCameras, [])
    }

    func testThePointerHoldsAWindowButNotForever() throws {
        manager.show(try alert("door"), service: service)
        end("door")
        let frame = try XCTUnwrap(manager.panel(for: "door")).frame
        pointer = NSPoint(x: frame.midX, y: frame.midY)
        pass(LiveAlertTiming.minimum + LiveAlertTiming.pointerHold - 1)
        XCTAssertEqual(manager.openCameras, ["door"])
        pass(1)
        XCTAssertEqual(manager.openCameras, [])
    }

    func testAnAlertAfterTheEndOfItsDetectionClosesSoon() throws {
        end("door")
        manager.show(try alert("door"), service: service)
        pass(LiveAlertTiming.minimum)
        XCTAssertEqual(manager.openCameras, [])
    }

    func testTheOldestWindowMakesRoom() throws {
        for camera in ["a", "b", "c", "d", "e"] { manager.show(try alert(camera), service: service) }
        XCTAssertEqual(manager.openCameras, ["b", "c", "d", "e"])
        let corner = try XCTUnwrap(manager.panel(for: "b")).frame
        XCTAssertEqual(corner.minY, area.minY + AlertCorner.margin)
    }

    func testOthersMoveUpAndAMovedWindowStaysWhereItIs() throws {
        for camera in ["a", "b", "c"] { manager.show(try alert(camera), service: service) }
        let moved = try XCTUnwrap(manager.panel(for: "b"))
        moved.setFrameOrigin(NSPoint(x: area.minX + 40, y: area.minY + 200))
        let place = moved.frame
        manager.close("a")
        XCTAssertEqual(moved.frame, place)
        XCTAssertEqual(try XCTUnwrap(manager.panel(for: "c")).frame.minY, area.minY + AlertCorner.margin)
    }

    /// Neither the label nor the still image may keep the window from moving.
    func testTheWindowDragsFromItsLabelAndItsStillImage() throws {
        settings.alertWindowWidth = 400
        manager.show(try alert("door"), service: service)
        manager.setPlaceholder(NSImage(size: NSSize(width: 640, height: 360), flipped: false) { rect in
            NSColor.gray.setFill()
            rect.fill()
            return true
        }, for: "door")
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        let panel = try XCTUnwrap(manager.panel(for: "door") as? PinnedPanel)
        for point in [NSPoint(x: 30, y: panel.frame.height - 18), NSPoint(x: 60, y: 40)] {
            XCTAssertTrue(panel.startsDrag(at: point), "\(point)")
        }
    }

    func testTheUsersSizeIsUsedForTheNextWindow() throws {
        manager.show(try alert("door"), service: service)
        let panel = try XCTUnwrap(manager.panel(for: "door"))
        panel.setFrame(NSRect(origin: panel.frame.origin, size: NSSize(width: 320, height: 180)), display: false)
        manager.close("door")
        manager.show(try alert("yard"), service: service)
        XCTAssertEqual(try XCTUnwrap(manager.panel(for: "yard")).frame.width, 320)
    }

    func testWindowsDoNotFollowTheMainScreen() throws {
        manager.show(try alert("door"), service: service)
        let frame = try XCTUnwrap(manager.panel(for: "door")).frame
        area = area.insetBy(dx: 50, dy: 50)   // another screen became the main one
        manager.arrange()
        XCTAssertEqual(try XCTUnwrap(manager.panel(for: "door")).frame, frame)
        try XCTUnwrap(manager.panel(for: "door")).setFrameOrigin(NSPoint(x: area.minX + 40, y: area.minY + 200))
        manager.screensChanged()
        XCTAssertEqual(try XCTUnwrap(manager.panel(for: "door")).frame.maxX, area.maxX - AlertCorner.margin)
    }

    func testClosingBySiteAndByChoice() throws {
        manager.show(try alert("a"), service: service)
        manager.show(try alert("b"), service: service)
        manager.closeAll(siteID: "another site")
        manager.closeAll { $0 == "b" }
        XCTAssertEqual(manager.openCameras, ["b"])
        manager.closeAll(siteID: service.siteID)
        XCTAssertEqual(manager.openCameras, [])
    }

    func testChoicesAreKept() throws {
        XCTAssertEqual(settings.alertCorner, .bottomRight)
        settings.alertCorner = .topLeft
        settings.setAlertMode(.liveVideo, for: ["door"])
        let again = AppSettings(defaults: try XCTUnwrap(UserDefaults(suiteName: suiteName)), secrets: NoSecrets())
        XCTAssertEqual(again.alertCorner, .topLeft)
        XCTAssertEqual(again.alertWindowWidth, 200)
        XCTAssertEqual(again.alertMode(for: "door"), .liveVideo)
        XCTAssertTrue(again.usesAlertMode(.liveVideo))
        XCTAssertFalse(again.usesAlertMode(.notification))
    }
}
