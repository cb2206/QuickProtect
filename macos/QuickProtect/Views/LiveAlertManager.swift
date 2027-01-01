import AppKit

/// The live windows of alerts: one per camera, stacked in a screen corner. They
/// close by themselves (`LiveAlertTiming`), later under the pointer. Only their
/// width is remembered: a window the user moves stays there until it closes.
@MainActor
final class LiveAlertManager {

    /// More would only cover the screen and load the console.
    static let maximumWindows = 4

    private final class Entry {
        let controller: PinnedCameraController
        var timing = LiveAlertTiming()
        /// False once the user has moved or resized the window.
        var isStacked = true

        init(controller: PinnedCameraController) { self.controller = controller }
    }

    /// Oldest first: that one sits in the corner.
    private var entries: [Entry] = []
    private let settings: AppSettings
    private let now: () -> Date
    private let pointer: () -> NSPoint
    private let area: () -> NSRect
    private var clock: Task<Void, Never>?
    /// An alert can come after its detection has ended, when the camera list
    /// was still missing.
    private var ended = RecentIDs(capacity: 64)
    /// Stays the same while windows are open: the main screen changes with
    /// every click on another one, and they must not jump after it.
    private var currentArea: NSRect?

    /// The window's button: show this camera in the panel.
    var onOpenCamera: ((String) -> Void)?

    /// `now`, `pointer` and `area` are replaced by tests.
    init(settings: AppSettings = .shared,
         now: @escaping () -> Date = Date.init,
         pointer: @escaping () -> NSPoint = { NSEvent.mouseLocation },
         area: @escaping () -> NSRect = {
             (NSScreen.main ?? NSScreen.screens.first)?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1280, height: 800)
         }) {
        self.settings = settings
        self.now = now
        self.pointer = pointer
        self.area = area
    }

    var openCameras: [String] { entries.map(\.controller.cameraId) }

    func panel(for cameraID: String) -> NSPanel? { entry(cameraID)?.controller.panel }

    private func entry(_ cameraID: String) -> Entry? {
        entries.first { $0.controller.cameraId == cameraID }
    }

    // MARK: - Opening

    /// Opens a window for the alert, or keeps the camera's window open for it.
    /// True when a window opened. `siteName` as in a notification: nil with one site.
    @discardableResult
    func show(_ alert: CameraAlert, siteName: String? = nil, service: ProtectService) -> Bool {
        let cameraID = alert.camera.id
        let caption = [alert.kind.label, alert.camera.name, siteName].compactMap { $0 }.joined(separator: " · ")
        let isMoment = alert.kind == .ring || ended.contains(alert.eventID)
        if let entry = entry(cameraID) {
            entry.timing.begin(alert.eventID, isMoment: isMoment, now: now())
            entry.controller.setCaption(caption)
            return false
        }
        if entries.count >= Self.maximumWindows {
            close((entries.first { !isUnderPointer($0) } ?? entries[0]).controller.cameraId)
        }
        let visible = currentArea ?? area()
        currentArea = visible
        let options = AlertWindowOptions(
            caption: caption, width: settings.alertWindowWidth,
            limit: visible.insetBy(dx: AlertCorner.margin, dy: AlertCorner.margin).size,
            onOpen: { [weak self] in
                self?.close(cameraID)
                self?.onOpenCamera?(cameraID)
            },
            onFrameChange: { [weak self] in self?.frameChanged(of: cameraID, $0) })
        let entry = Entry(controller: PinnedCameraController(
            camera: alert.camera, service: service, settings: settings, cascadeIndex: 0, alert: options,
            onClose: { [weak self] in self?.close($0) }))
        entry.timing.begin(alert.eventID, isMoment: isMoment, now: now())
        entries.append(entry)
        arrange()
        entry.controller.show()
        startClock()
        return true
    }

    func setPlaceholder(_ image: NSImage, for cameraID: String) {
        entry(cameraID)?.controller.setPlaceholder(image)
    }

    /// Every message about a camera event, for how long the window stays.
    func hear(_ detection: CameraDetection) {
        guard detection.phase == .ended else { return }
        ended.insert(detection.eventID)
        entry(detection.cameraID)?.timing.end(detection.eventID, now: now())
    }

    // MARK: - Closing

    func close(_ cameraID: String) {
        guard let index = entries.firstIndex(where: { $0.controller.cameraId == cameraID }) else { return }
        entries.remove(at: index).controller.teardown()
        arrange()
        if entries.isEmpty {
            clock?.cancel()
            clock = nil
            currentArea = nil
        }
    }

    func closeAll(siteID: String) {
        for entry in entries where entry.controller.siteID == siteID { close(entry.controller.cameraId) }
    }

    func closeAll(unless isWanted: (String) -> Bool = { _ in false }) {
        for id in openCameras where !isWanted(id) { close(id) }
    }

    private func startClock() {
        guard clock == nil else { return }
        clock = Task { [weak self] in
            while !Task.isCancelled {
                do {
                    try await Task.sleep(for: .seconds(1))
                } catch {
                    return  // the last window closed
                }
                self?.closeExpired()
            }
        }
    }

    func closeExpired() {
        let time = now()
        for entry in entries {
            let hold = isUnderPointer(entry) ? LiveAlertTiming.pointerHold : 0
            if entry.timing.closesAt.addingTimeInterval(hold) <= time { close(entry.controller.cameraId) }
        }
    }

    private func isUnderPointer(_ entry: Entry) -> Bool { entry.controller.panel.frame.contains(pointer()) }

    // MARK: - Placing

    /// A screen was added, removed or resized.
    func screensChanged() {
        guard !entries.isEmpty else { return }
        currentArea = area()
        // macOS has moved windows itself; those the user placed may be gone, too.
        for entry in entries { entry.isStacked = true }
        arrange()
    }

    /// Puts the windows the user hasn't moved into the corner.
    func arrange() {
        guard let currentArea else { return }
        let stacked = entries.filter(\.isStacked)
        let frames = settings.alertCorner.frames(for: stacked.map(\.controller.panel.frame.size), in: currentArea)
        for (entry, frame) in zip(stacked, frames) where entry.controller.panel.frame != frame {
            entry.controller.place(frame)
        }
    }

    private func frameChanged(of cameraID: String, _ change: AlertWindowOptions.FrameChange) {
        guard let entry = entry(cameraID) else { return }
        switch change {
        case .fitted:
            break
        case .resized:
            settings.alertWindowWidth = entry.controller.panel.frame.width
            entry.isStacked = false
        case .moved:
            entry.isStacked = false
        }
        arrange()
    }
}
