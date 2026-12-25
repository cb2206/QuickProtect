import AppKit
import CoreGraphics

extension Notification.Name {
    /// Starts or ends the wall monitor; the object is the display's UUID.
    static let toggleWallMonitor = Notification.Name("toggleWallMonitor")
}

extension NSScreen {
    /// Identifies the display across restarts and reconnects, unlike its
    /// `CGDirectDisplayID`.
    var displayUUID: String? {
        guard let id = deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID,
              let uuid = CGDisplayCreateUUIDFromDisplayID(id)?.takeRetainedValue() else { return nil }
        return CFUUIDCreateString(nil, uuid) as String?
    }

    /// Never empty: some virtual and very old displays report no name.
    var displayName: String {
        localizedName.isEmpty ? "\(Int(frame.width)) × \(Int(frame.height))" : localizedName
    }

    static func display(uuid: String) -> NSScreen? {
        screens.first { $0.displayUUID == uuid }
    }
}

// MARK: - Wall monitor: the fullscreen grid on a display of its own. It stays
// while other apps are used, keeps the display awake, waits for the display to
// come back when it is unplugged, and resumes at the next launch.

extension AppDelegate {

    func setupWallMonitor() {
        NotificationCenter.default.addObserver(forName: .toggleWallMonitor, object: nil, queue: .main) { [weak self] note in
            let display = note.object as? String
            MainActor.assumeIsolated {
                if let display { self?.toggleWallMonitor(on: display) }
            }
        }
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification,
                                               object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.reconcileWallMonitor() }
        }
        // After launch has settled, like --open-panel.
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in self?.reconcileWallMonitor() }
    }

    /// A display that isn't the wall monitor's, for windows opened meanwhile.
    var screenBesideWallMonitor: NSScreen? {
        NSScreen.screens.first { $0.displayUUID != AppSettings.shared.wallMonitorDisplay }
    }

    func toggleWallMonitor(on display: String) {
        if appState.isWallMonitor, AppSettings.shared.wallMonitorDisplay == display {
            closePanel()
            return
        }
        closePanel()
        AppSettings.shared.wallMonitorDisplay = display
        reconcileWallMonitor()
    }

    /// Brings the wall monitor in line with the setting and the connected displays.
    private func reconcileWallMonitor() {
        guard let display = AppSettings.shared.wallMonitorDisplay, AppSettings.shared.hasCompletedOnboarding else { return }
        guard let screen = NSScreen.display(uuid: display) else {
            if appState.isWallMonitor { closePanel(endingWallMonitor: false) }
            return
        }
        if appState.isWallMonitor {
            panel?.setFrame(screen.frame, display: true)
            return
        }
        closePanel()
        appState.isWallMonitor = true
        service.lastFocusedCameraId = nil
        showPanel()
        guard let panel else {
            appState.isWallMonitor = false
            return
        }
        enterPanelFullscreen(panel, on: screen, animated: false)
        wallMonitorActivity = ProcessInfo.processInfo.beginActivity(
            options: [.userInitiated, .idleDisplaySleepDisabled], reason: "Wall monitor")
    }

    /// Part of `closePanel`.
    func wallMonitorDidClose(ending: Bool) {
        guard appState.isWallMonitor else { return }
        appState.isWallMonitor = false
        if ending { AppSettings.shared.wallMonitorDisplay = nil }
        if let activity = wallMonitorActivity {
            ProcessInfo.processInfo.endActivity(activity)
            wallMonitorActivity = nil
        }
    }

    // MARK: - Menu

    /// "Wall Monitor ▸ <display>", for the status item's menu.
    func makeWallMonitorMenuItem() -> NSMenuItem {
        let item = NSMenuItem(title: String(localized: "Wall Monitor"), action: nil, keyEquivalent: "")
        let submenu = NSMenu()
        for screen in NSScreen.screens {
            guard let display = screen.displayUUID else { continue }
            let entry = NSMenuItem(title: screen.displayName, action: #selector(wallMonitorMenuItemChosen), keyEquivalent: "")
            entry.target = self
            entry.representedObject = display
            entry.state = AppSettings.shared.wallMonitorDisplay == display ? .on : .off
            submenu.addItem(entry)
        }
        // Also the way out while its display is unplugged and not listed.
        if AppSettings.shared.wallMonitorDisplay != nil {
            submenu.addItem(.separator())
            let off = NSMenuItem(title: String(localized: "Turn Off"), action: #selector(endWallMonitor), keyEquivalent: "")
            off.target = self
            submenu.addItem(off)
        }
        item.submenu = submenu
        return item
    }

    @objc private func endWallMonitor() {
        if appState.isWallMonitor { closePanel() }
        AppSettings.shared.wallMonitorDisplay = nil
    }

    @objc private func wallMonitorMenuItemChosen(_ sender: NSMenuItem) {
        if let display = sender.representedObject as? String { toggleWallMonitor(on: display) }
    }
}
