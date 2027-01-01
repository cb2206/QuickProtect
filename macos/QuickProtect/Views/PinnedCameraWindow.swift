import SwiftUI
import AppKit
import AVFoundation
import Combine

// MARK: - Manager

/// Owns the set of pinned floating windows, one per camera. Lives on the
/// AppDelegate so a pinned window's stream survives the popover opening and
/// closing. When nothing is pinned no controllers — and therefore no streams —
/// exist, preserving the app's "0% CPU when the popover is closed" behaviour.
@MainActor
final class PinnedWindowManager: DetectionPopUpWindows {
    private var controllers: [String: PinnedCameraController] = [:]
    /// Cameras whose window was opened by a detection, not pinned by the
    /// user: never persisted, and closed again by `dismissPopUp`.
    private var popUps: Set<String> = []
    /// Pop-ups still in the stack, in arrival order. One the user moved or
    /// resized drops out and stays where it was put until it closes.
    private var stack: [String] = []
    /// Windows the user pinned that are currently highlighted for a detection.
    private var alerted: Set<String> = []
    private var layoutSubscriptions: Set<AnyCancellable> = []
    /// The user closed a detection pop-up themselves (its close button).
    var onPopUpClosedByUser: ((String) -> Void)?
    private weak var hub: ProtectHub?
    private var camerasCancellable: AnyCancellable?
    private var siteRemovedCancellable: AnyCancellable?

    init(hub: ProtectHub) {
        self.hub = hub
        // Reconcile whenever the camera list changes: this restores persisted
        // pins once their camera is known on launch, and refreshes the camera
        // data (e.g. PTZ enrichment, name changes) for open windows.
        camerasCancellable = hub.$cameras
            .receive(on: RunLoop.main)
            .sink { [weak self] cameras in self?.reconcile(with: cameras) }
        // A removed site's windows have no console left to stream from.
        siteRemovedCancellable = hub.siteRemoved
            .sink { [weak self] siteID in self?.unpinAll(siteID: siteID) }
        // Re-stack when the placement settings or the display layout change.
        // objectWillChange fires before the value lands; the run-loop hop
        // reads the settled settings.
        AppSettings.shared.objectWillChange
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in self?.restack(animated: true) }
            .store(in: &layoutSubscriptions)
        NotificationCenter.default.publisher(for: NSApplication.didChangeScreenParametersNotification)
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in self?.restack(animated: false) }
            .store(in: &layoutSubscriptions)
    }

    // MARK: Pop-up stack

    /// The display pop-ups go on: the one named in Settings, else the main one.
    private var stackScreen: NSScreen? {
        let name = AppSettings.shared.popUpDisplay
        return NSScreen.screens.first { !name.isEmpty && $0.localizedName == name }
            ?? NSScreen.screens.first ?? NSScreen.main
    }

    private func stackFrames(aspects: [CGFloat]) -> [NSRect] {
        let settings = AppSettings.shared
        let area = stackScreen?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1280, height: 800)
        return PopUpStackLayout(corner: settings.popUpCorner, direction: settings.popUpDirection,
                                size: settings.popUpSize, area: area).frames(aspects: aspects)
    }

    /// Puts every stacked pop-up in its slot, closing any gap.
    private func restack(animated: Bool) {
        stack.removeAll { controllers[$0] == nil }
        guard !stack.isEmpty else { return }
        let stacked = stack.compactMap { controllers[$0] }
        for (controller, frame) in zip(stacked, stackFrames(aspects: stacked.map(\.aspect))) {
            controller.place(frame, animated: animated)
        }
    }

    private func leaveStack(_ cameraId: String) {
        guard let index = stack.firstIndex(of: cameraId) else { return }
        stack.remove(at: index)
        restack(animated: true)
    }

    private func unpinAll(siteID: String) {
        for (id, controller) in controllers where controller.siteID == siteID { unpin(id) }
    }

    /// True when the user's own pinned window exists or the camera is
    /// persisted as pinned. A detection pop-up doesn't count.
    func isPinned(_ cameraId: String) -> Bool {
        (controllers[cameraId] != nil && !popUps.contains(cameraId)) || AppSettings.shared.isPinned(cameraId)
    }

    func togglePin(_ camera: Camera) {
        if popUps.remove(camera.id) != nil {
            // Pinning a camera whose pop-up is showing keeps that window.
            controllers[camera.id]?.makePermanent()
            leaveStack(camera.id)
            // Its detection is still running: clear the inset when it ends.
            alerted.insert(camera.id)
        } else if isPinned(camera.id) {
            unpin(camera.id)
        } else {
            pin(camera)
        }
    }

    // MARK: Detection pop-ups

    /// Opens a temporary window for a detection. No-op when the camera
    /// already has a window (pinned by the user, or popped up earlier).
    func popUp(_ camera: Camera, showingSecondaryLens: Bool) {
        if let existing = controllers[camera.id] {
            // Already showing: a pop-up from an earlier detection, or the
            // user's own pinned window, which is highlighted instead.
            if !popUps.contains(camera.id) {
                alerted.insert(camera.id)
                existing.setAlerting(true)
            }
            if showingSecondaryLens { existing.showSecondaryLens() }
            return
        }
        guard let service = hub?.service(for: camera) else { return }
        // Its slot is the end of the stack; the windows already there stay put.
        stack.removeAll { controllers[$0] == nil }
        let aspect = AppSettings.shared.cachedAspectRatio(for: camera.id) ?? PinnedWindowGeometry.fallbackAspect
        let aspects = stack.compactMap { controllers[$0]?.aspect } + [aspect]
        guard let slot = stackFrames(aspects: aspects).last else { return }
        let controller = PinnedCameraController(
            camera: camera, service: service,
            cascadeIndex: controllers.count,
            stackFrame: slot,
            onClose: { [weak self] id in self?.unpin(id) }
        )
        controller.onAspectChanged = { [weak self] in self?.restack(animated: true) }
        controller.onMovedByUser = { [weak self] id in self?.leaveStack(id) }
        controllers[camera.id] = controller
        popUps.insert(camera.id)
        stack.append(camera.id)
        controller.show()
        controller.setAlerting(true)
        if showingSecondaryLens { controller.showSecondaryLens() }
    }

    /// Closes a detection pop-up. A window the user pinned is left alone.
    func dismissPopUp(_ cameraId: String) {
        if alerted.remove(cameraId) != nil {
            // The user's own window: back to how they had it.
            controllers[cameraId]?.setAlerting(false)
            controllers[cameraId]?.hideSecondaryLens()
        }
        guard popUps.remove(cameraId) != nil else { return }
        controllers.removeValue(forKey: cameraId)?.teardown()
        leaveStack(cameraId)
    }

    func pin(_ camera: Camera) {
        guard controllers[camera.id] == nil, let service = hub?.service(for: camera) else { return }
        AppSettings.shared.setPinned(camera.id)
        let controller = PinnedCameraController(
            camera: camera, service: service,
            cascadeIndex: controllers.count,
            onClose: { [weak self] id in self?.unpin(id) }
        )
        controllers[camera.id] = controller
        controller.show()
    }

    func unpin(_ cameraId: String) {
        let wasPopUp = popUps.remove(cameraId) != nil
        let wasAlerted = alerted.remove(cameraId) != nil
        AppSettings.shared.removePinned(cameraId)
        controllers.removeValue(forKey: cameraId)?.teardown()
        if wasPopUp { leaveStack(cameraId) }
        // Closing a window that was showing a detection dismisses the
        // detection too, or its next update would pop the camera up again.
        if wasPopUp || wasAlerted { onPopUpClosedByUser?(cameraId) }
    }

    /// Restore persisted pins for cameras now present, and refresh open windows.
    /// Never auto-pins a camera that isn't already persisted, and never removes
    /// persistence on a transient empty list — a camera that briefly drops out
    /// of a fetch keeps its pin and re-opens when it returns.
    private func reconcile(with cameras: [Camera]) {
        guard let hub else { return }
        let byId = Dictionary(cameras.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
        for state in AppSettings.shared.pinnedCameras() {
            guard let camera = byId[state.cameraId] else { continue }
            if let existing = controllers[state.cameraId] {
                existing.updateCamera(camera)
            } else if let service = hub.service(for: camera) {
                let controller = PinnedCameraController(
                    camera: camera, service: service,
                    cascadeIndex: controllers.count,
                    onClose: { [weak self] id in self?.unpin(id) }
                )
                controllers[state.cameraId] = controller
                controller.show()
            }
        }
    }

    /// The controller address or API key is changing: stop every window's
    /// stream while the old connection is still configured, so its allocation
    /// is released on the controller that holds it.
    func suspendForConnectionChange(siteID: String) {
        for controller in controllers.values where controller.siteID == siteID {
            controller.suspendForConnectionChange()
        }
    }

    /// The camera list was fetched for the new connection: reconnect every
    /// window against it (a camera the new controller lacks fails and backs off).
    func resumeAfterConnectionChange(siteID: String) {
        for controller in controllers.values where controller.siteID == siteID {
            controller.resumeAfterConnectionChange()
        }
    }

    /// Cleanly disconnects all floating-window streams before system sleep so
    /// dead sockets and server allocations aren't held overnight.
    func suspendAllForSleep() {
        for controller in controllers.values {
            controller.suspendForConnectionChange()
        }
    }

    /// Reconnects all floating-window streams after waking from system sleep.
    func resumeAllAfterWake() {
        for controller in controllers.values {
            controller.resumeAfterConnectionChange()
        }
    }

    /// Tear down every window (app termination). Persistence is left intact so
    /// the windows reopen on next launch; the server-side allocations are freed.
    func closeAll() {
        for controller in controllers.values { controller.teardown() }
        controllers.removeAll()
        popUps.removeAll()
        stack.removeAll()
        alerted.removeAll()
        hub?.cleanupPinnedStreams()
    }
}

// MARK: - Controller

/// Owns one borderless, always-on-top floating window plus its own RTSPClient,
/// independent of the popover's client manager. Handles stream lifecycle,
/// aspect-ratio locking, and frame persistence.
@MainActor
final class PinnedCameraController: NSObject, NSWindowDelegate {
    let cameraId: String
    /// The site whose console this window streams from.
    let siteID: String
    private var camera: Camera
    /// The camera's own site service — a pinned window never talks to the hub.
    private weak var service: ProtectService?
    private let onClose: (String) -> Void

    private let client = RTSPClient()
    /// The camera's second lens, shown as an inset on a package detection.
    private let insetClient = RTSPClient()
    private var insetTask: Task<Void, Never>?
    /// The inset's stream allocation, held until the window closes.
    private var insetQuality: String?
    private let panel: NSPanel
    private var streamTask: Task<Void, Never>?
    private var connectedQuality: String?
    private var dimsCancellable: AnyCancellable?
    private var errorCancellable: AnyCancellable?
    private var frameCancellable: AnyCancellable?
    private var certificateCancellable: AnyCancellable?

    /// Failure state shown by the view between recovery attempts.
    private let streamState = PinnedStreamState()
    private var recovery = StreamRecoveryBackoff()
    /// The pending fresh-URL attempt after a failure.
    private var retryTask: Task<Void, Never>?

    /// True once the on-screen size has been fixed to the real video aspect.
    private var lockedAspect = false
    /// True when the initial size came from a saved frame (don't auto-resize it).
    private let restoredSavedFrame: Bool
    /// Suppresses frame persistence while we programmatically resize.
    private var isAdjustingFrame = false

    /// True while this window is a detection pop-up: its frame is neither
    /// persisted nor remembered. Cleared when the user pins it.
    private(set) var isPopUp: Bool
    /// Width ÷ height of the video (cached, then exact once a frame arrives).
    private(set) var aspect: CGFloat
    /// The video's real shape just became known (stack heights depend on it).
    var onAspectChanged: (() -> Void)?
    /// The user moved or resized a pop-up by hand.
    var onMovedByUser: ((String) -> Void)?
    /// Counts in-flight programmatic frame changes (see `place`).
    private var placements = 0

    init(camera: Camera, service: ProtectService, cascadeIndex: Int,
         stackFrame: NSRect? = nil,
         onClose: @escaping (String) -> Void) {
        self.cameraId = camera.id
        self.siteID = service.siteID
        self.camera = camera
        self.service = service
        self.onClose = onClose

        let aspect = AppSettings.shared.cachedAspectRatio(for: camera.id)
            ?? PinnedWindowGeometry.fallbackAspect
        // A detection pop-up is placed by the manager's stack, not by this
        // camera's remembered frame, and must not resize itself afterwards.
        let saved = stackFrame ?? AppSettings.shared.pinnedCameras().first { $0.cameraId == camera.id }?.frame
        let frame = stackFrame ?? Self.initialFrame(saved: saved, aspect: aspect, cascadeIndex: cascadeIndex)
        self.restoredSavedFrame = saved != nil
        self.isPopUp = stackFrame != nil
        self.aspect = aspect

        let panel = PinnedPanel(
            contentRect: frame,
            styleMask: [.borderless, .nonactivatingPanel, .resizable],
            backing: .buffered,
            defer: false
        )
        panel.isFloatingPanel = true
        panel.becomesKeyOnlyIfNeeded = true
        // Sit one step above the popover (`.popUpMenu`) so a freshly pinned
        // window is never hidden behind the open grid.
        panel.level = NSWindow.Level(rawValue: NSWindow.Level.popUpMenu.rawValue + 1)
        panel.isMovableByWindowBackground = true
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.minSize = NSSize(width: PinnedWindowGeometry.minWidth,
                               height: (PinnedWindowGeometry.minWidth / aspect).rounded())
        // Lock to the (cached) aspect now; updated to the exact ratio when the
        // first frame's real dimensions arrive.
        panel.contentAspectRatio = NSSize(width: aspect, height: 1)
        self.panel = panel

        super.init()

        // Installing a content view controller resizes the window to the
        // SwiftUI view's ideal size, which would shrink a restored frame to
        // the default (and `show()` would then persist the shrunken one).
        // The video has no size of its own, so stop the host from sizing the
        // window and put the intended frame back.
        let host = NSHostingController(rootView: makeView())
        host.sizingOptions = []
        panel.contentViewController = host
        panel.setFrame(frame, display: false)
        panel.delegate = self
        panel.onVideoClick = { [weak self] in self?.openPlaybackIfAlerting() }

        dimsCancellable = client.$videoDimensions
            .receive(on: RunLoop.main)
            .sink { [weak self] dims in self?.applyAspect(dims) }
        // The client never retries a URL on its own, so any error it reports
        // (connection failed, RTSP 404 after another client deleted the
        // allocation, receive error) needs a fresh URL.
        errorCancellable = client.$error
            .receive(on: RunLoop.main)
            .sink { [weak self] error in
                guard let error else { return }
                self?.streamFailed(reason: error)
            }
        frameCancellable = client.$hasFrame
            .receive(on: RunLoop.main)
            .sink { [weak self] hasFrame in
                if hasFrame { self?.streamRecovered() }
            }
        certificateCancellable = service.$certificateChange
            .map { $0 != nil }
            .removeDuplicates()
            .sink { [weak self] changed in self?.certificateChanged(changed) }
    }

    /// "Front Door · Cabin" while several sites are configured.
    private var displayName: String {
        guard AppSettings.shared.hasMultipleSites,
              let site = AppSettings.shared.site(id: siteID) else { return camera.name }
        return "\(camera.name) · \(site.displayName)"
    }

    private func makeView() -> PinnedCameraView {
        PinnedCameraView(
            client: client,
            inset: insetClient,
            stream: streamState,
            cameraName: displayName,
            onReconnect: { [weak self] in self?.reconnect() },
            onReviewCertificate: { [weak self] in
                guard let service = self?.service else { return }
                CertificateReviewAlert.present(service: service)
            },
            onClose: { [weak self] in self?.requestClose() }
        )
    }

    func show() {
        panel.orderFrontRegardless()
        persistFrame()
        startStream()
    }

    func updateCamera(_ camera: Camera) {
        let nameChanged = camera.name != self.camera.name
        let cameWonline = camera.isOnline && !self.camera.isOnline
        self.camera = camera
        if nameChanged {
            (panel.contentViewController as? NSHostingController<PinnedCameraView>)?.rootView = makeView()
        }
        // Pinned at launch while offline, or offline long enough to fail →
        // start streaming as soon as it comes online, without waiting out a
        // pending retry.
        if cameWonline, streamTask == nil, connectedQuality == nil {
            reconnect()
        }
    }

    private func requestClose() { onClose(cameraId) }

    /// Clicking an alert pop-up (or an alerting pinned window) opens that
    /// camera's Playback timeline in the UniFi Protect web UI (using either the
    /// local controller address or `unifi.ui.com`, per Settings → Pop-ups).
    private func openPlaybackIfAlerting() {
        guard isPopUp || streamState.isAlerting else { return }
        let localAddr = AppSettings.shared.site(id: siteID)?.ipAddress
        let path = "protect/timelapse/\(ProtectService.pathSegment(cameraId))"
        guard let url = AppSettings.shared.protectBrowserURL(localAddress: localAddr, path: path) else {
            return
        }
        NSWorkspace.shared.open(url)
    }

    /// Disconnect the stream, free the server-side allocation, and close the
    /// window. Persistence is the manager's responsibility (kept on quit,
    /// removed on explicit unpin).
    func teardown() {
        recovery.stop()
        retryTask?.cancel()
        retryTask = nil
        streamTask?.cancel()
        streamTask = nil
        dimsCancellable = nil
        errorCancellable = nil
        frameCancellable = nil
        certificateCancellable = nil
        client.disconnect()
        releaseAllocation()
        stopSecondaryLens()
        panel.delegate = nil
        panel.orderOut(nil)
        panel.contentViewController = nil
    }

    // MARK: Stream

    private func startStream() {
        guard let service, camera.isOnline, !recovery.isStopped else { return }
        // A pinned window is a dedicated viewing surface, so resolve `.auto` as
        // if focused (high). Explicit per-camera qualities are honoured as set.
        let quality = AppSettings.shared.effectiveStreamQuality(for: cameraId)
            .resolve(focused: true)
        let camera = self.camera
        // The attempt shows the spinner; a failure brings the overlay back.
        streamState.isFailed = false
        streamTask = Task { [weak self] in
            let stream = await service.createPinnedStreamURL(for: camera, quality: quality.apiValue)
            guard let self, !Task.isCancelled else { return }
            self.streamTask = nil
            guard let stream else {
                self.streamFailed(reason: nil)
                return
            }
            self.connectedQuality = stream.quality
            self.client.connect(to: stream.url, pinKey: self.service?.controllerAddress?.pinKey)
            // Negotiate audio (muted by default) and decode capture frames so the
            // window's mute and snapshot controls work without a reconnect.
            self.client.setMuted(true)
            self.client.setAudioActive(true)
            self.client.setCaptureActive(true)
        }
    }

    // MARK: Connection change

    /// Stops the stream and frees its allocation (see the manager). Idempotent:
    /// called on every keystroke of an address or API-key edit.
    func suspendForConnectionChange() {
        retryTask?.cancel()
        retryTask = nil
        streamTask?.cancel()
        streamTask = nil
        guard connectedQuality != nil else { return }
        // The camera may not exist at the new address; don't leave its last
        // frame on screen as if it were still live.
        client.disconnect(clearingPicture: true)
        releaseAllocation()
        stopSecondaryLens()
        streamState.isFailed = false
        streamState.reason = nil
    }

    /// Starts over against the new connection, without the backoff the old
    /// one may have built up.
    func resumeAfterConnectionChange() {
        recovery.recovered()
        reconnect()
    }

    // MARK: Recovery

    /// The URL POST failed (`reason` nil) or the client lost its session.
    /// Frees the allocation — it may already be gone server-side, and a live
    /// one would leak once a fresh URL replaces it — and schedules a fresh-URL
    /// attempt on the backoff. Mirrors the .NET coordinator's
    /// `OnAllocationLost`.
    private func streamFailed(reason: String?) {
        // One pending attempt at a time; a POST in flight reports for itself.
        guard retryTask == nil, streamTask == nil, let delay = recovery.failed() else { return }
        RTSPClient.log("[Pinned] \(camera.name): stream failed (\(reason ?? "no stream URL")); "
            + "fresh URL in \(Int(delay))s")
        streamState.isFailed = true
        streamState.reason = reason
        client.disconnect()
        releaseAllocation()
        retryTask = Task { [weak self] in
            do {
                try await Task.sleep(for: .seconds(delay))
            } catch {
                return // cancelled: torn down, or a manual reconnect took over
            }
            self?.reconnect()
        }
    }

    /// Starts a fresh-URL attempt now (Reconnect button, camera back online,
    /// or the backoff elapsing). The backoff keeps its place until a frame paints.
    private func reconnect() {
        retryTask?.cancel()
        retryTask = nil
        guard streamTask == nil else { return }
        if connectedQuality != nil {
            client.disconnect()
            releaseAllocation()
        }
        startStream()
    }

    /// The controller's certificate changed (streams can't connect until the
    /// user trusts it) or was just trusted — then reconnect right away rather
    /// than waiting out the backoff the rejected attempts built up.
    private func certificateChanged(_ changed: Bool) {
        streamState.certificateChanged = changed
        guard !changed, streamState.isFailed else { return }
        recovery.recovered()
        reconnect()
    }

    private func streamRecovered() {
        recovery.recovered()
        streamState.isFailed = false
        streamState.reason = nil
    }

    private func releaseAllocation() {
        guard let quality = connectedQuality else { return }
        connectedQuality = nil
        service?.releasePinnedStream(for: cameraId, quality: quality)
    }

    // MARK: Aspect ratio

    private func applyAspect(_ dims: CGSize) {
        guard dims.width > 0, dims.height > 0 else { return }
        let ar = dims.width / dims.height
        panel.contentAspectRatio = NSSize(width: dims.width, height: dims.height)
        AppSettings.shared.cacheVideoDimensions(dims, for: cameraId)
        if abs(ar - aspect) > 0.001 {
            aspect = ar
            onAspectChanged?()
        }
        // Resize to the true aspect only once, and only when we didn't restore a
        // user-sized frame — otherwise respect what the user (or last session)
        // chose and just keep the ratio locked from here on.
        guard !lockedAspect else { return }
        lockedAspect = true
        guard !restoredSavedFrame else { return }
        let size = PinnedWindowGeometry.defaultSize(aspectRatio: ar)
        guard size != panel.frame.size else { return }
        isAdjustingFrame = true
        // Keep the top-left corner anchored while the height changes.
        var frame = panel.frame
        frame.origin.y += frame.size.height - size.height
        frame.size = size
        panel.setFrame(Self.clamp(frame), display: true)
        isAdjustingFrame = false
        persistFrame()
    }

    // MARK: Geometry helpers

    private static func initialFrame(saved: NSRect?, aspect: CGFloat,
                                     cascadeIndex: Int) -> NSRect {
        if let saved { return clamp(saved) }
        let size = PinnedWindowGeometry.defaultSize(aspectRatio: aspect)
        let screen = (NSScreen.main ?? NSScreen.screens.first)?.visibleFrame
            ?? NSRect(x: 0, y: 0, width: 1280, height: 800)
        let inset: CGFloat = 16
        let step = CGFloat(cascadeIndex) * 28
        // Bottom-right corner: the popover anchors to the menu bar (top), so this
        // keeps a new window clear of it. Extra windows cascade up and to the left.
        let x = screen.maxX - size.width - inset - step
        let y = screen.minY + inset + step
        return clamp(NSRect(x: x, y: y, width: size.width, height: size.height))
    }

    /// Keep a frame fully within a visible screen. Picks the screen it overlaps
    /// most (falling back to main, e.g. a monitor was disconnected since last
    /// launch) and shifts the origin so no edge spills off. A window larger than
    /// the work area is pinned so its top-left stays visible.
    private static func clamp(_ frame: NSRect) -> NSRect {
        let screens = NSScreen.screens
        let best = screens.max { overlapArea($0.visibleFrame, frame) < overlapArea($1.visibleFrame, frame) }
        let vf = (best ?? NSScreen.main ?? screens.first)?.visibleFrame
            ?? NSRect(x: 0, y: 0, width: 1280, height: 800)

        var f = frame
        f.origin.x = f.width <= vf.width
            ? min(max(f.minX, vf.minX), vf.maxX - f.width)
            : vf.minX
        f.origin.y = f.height <= vf.height
            ? min(max(f.minY, vf.minY), vf.maxY - f.height)
            : vf.maxY - f.height
        return f
    }

    /// Area of the intersection of two rects (0 when they don't overlap).
    private static func overlapArea(_ a: NSRect, _ b: NSRect) -> CGFloat {
        let i = a.intersection(b)
        return i.isNull ? 0 : i.width * i.height
    }

    private func persistFrame() {
        guard !isPopUp else { return }
        AppSettings.shared.setPinnedFrame(panel.frame, for: cameraId)
    }

    /// Streams the camera's second lens into an inset for the rest of this
    /// window's life. No-op for a single-lens camera or once it is showing.
    /// A failed attempt just leaves the inset off: the main view is what the
    /// window is for, so it is not retried.
    func showSecondaryLens() {
        guard let lens = camera.secondaryLens, let service,
              insetTask == nil, insetQuality == nil else { return }
        let camera = self.camera
        insetTask = Task { [weak self] in
            let stream = await service.createPinnedStreamURL(for: camera, quality: lens.quality)
            guard let self, !Task.isCancelled else { return }
            self.insetTask = nil
            guard let stream else {
                RTSPClient.log("[Pinned] \(camera.name): no \(lens.quality) stream for the inset")
                return
            }
            self.insetQuality = stream.quality
            self.streamState.insetLabel = lens.label
            self.insetClient.connect(to: stream.url, pinKey: self.service?.controllerAddress?.pinKey)
        }
    }

    /// Outlines the window while a detection is in progress on its camera.
    func setAlerting(_ alerting: Bool) {
        streamState.isAlerting = alerting
    }

    /// Takes the second-lens inset off again (a pinned window's detection ended).
    func hideSecondaryLens() {
        stopSecondaryLens()
    }

    private func stopSecondaryLens() {
        insetTask?.cancel()
        insetTask = nil
        insetClient.disconnect()
        if let quality = insetQuality {
            insetQuality = nil
            service?.releasePinnedStream(for: cameraId, quality: quality)
        }
        streamState.insetLabel = nil
    }

    /// Moves a stacked pop-up to its slot. Animated moves finish later, so
    /// the delegate callbacks they cause are told apart from the user's own
    /// drags by counting the placements still in flight.
    func place(_ frame: NSRect, animated: Bool) {
        guard panel.frame != frame else { return }
        placements += 1
        NSAnimationContext.runAnimationGroup({ context in
            context.duration = animated ? 0.22 : 0
            context.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)
            panel.animator().setFrame(frame, display: true)
        }, completionHandler: { [weak self] in
            Task { @MainActor in self?.placements -= 1 }
        })
    }

    /// The user pinned this pop-up: keep it, where it is, as their own window.
    func makePermanent() {
        isPopUp = false
        AppSettings.shared.setPinned(cameraId, frame: panel.frame)
    }

    private func frameChangedByUser() {
        if isPopUp {
            if placements == 0 { onMovedByUser?(cameraId) }
        } else {
            persistFrame()
        }
    }

    // MARK: NSWindowDelegate

    func windowDidMove(_ notification: Notification) {
        guard !isAdjustingFrame else { return }
        frameChangedByUser()
    }

    func windowDidResize(_ notification: Notification) {
        guard !isAdjustingFrame else { return }
        frameChangedByUser()
    }
}

// MARK: - View

/// A pinned window's stream failure, published by its controller so the view
/// can show why the feed is gone while the next fresh-URL attempt is pending.
@MainActor
final class PinnedStreamState: ObservableObject {
    /// True between a failure and the next attempt.
    @Published var isFailed = false
    /// The client's reason, when it gave one (nil when the URL POST failed).
    @Published var reason: String?
    /// The controller's certificate changed; the failure overlay offers review.
    @Published var certificateChanged = false
    /// Name of the second lens while its inset is wanted; nil otherwise.
    @Published var insetLabel: String?
    /// A detection is in progress on this (user-pinned) window's camera.
    @Published var isAlerting = false
}

/// The contents of a pinned floating window: the live feed plus hover chrome
/// (camera name, mute, snapshot, close). Reuses `ProtectStreamView` for display
/// and `AuroraFocusIconButton` for the controls.
struct PinnedCameraView: View {
    @ObservedObject var client: RTSPClient
    /// The second lens's stream; draws nothing until it has a frame.
    @ObservedObject var inset: RTSPClient
    @ObservedObject var stream: PinnedStreamState
    let cameraName: String
    let onReconnect: () -> Void
    let onReviewCertificate: () -> Void
    let onClose: () -> Void

    @State private var hover = false
    @State private var toast: String?
    @State private var toastGen = 0

    var body: some View {
        ZStack {
            Color.black
            ProtectStreamView(displayLayer: client.displayLayer, videoGravity: .resizeAspect)
            // Drag anywhere outside the controls to move the window (disabled
            // while the failure overlay is showing so its pill button takes clicks).
            if client.hasFrame || !stream.isFailed {
                WindowDragArea()
            }

            if !client.hasFrame {
                if stream.isFailed {
                    failedOverlay
                } else {
                    ProgressView()
                        .controlSize(.small)
                        .tint(.white)
                        .allowsHitTesting(false)
                }
            }

            if let label = stream.insetLabel, inset.hasFrame {
                secondaryLensInset(label: label)
            }

            chrome
                .opacity(hover ? 1 : 0)
                .animation(.easeInOut(duration: 0.15), value: hover)
                .allowsHitTesting(hover)

            if let toast {
                VStack {
                    Spacer()
                    Text(toast)
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(.white)
                        .padding(.horizontal, 10).padding(.vertical, 5)
                        .background(Color.black.opacity(0.7))
                        .clipShape(Capsule())
                        .padding(.bottom, 10)
                        .transition(.opacity)
                }
                .allowsHitTesting(false)
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(
            RoundedRectangle(cornerRadius: 10)
                .stroke(Color.white.opacity(0.12), lineWidth: 0.5)
        )
        .overlay(
            // Drawn inside the edge so the clip shape doesn't cut it in half.
            RoundedRectangle(cornerRadius: 10)
                .strokeBorder(Color.accentColor, lineWidth: 3)
                .opacity(stream.isAlerting ? 1 : 0)
                .animation(.easeInOut(duration: 0.25), value: stream.isAlerting)
                .allowsHitTesting(false)
        )
        .onHover { hover = $0 }
        .preferredColorScheme(.dark)
    }

    /// The second lens, bottom-left (the resize grip owns bottom-right). It
    /// takes no clicks, so the window still drags from over it.
    private func secondaryLensInset(label: String) -> some View {
        GeometryReader { geo in
            let dims = inset.videoDimensions
            let aspect = dims.width > 0 && dims.height > 0 ? dims.width / dims.height : 4.0 / 3.0
            let width = max(96, geo.size.width * 0.3)
            VStack {
                Spacer()
                HStack {
                    ProtectStreamView(displayLayer: inset.displayLayer, videoGravity: .resizeAspect)
                        .frame(width: width, height: width / aspect)
                        .background(Color.black)
                        .clipShape(RoundedRectangle(cornerRadius: 6))
                        .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.white.opacity(0.35), lineWidth: 1))
                        .shadow(color: .black.opacity(0.5), radius: 4, y: 1)
                        .accessibilityLabel(label)
                    Spacer()
                }
            }
            .padding(8)
        }
        .allowsHitTesting(false)
    }

    /// Shown between recovery attempts. Only the button takes clicks, so the
    /// window can still be dragged from anywhere else.
    private var failedOverlay: some View {
        ZStack {
            Color.black.opacity(0.45)
                .allowsHitTesting(false)
            VStack(spacing: 6) {
                if stream.certificateChanged {
                    certificateContent
                } else {
                    failureContent
                }
            }
        }
    }

    private var certificateContent: some View {
        Group {
            Group {
                Image(systemName: "lock.trianglebadge.exclamationmark")
                    .font(.system(size: 18))
                    .foregroundColor(AuroraTokens.statusOrange)
                Text("Controller certificate changed")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundColor(.white)
                    .multilineTextAlignment(.center)
            }
            .allowsHitTesting(false)
            Button("Review Certificate…", action: onReviewCertificate)
                .buttonStyle(AuroraStatePillButtonStyle(primary: true))
        }
    }

    private var failureContent: some View {
        Group {
            Group {
                Image(systemName: "xmark.octagon")
                    .font(.system(size: 18))
                    .foregroundColor(AuroraTokens.statusRed)
                Text("Stream unavailable")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundColor(.white)
            }
            .allowsHitTesting(false)
            Button("Reconnect", action: onReconnect)
                .buttonStyle(AuroraStatePillButtonStyle(primary: true))
            if let reason = stream.reason {
                Text(reason)
                    .font(.system(size: 9.5, design: .monospaced))
                    .foregroundColor(.white.opacity(0.55))
                    .multilineTextAlignment(.center)
                    .lineLimit(3)
                    .padding(.horizontal, 8)
                    .allowsHitTesting(false)
            }
        }
    }

    private var chrome: some View {
        VStack {
            HStack(spacing: 6) {
                HStack(spacing: 5) {
                    if client.hasFrame { AuroraRecDot(size: 5) }
                    Text(cameraName)
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(.white)
                        .lineLimit(1)
                }
                .padding(.horizontal, 7).padding(.vertical, 3)
                .background(Color.black.opacity(0.6))
                .clipShape(Capsule())

                Spacer(minLength: 4)

                HStack(spacing: 1) {
                    if client.hasAudio {
                        PinnedIconButton(
                            systemName: client.isMuted ? "speaker.slash.fill" : "speaker.wave.2.fill",
                            help: client.isMuted ? String(localized: "Unmute") : String(localized: "Mute"),
                            action: toggleMute)
                            .frame(width: 24, height: 24)
                    }
                    PinnedIconButton(systemName: "camera",
                                     help: String(localized: "Save snapshot"),
                                     action: captureSnapshot)
                        .frame(width: 24, height: 24)
                    PinnedIconButton(systemName: "xmark",
                                     help: String(localized: "Close"),
                                     action: onClose)
                        .frame(width: 24, height: 24)
                }
                .padding(2)
                .background(Color.black.opacity(0.6))
                .clipShape(RoundedRectangle(cornerRadius: 7))
            }
            .padding(8)

            Spacer()

            // Bottom-right corner grip: drag to resize, aspect-ratio preserved.
            HStack {
                Spacer()
                ResizeGrip()
                    .padding(6)
            }
        }
    }

    private func toggleMute() { client.setMuted(!client.isMuted) }

    private func captureSnapshot() {
        let text = PinnedSnapshot.capture(from: client)
        showToast(text)
    }

    private func showToast(_ text: String) {
        toastGen &+= 1
        let gen = toastGen
        withAnimation(.easeInOut(duration: 0.2)) { toast = text }
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.6) {
            if gen == toastGen { withAnimation(.easeInOut(duration: 0.3)) { toast = nil } }
        }
    }
}

// MARK: - Window drag & chrome buttons

/// AppKit-backed toolbar icon button for floating/pop-up windows.
///
/// Pure SwiftUI `.plain` buttons inside `NSHostingView` do not create `NSView`
/// subviews, so `PinnedPanel.sendEvent`'s `contentView.hitTest(_:)` previously
/// hit `WindowDragNSView` underneath them and swallowed every click into a
/// window drag. Being a real `NSView` with `acceptsFirstMouse` = `true` ensures
/// Unmute, Snapshot, and Close win hit-testing and fire on the first click even
/// while QuickProtect is in the background.
private struct PinnedIconButton: NSViewRepresentable {
    let systemName: String
    let help: String
    let action: () -> Void

    func makeNSView(context: Context) -> PinnedIconButtonNSView {
        let v = PinnedIconButtonNSView()
        v.update(systemName: systemName, help: help, action: action)
        return v
    }

    func updateNSView(_ nsView: PinnedIconButtonNSView, context: Context) {
        nsView.update(systemName: systemName, help: help, action: action)
    }
}

private final class PinnedIconButtonNSView: NSView {
    private static let buttonSize: CGFloat = 24
    private var systemName = ""
    private var action: (() -> Void)?
    private var isHovered = false
    private var isPressed = false
    private var trackingArea: NSTrackingArea?

    override var intrinsicContentSize: NSSize {
        NSSize(width: Self.buttonSize, height: Self.buttonSize)
    }

    override var mouseDownCanMoveWindow: Bool { false }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    func update(systemName: String, help: String, action: @escaping () -> Void) {
        let iconChanged = self.systemName != systemName
        self.systemName = systemName
        self.action = action
        self.toolTip = help
        setAccessibilityRole(.button)
        setAccessibilityLabel(help)
        if iconChanged { needsDisplay = true }
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let trackingArea { removeTrackingArea(trackingArea) }
        let area = NSTrackingArea(
            rect: bounds,
            options: [.mouseEnteredAndExited, .activeAlways, .inVisibleRect],
            owner: self,
            userInfo: nil
        )
        addTrackingArea(area)
        trackingArea = area
    }

    override func mouseEntered(with event: NSEvent) {
        isHovered = true
        needsDisplay = true
    }

    override func mouseExited(with event: NSEvent) {
        isHovered = false
        needsDisplay = true
    }

    override func mouseDown(with event: NSEvent) {
        isPressed = true
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        let inside = bounds.contains(convert(event.locationInWindow, from: nil))
        isPressed = false
        needsDisplay = true
        if inside { action?() }
    }

    override func draw(_ dirtyRect: NSRect) {
        if isPressed || isHovered {
            let bgAlpha: CGFloat = isPressed ? 0.16 : 0.08
            NSColor.white.withAlphaComponent(bgAlpha).setFill()
            NSBezierPath(roundedRect: bounds, xRadius: 5, yRadius: 5).fill()
        }
        guard let base = NSImage(systemSymbolName: systemName, accessibilityDescription: nil) else { return }
        let config = NSImage.SymbolConfiguration(pointSize: 12, weight: .regular)
        let img = base.withSymbolConfiguration(config) ?? base
        let size = img.size
        let rect = NSRect(
            x: (bounds.width - size.width) / 2,
            y: (bounds.height - size.height) / 2,
            width: size.width,
            height: size.height
        )
        let tinted = NSImage(size: size, flipped: false) { drawRect in
            img.draw(in: drawRect)
            NSColor.white.withAlphaComponent(self.isHovered || self.isPressed ? 1.0 : 0.75).setFill()
            drawRect.fill(using: .sourceAtop)
            return true
        }
        tinted.draw(in: rect)
    }
}

/// Borderless panel that moves when dragged by its video and notifies
/// `onVideoClick` when clicked without dragging. Separating click from drag
/// via a 4pt threshold lets clicking an alert pop-up open camera playback while
/// dragging anywhere on the video still moves the window smoothly.
private final class PinnedPanel: NSPanel {
    private static let dragThreshold: CGFloat = 4
    private var pendingDragDownEvent: NSEvent?
    private var downScreenPoint: NSPoint = .zero
    /// True once a drag has crossed `dragThreshold` until mouse-up.
    private var isMoving = false
    /// Called when the user clicks (mouse-down + mouse-up under `dragThreshold`)
    /// on `WindowDragNSView`.
    var onVideoClick: (() -> Void)?

    override var canBecomeKey: Bool { true }

    override func sendEvent(_ event: NSEvent) {
        switch event.type {
        case .leftMouseDown:
            isMoving = false
            pendingDragDownEvent = nil
            if let content = contentView,
               content.hitTest(content.convert(event.locationInWindow, from: nil)) is WindowDragNSView {
                pendingDragDownEvent = event
                downScreenPoint = NSEvent.mouseLocation
                return
            }
        case .leftMouseDragged:
            if pendingDragDownEvent != nil {
                let now = NSEvent.mouseLocation
                if hypot(now.x - downScreenPoint.x, now.y - downScreenPoint.y) >= Self.dragThreshold {
                    pendingDragDownEvent = nil
                    isMoving = true
                    performDrag(with: event)
                }
                return
            }
            if isMoving { return }
        case .leftMouseUp:
            if pendingDragDownEvent != nil {
                pendingDragDownEvent = nil
                onVideoClick?()
                return
            }
            if isMoving {
                isMoving = false
                return
            }
        default:
            break
        }
        super.sendEvent(event)
    }
}

/// Marks where a drag moves the window: everywhere over the video that the
/// controls and the resize grip don't cover (they sit above it and win the
/// hit test).
private struct WindowDragArea: NSViewRepresentable {
    func makeNSView(context: Context) -> NSView { WindowDragNSView() }
    func updateNSView(_ nsView: NSView, context: Context) {}
}

private final class WindowDragNSView: NSView {
    // `PinnedPanel` starts the drag; don't let AppKit start a second one.
    override var mouseDownCanMoveWindow: Bool { false }
    // The pinned panel is non-activating; accept the first click without focus.
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

// MARK: - Resize grip

/// Bottom-right corner affordance for resizing a borderless pinned window.
/// The visible chevron is SwiftUI; the transparent `WindowResizeHandle` on top
/// captures the drag and resizes the window directly (keeping aspect ratio).
private struct ResizeGrip: View {
    var body: some View {
        ZStack {
            Image(systemName: "arrow.down.right")
                .font(.system(size: 9, weight: .bold))
                .foregroundStyle(.white.opacity(0.8))
                .frame(width: 18, height: 18)
                .background(Color.black.opacity(0.55))
                .clipShape(RoundedRectangle(cornerRadius: 5))
            WindowResizeHandle()
        }
        .frame(width: 20, height: 20)
        .help(String(localized: "Drag to resize"))
    }
}

private struct WindowResizeHandle: NSViewRepresentable {
    func makeNSView(context: Context) -> NSView { ResizeHandleNSView() }
    func updateNSView(_ nsView: NSView, context: Context) {}
}

/// Transparent NSView that resizes its window on drag. Width follows the cursor;
/// height is derived from the window's locked aspect ratio. The top-left corner
/// stays anchored, so the window grows toward the cursor. `setFrame` isn't bound
/// by `contentAspectRatio` (that only constrains the system's own resize), so we
/// constrain explicitly via `PinnedWindowGeometry`.
private final class ResizeHandleNSView: NSView {
    private var anchorLeft: CGFloat = 0
    private var anchorTop: CGFloat = 0
    /// True only between this view's own mouse-down and mouse-up. A window move
    /// starts in `PinnedPanel.sendEvent`, which never forwards its mouse-down,
    /// so AppKit keeps routing that gesture's drag events to whichever view
    /// took the last forwarded mouse-down. After a resize that is this view,
    /// and without the flag it would resize against a stale anchor while the
    /// system moves the window.
    private var isResizing = false

    // Don't let `isMovableByWindowBackground` hijack the drag as a window move.
    override var mouseDownCanMoveWindow: Bool { false }
    // The pinned panel is non-activating; accept the first click without focus.
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func resetCursorRects() { addCursorRect(bounds, cursor: .crosshair) }

    override func mouseDown(with event: NSEvent) {
        guard let window else { return }
        anchorLeft = window.frame.minX
        anchorTop = window.frame.maxY
        isResizing = true
    }

    override func mouseUp(with event: NSEvent) {
        isResizing = false
    }

    override func mouseDragged(with event: NSEvent) {
        guard isResizing, let window else { return }
        let ca = window.contentAspectRatio
        let aspect = (ca.width > 0 && ca.height > 0)
            ? ca.width / ca.height : PinnedWindowGeometry.fallbackAspect
        let mouse = NSEvent.mouseLocation
        let size = PinnedWindowGeometry.constrain(
            NSSize(width: mouse.x - anchorLeft, height: 0), toAspectRatio: aspect)
        window.setFrame(
            NSRect(x: anchorLeft, y: anchorTop - size.height,
                   width: size.width, height: size.height),
            display: true)
    }
}

// MARK: - Snapshot helper

/// Writes the pinned stream's current frame to the configured destination
/// (clipboard or folder) and returns a localized confirmation for the toast.
/// Mirrors the focus-view snapshot, scoped to the single pinned client.
@MainActor
enum PinnedSnapshot {
    private static let timestamp: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "yyyy-MM-dd-HH-mm-ss"
        f.locale = Locale(identifier: "en_US_POSIX")
        return f
    }()

    static func capture(from client: RTSPClient) -> String {
        let destination = AppSettings.shared.snapshotDestination
        if destination == .folder, AppSettings.shared.resolveSnapshotFolder() == nil {
            return String(localized: "Choose a snapshot folder in Settings")
        }
        guard let image = client.snapshotCGImage() else {
            return String(localized: "Capturing…")
        }
        switch destination {
        case .clipboard:
            let nsImage = NSImage(cgImage: image,
                                  size: NSSize(width: image.width, height: image.height))
            NSPasteboard.general.clearContents()
            NSPasteboard.general.writeObjects([nsImage])
            return String(localized: "Copied to clipboard")
        case .folder:
            return saveToFolder(image) ? String(localized: "Snapshot saved")
                                       : String(localized: "Snapshot failed")
        }
    }

    private static func saveToFolder(_ image: CGImage) -> Bool {
        guard let folder = AppSettings.shared.resolveSnapshotFolder() else { return false }
        let rep = NSBitmapImageRep(cgImage: image)
        guard let png = rep.representation(using: .png, properties: [:]) else { return false }
        let name = "QuickProtect-\(timestamp.string(from: Date())).png"
        let didAccess = folder.startAccessingSecurityScopedResource()
        defer { if didAccess { folder.stopAccessingSecurityScopedResource() } }
        do {
            try png.write(to: folder.appendingPathComponent(name))
            return true
        } catch {
            RTSPClient.log("[Snapshot] pinned save failed: \(error.localizedDescription)")
            return false
        }
    }
}
