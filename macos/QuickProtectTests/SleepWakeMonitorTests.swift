import AppKit
import XCTest

@MainActor
final class SleepWakeMonitorTests: XCTestCase {

    private let workspace = NotificationCenter()
    private let screens = NotificationCenter()
    private var displayAwake = true
    private var events: [String] = []

    private func makeMonitor() -> SleepWakeMonitor {
        SleepWakeMonitor(workspace: workspace, screens: screens, settleTime: .milliseconds(50),
                         hasAwakeDisplay: { self.displayAwake },
                         onSleep: { self.events.append("sleep") },
                         onWake: { self.events.append("wake") })
    }

    private func settle() async throws { try await Task.sleep(for: .milliseconds(250)) }

    func testSleepIsReportedAtOnceAndWakeOnce() async throws {
        let monitor = makeMonitor()
        workspace.post(name: NSWorkspace.willSleepNotification, object: nil)
        XCTAssertEqual(events, ["sleep"], "before the notification returns: the Mac is about to stop")
        XCTAssertTrue(monitor.isAsleep)

        workspace.post(name: NSWorkspace.didWakeNotification, object: nil)
        workspace.post(name: NSWorkspace.screensDidWakeNotification, object: nil)
        screens.post(name: NSApplication.didChangeScreenParametersNotification, object: nil)
        XCTAssertEqual(events, ["sleep"])
        try await settle()
        XCTAssertEqual(events, ["sleep", "wake"])
        XCTAssertFalse(monitor.isAsleep)
    }

    func testADarkWakeChangesNothing() async throws {
        let monitor = makeMonitor()
        displayAwake = false
        workspace.post(name: NSWorkspace.willSleepNotification, object: nil)
        workspace.post(name: NSWorkspace.didWakeNotification, object: nil)
        try await settle()
        workspace.post(name: NSWorkspace.willSleepNotification, object: nil)
        XCTAssertEqual(events, ["sleep"])

        displayAwake = true
        workspace.post(name: NSWorkspace.screensDidWakeNotification, object: nil)
        try await settle()
        XCTAssertEqual(events, ["sleep", "wake"])
        XCTAssertFalse(monitor.isAsleep)
    }

    func testSleepingAgainCallsOffTheWake() async throws {
        let monitor = makeMonitor()
        workspace.post(name: NSWorkspace.willSleepNotification, object: nil)
        workspace.post(name: NSWorkspace.didWakeNotification, object: nil)
        workspace.post(name: NSWorkspace.willSleepNotification, object: nil)
        try await settle()
        XCTAssertEqual(events, ["sleep"])
        XCTAssertTrue(monitor.isAsleep)
    }

    /// A display going off and on, or a screen plugged in, isn't sleep.
    func testWithoutSleepNothingHappens() async throws {
        let monitor = makeMonitor()
        workspace.post(name: NSWorkspace.screensDidWakeNotification, object: nil)
        screens.post(name: NSApplication.didChangeScreenParametersNotification, object: nil)
        monitor.userIsPresent()
        try await settle()
        XCTAssertEqual(events, [])
    }

    func testAUserWinsOverTheDisplayState() {
        let monitor = makeMonitor()
        displayAwake = false
        workspace.post(name: NSWorkspace.willSleepNotification, object: nil)
        monitor.userIsPresent()
        XCTAssertEqual(events, ["sleep", "wake"])
        XCTAssertFalse(monitor.isAsleep)
    }
}
