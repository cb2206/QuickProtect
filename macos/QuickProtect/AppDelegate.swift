import AppKit
import Combine
import SwiftUI

extension Notification.Name {
    static let closeCameraPanel = Notification.Name("closeCameraPanel")
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate {

    private var statusItem: NSStatusItem?
    private var panel: NSPanel?
    private var settingsWindow: NSWindow?
    private var onboardingWindow: NSWindow?
    private var promoWindow: NSWindow?
    private var updateSubscription: AnyCancellable?
    private var connectionSettingsSubscription: AnyCancellable?
    private var connectionRefetchSubscription: AnyCancellable?
    /// Sites whose address or API key changed since the last debounced refetch.
    private var pendingConnectionChanges: Set<String> = []
    private var appearanceSubscription: AnyCancellable?
    private var keepPanelOpenSubscription: AnyCancellable?
    private var panelAlwaysOnTopSubscription: AnyCancellable?
    /// Pending deferred stream teardown while the keep-alive grace period runs
    /// (see `scheduleStreamTeardown`). Cancelled when the panel reopens in time.
    private var streamTeardownWork: DispatchWorkItem?
    private var clickMonitor: Any?
    private var appSwitchObserver: NSObjectProtocol?
    private var sleepObserver: NSObjectProtocol?
    private var wakeObserver: NSObjectProtocol?
    private var screenWakeObserver: NSObjectProtocol?
    private var wakeWorkItem: DispatchWorkItem?
    private var didSystemSleep = false
    private var savedPanelFrame: NSRect?
    private var savedPanelLevel: NSWindow.Level?
    /// True while leaving fullscreen animates the panel back to its frame:
    /// the intermediate frames are not the user's placement and aren't saved.
    private var isRestoringPanelFrame = false
    /// State shared with the SwiftUI views (fullscreen flag, pinned windows).
    let appState = AppState()
    var isInTrueFullscreen: Bool { appState.isInTrueFullscreen }

    /// Every configured site's service, merged for the panel.
    let service = ProtectHub()
    let updateChecker = UpdateChecker()
    /// Owned here (not by the SwiftUI tree) so closePanel() can disconnect
    /// streams deterministically before the view hierarchy is destroyed.
    let clientManager = RTSPClientManager()
    /// Owns pinned always-on-top camera windows. Their streams are independent
    /// of the popover's, so they keep running while the popover is closed.
    private(set) lazy var pinnedWindows = PinnedWindowManager(hub: service)
    /// Opens and closes pinned windows on the detections the user chose.
    private var detectionPopUps: DetectionPopUpCoordinator?

    // MARK: - Lifecycle

    func applicationDidFinishLaunching(_ notification: Notification) {
        // macOS 26 attaches its AutoFill heuristic (a SafariPlatformSupport
        // remote view) to every plain NSTextField. When that XPC service
        // idle-exits, a stale ViewBridge observer survives and aborts the app
        // on the next makeKeyAndOrderFront (NSRemoteView assertion in
        // containingWindowWillOrderOnScreen). No field here wants
        // password/one-time-code autofill, so disable the heuristic wholesale.
        // Undocumented but established key (used by Ghostty among others).
        UserDefaults.standard.register(defaults: ["NSAutoFillHeuristicControllerEnabled": false])
        // Video streams pin under the configured controller identity — the
        // same key the HTTPS API uses (see CertificateTrust).
        // The Design setting for everything AppKit draws itself (alerts, open
        // panels, menus); SwiftUI windows inherit it from the app. Emits the
        // stored value right away, so it applies before any window opens.
        appearanceSubscription = AppSettings.shared.$appearance
            .removeDuplicates()
            .sink { NSApp.appearance = $0.nsAppearance }
        // "Keep the panel open" applies to an open panel at once. @Published
        // emits before storing, so the closure works from the emitted value.
        keepPanelOpenSubscription = AppSettings.shared.$keepPanelOpen
            .removeDuplicates()
            .dropFirst()
            .sink { [weak self] keepOpen in self?.applyKeepPanelOpen(keepOpen) }
        panelAlwaysOnTopSubscription = AppSettings.shared.$panelAlwaysOnTop
            .removeDuplicates()
            .dropFirst()
            .sink { [weak self] alwaysOnTop in self?.applyPanelAlwaysOnTop(alwaysOnTop) }
        setupStatusBar()
        setupGlobalHotkey()
        // Observers are delivered on the main queue (`queue: .main`), which the
        // compiler cannot see — hence assumeIsolated in each body.
        NotificationCenter.default.addObserver(forName: .closeCameraPanel, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.closePanel() }
        }
        NotificationCenter.default.addObserver(forName: .enterTrueFullscreen, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.enterPanelFullscreen() }
        }
        NotificationCenter.default.addObserver(forName: .exitTrueFullscreen, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.exitPanelFullscreen() }
        }
        NotificationCenter.default.addObserver(forName: .layoutProfileChanged, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.applyProfilePanelSize() }
        }
        #if DEBUG
        // Testing affordance: pretend the controller's certificate changed by
        // pinning a key it can't present, so the next connection is rejected
        // and the certificate card / review flow can be exercised. Trusting
        // the "new" (real) key from the card restores a working pin.
        if CommandLine.arguments.contains("--simulate-certificate-change"),
           let pinKey = AppSettings.shared.sites.first.flatMap({ ControllerAddress.parse($0.ipAddress) })?.pinKey {
            let store = CertificateTrust.Store()
            store.setPending(nil, host: pinKey)
            store.setPinned(String(repeating: "0", count: 64), host: pinKey)
        }
        #endif
        // Instantiate before the first fetch so the manager's camera-list
        // subscription is in place to restore persisted pins when cameras load.
        appState.pinnedWindows = pinnedWindows
        detectionPopUps = DetectionPopUpCoordinator(
            hub: service,
            windows: pinnedWindows,
            bringPanelToFront: { [weak self] camera in
                self?.handleDetectionOnPanel(camera) ?? false
            },
            clearPanelAlert: { [weak self] cameraID in
                self?.appState.alertingCameraIDs.remove(cameraID)
            }
        )
        installSleepWakeObservers()
        let s = AppSettings.shared
        if s.sites.contains(where: \.isConfigured) {
            Task { await service.fetchCameras() }
        } else {
            RTSPClient.log("[API] no initial fetch: no site has both an address and an API key")
        }
        // A controller/API-key change invalidates live streams and any pending
        // keep-alive grace — stale clients would keep talking to the old host.
        // @Published emits before the new value is stored, so the teardown
        // still addresses the old controller and its allocations are released
        // there. The fields update on every keystroke; the refetch against the
        // new connection waits until typing settles.
        let connectionChanges = service.connectionWillChange.share()
        connectionSettingsSubscription = connectionChanges
            .sink { [weak self] siteID in
                self?.pendingConnectionChanges.insert(siteID)
                self?.teardownStreamsNow()
                self?.pinnedWindows.suspendForConnectionChange(siteID: siteID)
            }
        connectionRefetchSubscription = connectionChanges
            .debounce(for: .milliseconds(800), scheduler: RunLoop.main)
            .sink { [weak self] _ in
                guard let self else { return }
                // Every site edited during the debounce window, not just the last.
                let changed = self.pendingConnectionChanges
                self.pendingConnectionChanges.removeAll()
                Task {
                    for siteID in changed {
                        await self.service.refetchForNewConnection(siteID: siteID)
                        self.pinnedWindows.resumeAfterConnectionChange(siteID: siteID)
                    }
                }
            }
        if !s.hasCompletedOnboarding {
            showOnboarding()
        } else {
            promptAutoStartIfNeeded()
            showAppStorePromoIfFirstTime()
        }
        updateChecker.startPeriodicChecks()
        observeUpdatesForAppStorePromo()
        // Debug/testing affordance (parity with the .NET port's --open-panel):
        // open the camera panel right after launch so a scripted run streams
        // without anyone clicking the menu bar item.
        if CommandLine.arguments.contains("--open-panel") {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in self?.showPanel() }
        }
        #if DEBUG
        if CommandLine.arguments.contains("--bench-cycle") { runBenchCycle() }
        #endif
    }

    func applicationWillTerminate(_ notification: Notification) {
        // Release camera streams (RTSP TEARDOWN + server-side DELETE) so the
        // controller doesn't keep sessions alive against a dead process. The
        // keep-alive grace doesn't apply on quit — flush it immediately.
        closePanel()
        teardownStreamsNow()
        // Pinned windows hold their own streams — tear them down too. Their
        // persistence is kept so they reopen on next launch.
        pinnedWindows.closeAll()
        // The DELETEs run asynchronously; wait a bounded moment for them to
        // reach the controller before the process exits (returns early once
        // they're all done).
        service.waitForStreamReleases(timeout: 1.0)
    }

    private func promptAutoStartIfNeeded() {
        let s = AppSettings.shared
        guard !s.hasShownAutoStartPrompt else { return }
        s.hasShownAutoStartPrompt = true

        let alert = NSAlert()
        alert.messageText = String(localized: "Start QuickProtect at Login?")
        alert.informativeText = String(localized: "QuickProtect can start automatically when you log in so your cameras are always one click away.")
        alert.alertStyle = .informational
        alert.addButton(withTitle: String(localized: "Enable"))
        alert.addButton(withTitle: String(localized: "Not Now"))

        // Show as a floating alert (app is .accessory so there's no dock icon)
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        let response = alert.runModal()
        NSApp.setActivationPolicy(.accessory)

        if response == .alertFirstButtonReturn {
            s.launchAtLogin = true
        }
    }

    func setupGlobalHotkey() {
        HotkeyManager.shared.onHotkey = { [weak self] in
            self?.togglePanel()
        }
        HotkeyManager.shared.registerFromSettings()
    }

    // MARK: - Status bar

    private func setupStatusBar() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        guard let button = statusItem?.button else { return }
        let img = Self.makeApertureTemplate(size: 18)
        img.accessibilityDescription = "QuickProtect"
        button.image = img
        button.action = #selector(handleStatusBarClick)
        button.sendAction(on: [.leftMouseUp, .rightMouseUp])
        button.target = self
    }

    /// Draws the Aurora aperture mark (outer ring + quick-shutter top arc + inner lens)
    /// as a template NSImage so the system tints it for light/dark menu bars.
    private static func makeApertureTemplate(size: CGFloat) -> NSImage {
        let img = NSImage(size: NSSize(width: size, height: size), flipped: false) { rect in
            NSColor.black.setStroke()
            NSColor.black.setFill()
            let inset = max(1.0, size * 0.10)
            let bounds = rect.insetBy(dx: inset, dy: inset)
            let line = max(1.0, size * 0.10)

            // Outer ring
            let ring = NSBezierPath(ovalIn: bounds)
            ring.lineWidth = line
            ring.stroke()

            // Inner lens (filled)
            let lensR = bounds.width * 0.22
            let center = NSPoint(x: bounds.midX, y: bounds.midY)
            let lens = NSBezierPath(ovalIn: NSRect(
                x: center.x - lensR, y: center.y - lensR,
                width: lensR * 2, height: lensR * 2
            ))
            lens.fill()

            // Top-right quick-shutter arc (thicker stroke)
            let arc = NSBezierPath()
            arc.lineWidth = line * 1.7
            arc.lineCapStyle = .round
            arc.appendArc(
                withCenter: center,
                radius: bounds.width / 2,
                startAngle: 90,   // top
                endAngle: 40,     // sweeps to upper-right
                clockwise: true
            )
            arc.stroke()
            return true
        }
        img.isTemplate = true
        return img
    }

    // MARK: - Click handling

    @objc private func handleStatusBarClick(_ sender: NSStatusBarButton) {
        guard let event = NSApp.currentEvent else { return }
        if event.type == .rightMouseUp {
            showContextMenu()
        } else {
            togglePanel()
        }
    }

    @objc private func togglePanel() {
        if let p = panel, p.isVisible {
            closePanel()
        } else {
            showPanel()
        }
    }

    private func showContextMenu() {
        // A kept-open panel is meant to stay up; the menu opens above it.
        if !AppSettings.shared.keepPanelOpen { closePanel() }

        let menu = NSMenu()

        let settingsItem = NSMenuItem(title: String(localized: "Settings…"), action: #selector(openSettingsFromMenu), keyEquivalent: ",")
        settingsItem.target = self
        menu.addItem(settingsItem)

        let pauseItem = NSMenuItem(title: String(localized: "Pause Detection Pop-ups"),
                                   action: #selector(togglePopUpsPaused), keyEquivalent: "")
        pauseItem.target = self
        pauseItem.state = AppSettings.shared.popUpsPaused ? .on : .off
        menu.addItem(pauseItem)

        menu.addItem(.separator())

        let quitItem = NSMenuItem(title: String(localized: "Quit QuickProtect"), action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        menu.addItem(quitItem)

        statusItem?.menu = menu
        statusItem?.button?.performClick(nil)
        statusItem?.menu = nil
    }

    @objc private func togglePopUpsPaused() {
        AppSettings.shared.popUpsPaused.toggle()
    }

    @objc private func openSettingsFromMenu() {
        openSettings()
    }

    // MARK: - Camera panel (resizable, anchored to status bar)

    private func showPanel() {
        guard statusItem?.button != nil else { return }
        RTSPClient.log("[Panel] open (keep-alive pending=\(streamTeardownWork != nil))")

        // Reopening within the keep-alive grace reuses the still-connected
        // streams: cancel their pending teardown, and the fresh tiles attach to
        // the live clients via RTSPClientManager (hasFrame → instant video).
        // Resuming render replays each client's buffered GOP so the picture is
        // live immediately (no-op when nothing was paused).
        streamTeardownWork?.cancel()
        streamTeardownWork = nil
        clientManager.setRenderPaused(false)

        if panel == nil {
            let size = savedPanelSize()
            let content = PopoverContentView(service: service, clientManager: clientManager) { [weak self] in
                self?.openSettings()
            }
            let hostingController = NSHostingController(rootView: content.environment(\.appState, appState))

            let p = NSPanel(
                contentRect: NSRect(origin: .zero, size: size),
                styleMask: [.titled, .closable, .resizable, .nonactivatingPanel, .fullSizeContentView],
                backing: .buffered,
                defer: false
            )
            p.titlebarAppearsTransparent = true
            p.titleVisibility = .hidden
            p.isMovableByWindowBackground = false
            p.hidesOnDeactivate = false
            p.level = PanelPlacement.level(
                keepOpen: AppSettings.shared.keepPanelOpen,
                alwaysOnTop: AppSettings.shared.panelAlwaysOnTop
            )
            p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
            p.isOpaque = false
            p.backgroundColor = NSColor(white: 0.07, alpha: 0.98)
            p.contentViewController = hostingController
            p.delegate = self
            p.minSize = NSSize(width: 400, height: 300)
            panel = p
        }

        // Restore saved size (may differ from creation size if panel was reused)
        let size = savedPanelSize()
        panel?.setContentSize(size)

        placePanel()

        service.isPopoverOpen = true
        // A sheet still attached from a previous presentation is hosted in a
        // ViewBridge remote view; ordering the window on screen with a stale
        // one raises inside -[NSRemoteView containingWindowWillOrderOnScreen:]
        // and aborts (crash 2026-08-09). End sheets before the window shows.
        if let p = panel {
            for sheet in p.sheets { p.endSheet(sheet) }
        }
        panel?.makeKeyAndOrderFront(nil)

        updateDismissalMonitors(keepOpen: AppSettings.shared.keepPanelOpen)
        updateSettingsWindowLevel()

        Task { await service.fetchCameras() }
    }

    /// Installs the popover-style dismissals (click elsewhere, app switch), or
    /// removes them while the panel is kept open.
    private func updateDismissalMonitors(keepOpen: Bool) {
        guard !keepOpen else {
            removeDismissalMonitors()
            return
        }
        // Close on outside click — but not on the status-bar button itself,
        // which toggles through handleStatusBarClick (see below).
        if clickMonitor == nil {
            clickMonitor = NSEvent.addGlobalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown]) { [weak self] _ in
                guard let self, !self.isPointerOverStatusButton() else { return }
                self.closePanel()
            }
        }

        // Close when the user switches to another app (Cmd-Tab, Dock, …).
        // The panel is non-activating, so there is no deactivation to hook;
        // the click monitor above only sees mouse events.
        if appSwitchObserver == nil {
            appSwitchObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didActivateApplicationNotification,
                object: nil,
                queue: .main
            ) { [weak self] note in
                guard let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication,
                      app.processIdentifier != ProcessInfo.processInfo.processIdentifier else { return }
                MainActor.assumeIsolated { self?.closePanel() }
            }
        }
    }

    private func removeDismissalMonitors() {
        if let monitor = clickMonitor {
            NSEvent.removeMonitor(monitor)
            clickMonitor = nil
        }
        if let observer = appSwitchObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(observer)
            appSwitchObserver = nil
        }
    }

    /// Settings sits at the kept-open panel's level while that panel is up, so
    /// ordering it front puts it above the panel; otherwise it is an ordinary
    /// window. Re-evaluated whenever the panel shows, closes or changes mode.
    private func updateSettingsWindowLevel(
        keepOpen: Bool = AppSettings.shared.keepPanelOpen,
        alwaysOnTop: Bool = AppSettings.shared.panelAlwaysOnTop
    ) {
        let panelUp = panel?.isVisible == true && keepOpen
        settingsWindow?.level = panelUp
            ? PanelPlacement.level(keepOpen: true, alwaysOnTop: alwaysOnTop)
            : .normal
    }

    /// Switches an open panel between popover and kept-open behavior.
    private func applyKeepPanelOpen(_ keepOpen: Bool) {
        let alwaysOnTop = AppSettings.shared.panelAlwaysOnTop
        updateSettingsWindowLevel(keepOpen: keepOpen, alwaysOnTop: alwaysOnTop)
        guard let panel, panel.isVisible else { return }
        // Back to popover mode while Settings is up: the popover would sit
        // above Settings (where the toggle was just flipped), and clicks in
        // our own windows never dismiss it. Close it, as openSettings does.
        if !keepOpen, settingsWindow?.isVisible == true {
            closePanel()
            return
        }
        let level = PanelPlacement.level(keepOpen: keepOpen, alwaysOnTop: alwaysOnTop)
        // In fullscreen the level is .screenSaver until exit restores this.
        if isInTrueFullscreen { savedPanelLevel = level } else { panel.level = level }
        updateDismissalMonitors(keepOpen: keepOpen)
        if keepOpen, !isInTrueFullscreen { AppSettings.shared.panelOrigin = panel.frame.origin }
    }

    /// Updates a kept-open panel's window level when "Always on top" changes.
    private func applyPanelAlwaysOnTop(_ alwaysOnTop: Bool) {
        let keepOpen = AppSettings.shared.keepPanelOpen
        updateSettingsWindowLevel(keepOpen: keepOpen, alwaysOnTop: alwaysOnTop)
        guard let panel, panel.isVisible, keepOpen else { return }
        let level = PanelPlacement.level(keepOpen: true, alwaysOnTop: alwaysOnTop)
        if isInTrueFullscreen { savedPanelLevel = level } else { panel.level = level }
    }

    /// A kept-open panel reopens where it was left (pulled back onto a display
    /// that still exists); otherwise it anchors under the status item.
    private func placePanel() {
        guard let panel else { return }
        if AppSettings.shared.keepPanelOpen, let saved = AppSettings.shared.panelOrigin,
           let origin = PanelPlacement.restoredOrigin(saved: saved, size: panel.frame.size,
                                                      visibleFrames: NSScreen.screens.map(\.visibleFrame)) {
            panel.setFrameOrigin(origin)
        } else {
            positionPanelBelowStatusItem()
        }
    }

    /// True while the pointer sits on the status-bar button.
    ///
    /// The panel is a non-activating panel, so the app stays inactive while it
    /// is open and the global click monitor *does* see the status button's own
    /// mouse-down. Closing there would let the matching mouse-up re-open the
    /// panel via handleStatusBarClick — the icon would never appear to toggle.
    /// Clicks on the button are left to that action instead.
    private func isPointerOverStatusButton() -> Bool {
        guard let button = statusItem?.button, let window = button.window else { return false }
        let buttonRect = window.convertToScreen(button.convert(button.bounds, to: nil))
        return buttonRect.contains(NSEvent.mouseLocation)
    }

    /// Anchor the panel under the status-bar button, clamped to the screen.
    private func positionPanelBelowStatusItem() {
        guard let panel, let button = statusItem?.button else { return }
        let buttonRect = button.window?.convertToScreen(button.convert(button.bounds, to: nil)) ?? .zero
        let size = panel.frame.size
        var x = buttonRect.midX - size.width / 2
        let y = buttonRect.minY - size.height - 4
        if let screen = NSScreen.main {
            let sf = screen.visibleFrame
            x = max(sf.minX + 4, min(x, sf.maxX - size.width - 4))
        }
        panel.setFrameOrigin(NSPoint(x: x, y: y))
    }

    /// On a profile switch, restore that profile's saved window size for the
    /// current display. A profile with no saved size adopts the current size.
    private func applyProfilePanelSize() {
        guard let panel, panel.isVisible, !isInTrueFullscreen else { return }
        if let size = AppSettings.shared.panelSize() {
            guard size != panel.frame.size else { return }
            // setContentSize keeps the top-left corner, which is where a
            // kept-open panel stays; a popover re-anchors under the status item.
            panel.setContentSize(size)
            if !AppSettings.shared.keepPanelOpen { positionPanelBelowStatusItem() }
        } else {
            AppSettings.shared.setPanelSize(panel.frame.size)
        }
    }

    private func closePanel() {
        if panel != nil { RTSPClient.log("[Panel] close") }
        // End any editing session first, so system views attached to the field
        // editor (AutoFill completion list, input-method candidates) detach
        // while their XPC service is still alive instead of leaving a stale
        // ViewBridge observer behind.
        panel?.makeFirstResponder(nil)
        // Likewise end any attached sheet now, while its ViewBridge service is
        // still alive — a sheet left attached past orderOut keeps a stale
        // remote-view observer that can throw on the next order-on-screen.
        if let p = panel {
            for sheet in p.sheets { p.endSheet(sheet) }
        }
        service.isPopoverOpen = false
        // Tear streams down explicitly (after the keep-alive grace): the hosting
        // controller is destroyed below in the same runloop turn, so a SwiftUI
        // .onChange observing isPopoverOpen would never get an update pass to
        // run in.
        scheduleStreamTeardown()
        panel?.orderOut(nil)
        // Destroy the hosting controller so the panel is rebuilt fresh in
        // showPanel().
        panel?.contentViewController = nil
        panel = nil
        removeDismissalMonitors()
        // Closed while in true fullscreen (hotkey, status item): the next panel
        // is built fresh, so the fullscreen state must not outlive this one.
        appState.isInTrueFullscreen = false
        appState.alertingCameraIDs.removeAll()
        savedPanelFrame = nil
        savedPanelLevel = nil
        isRestoringPanelFrame = false
        updateSettingsWindowLevel()
    }

    /// Brings the open camera panel to the front and highlights `camera`'s tile
    /// when a matching detection fires. Returns true if the panel handled the
    /// alert and no separate floating pop-up is needed.
    private func handleDetectionOnPanel(_ camera: Camera) -> Bool {
        guard let panel, panel.isVisible, !AppSettings.shared.isHidden(camera.id) else {
            return false
        }
        appState.alertingCameraIDs.insert(camera.id)
        panel.orderFrontRegardless()
        // If the camera also has a pinned window, still let the coordinator
        // highlight that pinned window too.
        return !pinnedWindows.isPinned(camera.id)
    }

    /// Cleanly suspends video streams before system sleep and reconnects live
    /// streams + event WebSockets once the Mac and display wake up (ignoring
    /// brief overnight DarkWake maintenance wakes while the display stays off).
    private func installSleepWakeObservers() {
        let nc = NSWorkspace.shared.notificationCenter
        sleepObserver = nc.addObserver(
            forName: NSWorkspace.willSleepNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.handleSystemWillSleep() }
        }
        wakeObserver = nc.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.scheduleWakeReconnect() }
        }
        screenWakeObserver = nc.addObserver(
            forName: NSWorkspace.screensDidWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.scheduleWakeReconnect() }
        }
    }

    private func handleSystemWillSleep() {
        RTSPClient.log("[Sleep] system entering sleep — suspending active streams")
        didSystemSleep = true
        wakeWorkItem?.cancel()
        wakeWorkItem = nil
        teardownStreamsNow()
        pinnedWindows.suspendAllForSleep()
    }

    private func scheduleWakeReconnect() {
        wakeWorkItem?.cancel()
        let work = DispatchWorkItem { [weak self] in
            MainActor.assumeIsolated { self?.handleWakeIfDisplayActive() }
        }
        wakeWorkItem = work
        // Wait 1.5 s so didWake + screensDidWake coalesce and Ethernet/Wi-Fi
        // link negotiation settles before requesting fresh RTSP URLs.
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5, execute: work)
    }

    private func handleWakeIfDisplayActive() {
        wakeWorkItem = nil
        // Ignore overnight DarkWake maintenance wakes while the display is off;
        // preserve `didSystemSleep` until `screensDidWakeNotification` arrives.
        guard CGDisplayIsAsleep(CGMainDisplayID()) == 0 else {
            RTSPClient.log("[Wake] DarkWake with display asleep — deferring stream reconnect")
            return
        }
        let wasSystemSleep = didSystemSleep
        didSystemSleep = false
        RTSPClient.log("[Wake] display active (wasSystemSleep=\(wasSystemSleep)) — reconnecting streams")
        service.restartEventStreams()
        if wasSystemSleep {
            pinnedWindows.resumeAllAfterWake()
        }
        if panel?.isVisible == true {
            Task { await service.fetchCameras(forced: true) }
            NotificationCenter.default.post(
                name: .reconnectActiveStreams,
                object: nil,
                userInfo: ["forceAll": wasSystemSleep]
            )
        }
    }

    // MARK: - Stream keep-alive

    /// Tears streams down after the configured grace period instead of at close,
    /// so a quick reopen shows video instantly and skips the fetch + per-camera
    /// POST/DELETE churn that can trip the controller's 10 req/s limit. A grace
    /// of 0 keeps the previous close-immediately behavior.
    private func scheduleStreamTeardown() {
        streamTeardownWork?.cancel()
        let grace = AppSettings.shared.streamKeepAliveSeconds
        guard grace > 0 else {
            teardownStreamsNow()
            return
        }
        let work = DispatchWorkItem { [weak self] in
            self?.streamTeardownWork = nil
            self?.teardownStreamsNow()
        }
        streamTeardownWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(grace), execute: work)
        // The streams survive but nobody sees them — stop decoding until the
        // panel reopens (each client buffers its current GOP for instant
        // resume), unless the user opted out in Settings.
        if AppSettings.shared.pauseDecodeWhileClosed {
            clientManager.setRenderPaused(true)
        }
    }

    /// Immediate stream teardown: the in-flight camera fetch, all RTSP sockets,
    /// and the server-side allocations (DELETE per stream). Runs on grace
    /// expiry, app quit, and connection-settings changes.
    private func teardownStreamsNow() {
        RTSPClient.log("[Panel] keep-alive expired — tearing streams down")
        streamTeardownWork?.cancel()
        streamTeardownWork = nil
        service.cancelFetch()
        clientManager.disconnectAll()
        service.cleanupStreams()
    }

    private func savedPanelSize() -> NSSize {
        if let saved = AppSettings.shared.panelSize() { return saved }
        // Default: ~25% of screen area with 16:10 aspect ratio
        guard let screen = NSScreen.main else { return NSSize(width: 640, height: 400) }
        let screenArea = screen.visibleFrame.width * screen.visibleFrame.height
        let panelArea = screenArea * 0.25
        let w = sqrt(panelArea * 16.0 / 10.0).rounded()
        let h = (w * 10.0 / 16.0).rounded()
        return NSSize(width: min(w, 1400), height: min(h, 900))
    }

    // MARK: - NSWindowDelegate

    func windowDidResize(_ notification: Notification) {
        guard let win = notification.object as? NSPanel, win === panel,
              !isInTrueFullscreen, !isRestoringPanelFrame else { return }
        AppSettings.shared.setPanelSize(win.frame.size)
        // Resizing from the bottom edge moves the origin without a didMove.
        if win.isVisible, AppSettings.shared.keepPanelOpen {
            AppSettings.shared.panelOrigin = win.frame.origin
        }
    }

    func windowDidMove(_ notification: Notification) {
        guard let win = notification.object as? NSPanel, win === panel, win.isVisible,
              !isInTrueFullscreen, !isRestoringPanelFrame, AppSettings.shared.keepPanelOpen else { return }
        AppSettings.shared.panelOrigin = win.frame.origin
    }

    func windowWillClose(_ notification: Notification) {
        if let win = notification.object as? NSPanel, win === panel {
            closePanel()
        }
    }

    // MARK: - True fullscreen (panel resize — no layer re-parenting needed)

    private func enterPanelFullscreen() {
        guard let panel = panel, let screen = panel.screen ?? NSScreen.main else { return }
        guard !isInTrueFullscreen else { return }

        savedPanelFrame = panel.frame
        savedPanelLevel = panel.level
        appState.isInTrueFullscreen = true

        // Remove title bar and go borderless fullscreen
        panel.styleMask = [.borderless, .nonactivatingPanel]
        panel.level = .screenSaver
        panel.backgroundColor = .black
        panel.hasShadow = false
        Self.animatePanelFrame(panel, to: screen.frame)
    }

    /// Resize the panel with a soft ease-out that approximates the SwiftUI
    /// `.spring` used for grid↔focus, so the focus→fullscreen step feels like a
    /// continuation of the same motion rather than a different animation engine.
    private static func animatePanelFrame(_ panel: NSPanel, to frame: NSRect,
                                          completion: (() -> Void)? = nil) {
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.42
            ctx.timingFunction = CAMediaTimingFunction(controlPoints: 0.22, 1, 0.36, 1)
            panel.animator().setFrame(frame, display: true)
        }, completionHandler: completion)
    }

    private func exitPanelFullscreen() {
        guard let panel = panel, isInTrueFullscreen else { return }
        appState.isInTrueFullscreen = false

        // Restore original panel style
        panel.styleMask = [.titled, .closable, .resizable, .nonactivatingPanel, .fullSizeContentView]
        panel.level = savedPanelLevel ?? PanelPlacement.level(
            keepOpen: AppSettings.shared.keepPanelOpen,
            alwaysOnTop: AppSettings.shared.panelAlwaysOnTop
        )
        panel.hasShadow = true
        if let frame = savedPanelFrame {
            isRestoringPanelFrame = true
            Self.animatePanelFrame(panel, to: frame) { [weak self] in
                MainActor.assumeIsolated { self?.isRestoringPanelFrame = false }
            }
        }
        savedPanelFrame = nil
    }

    // MARK: - Onboarding window

    private func showOnboarding() {
        guard onboardingWindow == nil else { return }
        let view = OnboardingView(service: service, site: AppSettings.shared.sites[0]) { [weak self] in
            AppSettings.shared.hasCompletedOnboarding = true
            AppSettings.shared.hasShownAutoStartPrompt = true  // replace legacy alert
            self?.onboardingWindow?.close()
        }
        let win = NSWindow(contentViewController: NSHostingController(rootView: view))
        win.title = "QuickProtect"
        win.styleMask = [.titled, .closable, .fullSizeContentView]
        win.titlebarAppearsTransparent = true
        win.titleVisibility = .hidden
        win.setContentSize(NSSize(width: 720, height: 540))
        win.isReleasedWhenClosed = false
        win.center()
        onboardingWindow = win
        NotificationCenter.default.addObserver(
            forName: NSWindow.willCloseNotification,
            object: win,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.onboardingWindow = nil
                NSApp.setActivationPolicy(.accessory)
            }
        }
        NSApp.setActivationPolicy(.regular)
        win.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    // MARK: - App Store promo (non-App-Store builds only)

    /// One-time, on the first launch after this version ships: nudge GitHub-build
    /// users toward the App Store edition. Never shown in App Store builds.
    private func showAppStorePromoIfFirstTime() {
        guard !AppDistribution.isAppStore,
              !AppSettings.shared.hasShownAppStorePromo else { return }
        AppSettings.shared.hasShownAppStorePromo = true
        showAppStorePromo(updateVersion: nil)
    }

    /// When a newer GitHub release is found, surface the App Store option once per
    /// new version (alongside the manual download). App Store builds never check.
    private func observeUpdatesForAppStorePromo() {
        guard !AppDistribution.isAppStore else { return }
        updateSubscription = updateChecker.$updateAvailable
            .receive(on: RunLoop.main)
            .sink { [weak self] available in
                guard let self, available else { return }
                let version = self.updateChecker.latestVersion
                guard !version.isEmpty,
                      version != AppSettings.shared.lastPromotedUpdateVersion else { return }
                AppSettings.shared.lastPromotedUpdateVersion = version
                self.showAppStorePromo(updateVersion: version)
            }
    }

    private func showAppStorePromo(updateVersion: String?) {
        guard promoWindow == nil else { return }
        let onGitHub: (() -> Void)? = updateVersion == nil ? nil : { [weak self] in
            self?.updateChecker.openReleasePage()
            self?.promoWindow?.close()
        }
        let view = AppStorePromoView(
            updateVersion: updateVersion,
            onAppStore: { [weak self] in
                AppStorePromo.open()
                self?.promoWindow?.close()
            },
            onGitHub: onGitHub,
            onDismiss: { [weak self] in self?.promoWindow?.close() }
        )
        let win = NSWindow(contentViewController: NSHostingController(rootView: view))
        win.title = "QuickProtect"
        win.styleMask = [.titled, .closable, .fullSizeContentView]
        win.titlebarAppearsTransparent = true
        win.titleVisibility = .hidden
        win.isReleasedWhenClosed = false
        win.center()
        promoWindow = win
        NotificationCenter.default.addObserver(
            forName: NSWindow.willCloseNotification,
            object: win,
            queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.promoWindow = nil
                NSApp.setActivationPolicy(.accessory)
            }
        }
        NSApp.setActivationPolicy(.regular)
        // Activating mid-launch is racy for an agent app and can leave the window
        // behind the frontmost app — defer a tick and force it forward.
        DispatchQueue.main.async {
            NSApp.activate(ignoringOtherApps: true)
            win.makeKeyAndOrderFront(nil)
            win.orderFrontRegardless()
        }
    }

    // MARK: - Settings window

    func openSettings() {
        // A kept-open panel stays up; Settings opens above it (see below).
        let keepOpen = AppSettings.shared.keepPanelOpen
        if !keepOpen {
            closePanel()
        } else if isInTrueFullscreen {
            // Settings can't come above a fullscreen panel (.screenSaver).
            exitPanelFullscreen()
        }
        if settingsWindow == nil {
            let view = SettingsView(service: service, updateChecker: updateChecker)
            let win = NSWindow(contentViewController: NSHostingController(rootView: view))
            win.title = String(localized: "QuickProtect – Settings")
            win.styleMask = [.titled, .closable]
            win.setContentSize(NSSize(width: 820, height: 600))
            win.isReleasedWhenClosed = false
            settingsWindow = win
            NotificationCenter.default.addObserver(
                forName: NSWindow.willCloseNotification,
                object: win,
                queue: .main
            ) { [weak self] _ in
                MainActor.assumeIsolated {
                    // Same stale-ViewBridge-observer concern as closePanel(): end
                    // editing before the window goes away. The observer is
                    // registered for this window only, so it is settingsWindow.
                    self?.settingsWindow?.makeFirstResponder(nil)
                    self?.settingsWindow = nil
                    NSApp.setActivationPolicy(.accessory)
                }
            }
        }
        NSApp.setActivationPolicy(.regular)
        updateSettingsWindowLevel()
        settingsWindow?.center()
        settingsWindow?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }
}

#if DEBUG
// MARK: - Startup-timing bench (Debug only)

extension AppDelegate {
    /// `--bench-cycle`: opens the panel, keeps it open 15 s, closes it, and
    /// reopens after each gap in QUICKPROTECT_BENCH_GAPS (seconds, comma-
    /// separated), then quits. Pair with QUICKPROTECT_DEBUG_LOG=1 to time cold
    /// start, reopen inside the keep-alive grace, and reopen after teardown.
    fileprivate func runBenchCycle() {
        let raw = ProcessInfo.processInfo.environment["QUICKPROTECT_BENCH_GAPS"] ?? "5,20,45,90,180"
        let gaps = raw.split(separator: ",").compactMap { Int($0.trimmingCharacters(in: .whitespaces)) }
        let openSeconds = 15
        var at = 1
        for (index, gap) in ([0] + gaps).enumerated() {
            at += gap
            DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(at)) { [weak self] in
                RTSPClient.log("[Bench] run \(index) open after \(gap)s closed")
                self?.showPanel()
            }
            at += openSeconds
            DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(at)) { [weak self] in
                self?.closePanel()
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(at + 2)) {
            RTSPClient.log("[Bench] done")
            NSApp.terminate(nil)
        }
    }
}
#endif
