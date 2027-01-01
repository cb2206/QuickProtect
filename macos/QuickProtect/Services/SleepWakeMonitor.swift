import AppKit
import CoreGraphics

/// Tells when streams should stop for the Mac's sleep and when it is worth
/// connecting again. macOS also wakes by itself, for a few seconds and with the
/// display off (maintenance, "dark wake"), often many times a night; nobody is
/// watching then, so the pause lasts until a display is on.
@MainActor
final class SleepWakeMonitor: NSObject {
    /// From the announcement of sleep until a display is on again.
    private(set) var isAsleep = false

    private let onSleep: @MainActor () -> Void
    private let onWake: @MainActor () -> Void
    private let hasAwakeDisplay: @MainActor () -> Bool
    private let settleTime: Duration
    private var check: Task<Void, Never>?

    /// `settleTime` joins the handful of notifications one wake produces.
    /// `workspace`, `screens` and `hasAwakeDisplay` are replaced by tests.
    init(workspace: NotificationCenter = NSWorkspace.shared.notificationCenter,
         screens: NotificationCenter = .default,
         settleTime: Duration = .milliseconds(1500),
         hasAwakeDisplay: @escaping @MainActor () -> Bool = SleepWakeMonitor.isAnyDisplayAwake,
         onSleep: @escaping @MainActor () -> Void,
         onWake: @escaping @MainActor () -> Void) {
        self.onSleep = onSleep
        self.onWake = onWake
        self.hasAwakeDisplay = hasAwakeDisplay
        self.settleTime = settleTime
        super.init()
        // Selector-based: delivered synchronously on the main thread, where
        // AppKit posts these, so the work is done before the Mac sleeps.
        workspace.addObserver(self, selector: #selector(willSleep),
                              name: NSWorkspace.willSleepNotification, object: nil)
        for name in [NSWorkspace.didWakeNotification, NSWorkspace.screensDidWakeNotification] {
            workspace.addObserver(self, selector: #selector(mayBeAwake), name: name, object: nil)
        }
        // A display that comes back only after the Mac did (lid, dock).
        screens.addObserver(self, selector: #selector(mayBeAwake),
                            name: NSApplication.didChangeScreenParametersNotification, object: nil)
    }

    @objc private func willSleep() {
        check?.cancel()
        check = nil
        guard !isAsleep else { return }
        isAsleep = true
        onSleep()
    }

    @objc private func mayBeAwake() {
        guard isAsleep else { return }
        check?.cancel()
        check = Task { [weak self, settleTime] in
            do {
                try await Task.sleep(for: settleTime)
            } catch {
                return  // another notification, or sleep again
            }
            guard let self, !Task.isCancelled else { return }
            if self.hasAwakeDisplay() {
                self.wake()
            } else {
                RTSPClient.log("[Sleep] awake with every display off — staying paused")
            }
        }
    }

    /// Someone is using the app, whatever the displays say.
    func userIsPresent() {
        if isAsleep { wake() }
    }

    private func wake() {
        check?.cancel()
        check = nil
        isAsleep = false
        onWake()
    }

    static func isAnyDisplayAwake() -> Bool {
        var count: UInt32 = 0
        guard CGGetOnlineDisplayList(0, nil, &count) == .success, count > 0 else { return false }
        var displays = [CGDirectDisplayID](repeating: 0, count: Int(count))
        guard CGGetOnlineDisplayList(count, &displays, &count) == .success else { return false }
        return displays.prefix(Int(count)).contains { CGDisplayIsAsleep($0) == 0 }
    }
}
