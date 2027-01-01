import AppKit
import Combine

// MARK: - Detection alerts: which feeds run for them, whether a tile already
// shows the camera, the notification, and where clicking it leads.

extension AppDelegate {

    /// Part of launch: the notification delegate must be in place before it ends.
    func setupAlerts() {
        alertNotifications.start()
        alertNotifications.onOpenCamera = { [weak self] in self?.openCamera($0) }
        alertNotifications.onOpenRecording = { [weak self] in self?.openRecording(cameraID: $0, at: $1) }
        let coordinator = AlertCoordinator(
            settings: .shared,
            camera: { [weak self] id in self?.service.cameras.first { $0.id == id } },
            refreshCameras: { [weak self] in await self?.service.fetchCamerasForAlert() },
            isInView: { [weak self] in self?.isTileInView($0) ?? false },
            present: { [weak self] in self?.present($0, as: $1) }
        )
        service.detections.sink { [liveAlerts] in
            coordinator.handle($0)
            liveAlerts.hear($0)
        }.store(in: &alertSubscriptions)
        // Before the site's service is gone, which ends the streams.
        service.siteRemoved.sink { [liveAlerts] in liveAlerts.closeAll(siteID: $0) }.store(in: &alertSubscriptions)
        liveAlerts.onOpenCamera = { [weak self] in self?.openCamera($0) }
        pinnedWindows.onPin = { [weak self] in self?.liveAlerts.close($0) }
        NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.liveAlerts.screensChanged() }
        }
        updateActivityWatch()
        let notificationsAreOn = AppSettings.shared.usesAlertMode(.notification)
        Task { [alertNotifications] in
            await alertNotifications.refreshPermission()
            // Settings carried over from another build, which macOS asks about again.
            if notificationsAreOn, alertNotifications.permission == .notAsked { await alertNotifications.requestPermission() }
        }
    }

    /// Runs the event feeds that highlights (while a grid is on screen) and
    /// alerts (always, unless paused) need.
    func updateActivityWatch() {
        let settings = AppSettings.shared
        service.watchActivity(highlights: service.isPopoverOpen && settings.highlightActivity,
                              alerts: settings.alertsPaused ? [] : settings.alertingCameraIDs)
        // Paused or switched off while open, or another corner chosen.
        liveAlerts.closeAll { !settings.alertsPaused && settings.alertMode(for: $0) == .liveVideo }
        liveAlerts.arrange()
        // App Nap would hold back the events of an app without a window.
        let needsToStayAwake = !settings.alertsPaused && !settings.alertingCameraIDs.isEmpty
        if needsToStayAwake, alertActivity == nil {
            alertActivity = ProcessInfo.processInfo.beginActivity(
                options: .userInitiatedAllowingIdleSystemSleep, reason: "Camera alerts")
        } else if !needsToStayAwake, let activity = alertActivity {
            ProcessInfo.processInfo.endActivity(activity)
            alertActivity = nil
        }
    }

    private func present(_ alert: CameraAlert, as mode: AlertMode) {
        switch mode {
        case .off:          break
        case .notification: notify(alert)
        case .liveVideo:    showLive(alert)
        }
    }

    private func showLive(_ alert: CameraAlert) {
        let camera = alert.camera
        guard !pinnedWindows.isPinned(camera.id) else {
            RTSPClient.log("[Alerts] no live window: \(camera.name) has a floating one")
            return
        }
        guard let site = service.service(for: camera),
              liveAlerts.show(alert, siteName: service.siteBadge(for: camera), service: site) else { return }
        if AppSettings.shared.alertSound { NSSound.beep() }
        Task {
            guard let still = await service.fetchAlertImage(for: camera).flatMap(NSImage.init(data:)) else { return }
            liveAlerts.setPlaceholder(still, for: camera.id)
        }
    }

    private func notify(_ alert: CameraAlert) {
        Task {
            await alertNotifications.refreshPermission()
            guard alertNotifications.permission == .allowed else {
                RTSPClient.log("[Alerts] not shown: notifications are \(alertNotifications.permission)")
                return
            }
            let image = await service.fetchAlertImage(for: alert.camera)
            // Paused or switched off while the image was on its way.
            let settings = AppSettings.shared
            guard !settings.alertsPaused, settings.alertMode(for: alert.camera.id) == .notification else { return }
            await alertNotifications.post(alert, siteName: service.siteBadge(for: alert.camera),
                                          sound: settings.alertSound, image: image)
        }
    }

    /// Nobody needs an alert for a camera whose highlighted tile is in plain
    /// sight: in a panel above all other windows (kept open, a popover,
    /// fullscreen or the wall monitor) and not hidden inside it.
    private func isTileInView(_ cameraID: String) -> Bool {
        guard AppSettings.shared.highlightActivity, service.gridState == .cameras,
              let panel, panel.isVisible, panel.attachedSheet == nil, panel.occlusionState.contains(.visible),
              panel.level.rawValue >= NSWindow.Level.floating.rawValue else { return false }
        // After sleep the tile is there before its picture is.
        guard service.service(forCameraID: cameraID).map({ service.isHeld($0.siteID) }) != true else { return false }
        return appState.gridViewport?.shows(cameraID, scrolledBy: appState.gridScrollOffset) ?? false
    }

    // MARK: - Clicking an alert

    /// Brings the panel forward with this camera enlarged, also when the
    /// layout or a search hides it. The grid takes the request once it has the camera.
    func openCamera(_ cameraID: String) {
        sleepMonitor?.userIsPresent()
        service.focusRequest = .init(cameraID: cameraID)
        if let panel, panel.isVisible {
            panel.makeKeyAndOrderFront(nil)
            panel.orderFrontRegardless()  // "Always on top" off: see `showPanel`
        } else {
            showPanel()
        }
        NSApp.activate(ignoringOtherApps: true)
    }

    private func openRecording(cameraID: String, at start: Date) {
        Task {
            // A click can launch the app, before it knows any camera.
            if service.service(forCameraID: cameraID) == nil { await service.fetchCameras() }
            let settings = AppSettings.shared
            guard let siteID = service.service(forCameraID: cameraID)?.siteID, let site = settings.site(id: siteID),
                  let url = settings.protectURL(.timeline(cameraID: cameraID, start: start), on: site) else { return }
            NSWorkspace.shared.open(url)
        }
    }

    // MARK: - Menu

    func makePauseAlertsMenuItem() -> NSMenuItem {
        let item = NSMenuItem(title: String(localized: "Pause Alerts"), action: #selector(togglePauseAlerts), keyEquivalent: "")
        item.target = self
        item.state = AppSettings.shared.alertsPaused ? .on : .off
        return item
    }

    @objc private func togglePauseAlerts() {
        AppSettings.shared.alertsPaused.toggle()
    }
}
