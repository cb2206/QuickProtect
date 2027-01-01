import AppKit
import SwiftUI
import XCTest

/// Stands in for the app's certificate alert, which needs the Settings window
/// and is not part of the test bundle.
@MainActor
enum CertificateReviewAlert {
    static func present(service: ProtectService) {}
}

/// The floating camera window itself: where it opens, and which clicks reach
/// its controls. Uses a scratch defaults suite and an in-memory secret store;
/// its camera is offline, so nothing connects.
@MainActor
final class PinnedWindowTests: XCTestCase {

    private final class InMemorySecretStore: SecretStoring {
        var values: [String: String] = [:]
        func get(_ account: String) -> String? { values[account] }
        func set(_ value: String, account: String) -> Bool { values[account] = value; return true }
        func remove(_ account: String) -> Bool { values.removeValue(forKey: account) != nil }
    }

    private var suiteName: String!
    private var defaults: UserDefaults!
    private var settings: AppSettings!

    // No super calls: see AppSettingsTests.
    override func setUp() async throws {
        try await MainActor.run {
            suiteName = "com.cb.quickprotect.tests.\(UUID().uuidString)"
            defaults = try XCTUnwrap(UserDefaults(suiteName: suiteName))
            settings = AppSettings(defaults: defaults, secrets: InMemorySecretStore())
        }
    }

    override func tearDown() async throws {
        await MainActor.run { defaults.removePersistentDomain(forName: suiteName) }
    }

    private let camera = Camera(id: "cam1", name: "Front Door", state: "DISCONNECTED", channels: [])

    private func makeController() -> PinnedCameraController {
        PinnedCameraController(
            camera: camera, service: ProtectService(settings: settings.sites[0]), settings: settings,
            cascadeIndex: 0, onClose: { _ in })
    }

    // MARK: - Frame

    /// A frame of the given size that fits the screen the tests run on.
    private func frame(width: CGFloat, height: CGFloat) throws -> NSRect {
        let area = try XCTUnwrap(NSScreen.main ?? NSScreen.screens.first).visibleFrame
        return NSRect(x: area.minX + 40, y: area.minY + 40, width: width, height: height)
    }

    /// Installing the SwiftUI content used to shrink the window to its minimum,
    /// and showing it then saved that over the user's frame.
    func testRestoredWindowKeepsItsFrame() throws {
        let saved = try frame(width: 640, height: 360)
        settings.setPinned(camera.id, frame: saved)
        let controller = makeController()
        XCTAssertEqual(controller.panel.frame, saved)
        controller.show()
        defer { controller.teardown() }
        XCTAssertEqual(controller.panel.frame, saved)
        XCTAssertEqual(settings.pinnedCameras(), [PinnedCameraState(cameraId: camera.id, frame: saved)])
    }

    func testFreshWindowOpensAtTheDefaultSize() {
        settings.setPinned(camera.id)
        let controller = makeController()
        defer { controller.teardown() }
        XCTAssertEqual(controller.panel.frame.size,
                       PinnedWindowGeometry.defaultSize(aspectRatio: PinnedWindowGeometry.fallbackAspect))
    }

    func testUnpinnedWindowReopensWhereItWas() throws {
        let moved = try frame(width: 480, height: 270)
        settings.setPinned(camera.id)
        let first = makeController()
        first.show()
        first.panel.setFrame(moved, display: false)
        settings.removePinned(camera.id)
        first.teardown()
        XCTAssertTrue(settings.pinnedCameras().isEmpty)

        settings.setPinned(camera.id)
        let second = makeController()
        defer { second.teardown() }
        XCTAssertEqual(second.panel.frame, moved)
    }

    // MARK: - Waiting for the console

    /// Decides whether the app asks for cameras with the panel closed.
    func testAPinnedCameraWithoutAWindowIsMissing() {
        let hub = ProtectHub(settings: settings)
        let manager = PinnedWindowManager(hub: hub, settings: settings)
        XCTAssertFalse(manager.hasMissingWindows)

        settings.setPinned(camera.id)
        XCTAssertTrue(manager.hasMissingWindows, "pinned earlier, its site hasn't answered")

        var listed = camera
        listed.siteID = settings.sites[0].id
        manager.pin(listed)
        XCTAssertFalse(manager.hasMissingWindows)

        manager.unpin(camera.id)
        XCTAssertFalse(manager.hasMissingWindows)
    }

    // MARK: - Clicks

    private static let windowSize = NSSize(width: 640, height: 360)

    /// The window's view in its panel, without a stream.
    @MainActor
    private final class Fixture {
        let panel: PinnedPanel
        let stream = PinnedStreamState()
        private(set) var clicked: [String] = []

        init() {
            let frame = NSRect(origin: NSPoint(x: 100, y: 100), size: PinnedWindowTests.windowSize)
            panel = PinnedPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel, .resizable],
                                backing: .buffered, defer: false)
            panel.isReleasedWhenClosed = false
            // The real pointer must not show or hide the toolbar meanwhile.
            panel.ignoresMouseEvents = true
            panel.install(PinnedHostingView(rootView: PinnedCameraView(
                client: RTSPClient(), stream: stream, cameraName: "Front Door",
                onReconnect: { [weak self] in self?.clicked.append("reconnect") },
                onReviewCertificate: { [weak self] in self?.clicked.append("review") },
                onClose: { [weak self] in self?.clicked.append("close") })))
            panel.orderFrontRegardless()
            settle()
        }

        /// Lets SwiftUI apply state changes and lay out.
        func settle() { RunLoop.main.run(until: Date().addingTimeInterval(0.3)) }

        /// The pointer enters the window, which shows the toolbar. On a busy
        /// machine that can take more than one settling.
        func hover() throws {
            for _ in 0..<10 {
                try enter()
                if !panel.startsDrag(at: PinnedWindowTests.closeButton) { return }
            }
        }

        private func enter() throws {
            let host = try XCTUnwrap(panel.contentView)
            for area in host.trackingAreas {
                let event = try XCTUnwrap(NSEvent.enterExitEvent(
                    with: .mouseEntered, location: NSPoint(x: 320, y: 180), modifierFlags: [],
                    timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: panel.windowNumber, context: nil,
                    eventNumber: 0, trackingNumber: Int(bitPattern: Unmanaged.passUnretained(area).toOpaque()),
                    userData: nil))
                host.mouseEntered(with: event)
            }
            settle()
        }

        func send(_ type: NSEvent.EventType, at point: NSPoint) throws {
            let event = try XCTUnwrap(NSEvent.mouseEvent(
                with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                windowNumber: panel.windowNumber, context: nil, eventNumber: 1, clickCount: 1, pressure: 1))
            NSApplication.shared.sendEvent(event)
        }

        /// Clicks unless the click would move the window instead.
        func click(at point: NSPoint) throws {
            guard !panel.startsDrag(at: point) else { return }
            try send(.leftMouseDown, at: point)
            try send(.leftMouseUp, at: point)
            settle()
        }
    }

    // Window coordinates (origin bottom left) in the 640x360 window.
    private static let closeButton = NSPoint(x: 618, y: 338)
    private var closeButton: NSPoint { Self.closeButton }
    private let snapshotButton = NSPoint(x: 593, y: 338)
    private let grip = NSPoint(x: 624, y: 16)
    private let nameLabel = NSPoint(x: 40, y: 340)
    private let middle = NSPoint(x: 320, y: 180)

    /// The reported bug: clicks were tested at the vertically mirrored point,
    /// so the toolbar's moved the window and the corners opposite did nothing.
    func testToolbarTakesItsClicksAndTheVideoDrags() throws {
        let window = Fixture()
        defer { window.panel.orderOut(nil) }
        try window.hover()
        for control in [closeButton, snapshotButton, grip] {
            XCTAssertFalse(window.panel.startsDrag(at: control), "\(control)")
        }
        let mirrored = NSPoint(x: snapshotButton.x, y: Self.windowSize.height - snapshotButton.y)
        for video in [middle, nameLabel, mirrored] {
            XCTAssertTrue(window.panel.startsDrag(at: video), "\(video)")
        }
    }

    /// The window must not need focus first. A simulated click skips AppKit's
    /// own first-click rule, so what that rule asks for is checked directly.
    func testButtonWorksWithoutFocus() throws {
        let window = Fixture()
        defer { window.panel.orderOut(nil) }
        try window.hover()
        XCTAssertFalse(window.panel.isKeyWindow)
        XCTAssertEqual(window.panel.contentView?.acceptsFirstMouse(for: nil), true)
        try window.click(at: closeButton)
        XCTAssertEqual(window.clicked, ["close"])
    }

    func testFailedWindowDragsAndItsButtonWorks() throws {
        let window = Fixture()
        defer { window.panel.orderOut(nil) }
        window.stream.isFailed = true
        window.settle()
        // The button sits on the center line; its height depends on the texts.
        let center = stride(from: 20, through: 340, by: 4).map { NSPoint(x: 320, y: $0) }
        let button = center.filter { !window.panel.startsDrag(at: $0) }
        XCTAssertFalse(button.isEmpty)
        XCTAssertLessThan(button.count, 10, "only the button may keep the window from moving")
        for beside in [NSPoint(x: 40, y: 180), NSPoint(x: 600, y: 180), NSPoint(x: 320, y: 40), NSPoint(x: 320, y: 320)] {
            XCTAssertTrue(window.panel.startsDrag(at: beside), "\(beside)")
        }
        try window.click(at: button[button.count / 2])
        XCTAssertEqual(window.clicked, ["reconnect"])

        window.stream.certificateChanged = true
        window.settle()
        let review = center.filter { !window.panel.startsDrag(at: $0) }
        XCTAssertFalse(review.isEmpty)
        try window.click(at: review[review.count / 2])
        XCTAssertEqual(window.clicked, ["reconnect", "review"])
    }

    /// A window move keeps its mouse-down from the views, so its drag events
    /// reach the grip when that took the previous one. They must not resize.
    func testDragAfterAResizeLeavesTheSizeAlone() throws {
        let window = Fixture()
        defer { window.panel.orderOut(nil) }
        try window.hover()
        try window.send(.leftMouseDown, at: grip)
        try window.send(.leftMouseUp, at: grip)
        // A resize would go back to the corner from before this move.
        window.panel.setFrameOrigin(NSPoint(x: window.panel.frame.minX + 250, y: window.panel.frame.minY + 50))
        let moved = window.panel.frame
        try window.send(.leftMouseDragged, at: middle)
        XCTAssertEqual(window.panel.frame, moved)
    }
}
