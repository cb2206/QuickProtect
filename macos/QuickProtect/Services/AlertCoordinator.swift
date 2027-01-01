import Foundation

/// One detection the user is to be told about.
struct CameraAlert: Sendable {
    let eventID: String
    let camera: Camera
    /// The most urgent of the detection types the user chose for the camera.
    let kind: ActivityKind
    let startedAt: Date
}

/// Decides which detections become an alert. One per detection: whatever
/// follows about the same event stays quiet, whether it was shown, paused away
/// or already in view.
@MainActor
final class AlertCoordinator {
    private let settings: AppSettings
    private let camera: (String) -> Camera?
    private let refreshCameras: () async -> Void
    /// Somebody can see this camera's highlighted tile right now.
    private let isInView: (String) -> Bool
    private let present: (CameraAlert, AlertMode) -> Void
    private var settled = RecentIDs(capacity: 512)
    /// The latest search for a camera no site has listed yet, per camera id.
    private var lookups: [String: (task: Task<Void, Never>, startedAt: Date)] = [:]
    private static let lookupInterval: TimeInterval = 30

    /// - Parameter camera: the camera for an event's device id; nil while its
    ///   site hasn't delivered a list, which `refreshCameras` then asks for.
    init(settings: AppSettings,
         camera: @escaping (String) -> Camera?,
         refreshCameras: @escaping () async -> Void,
         isInView: @escaping (String) -> Bool,
         present: @escaping (CameraAlert, AlertMode) -> Void) {
        self.settings = settings
        self.camera = camera
        self.refreshCameras = refreshCameras
        self.isInView = isInView
        self.present = present
    }

    func handle(_ detection: CameraDetection) {
        handle(detection, camera: camera(detection.cameraID))
    }

    private func handle(_ detection: CameraDetection, camera: Camera?) {
        if detection.kinds.contains(.ring) { settings.noteRing(detection.cameraID) }
        let mode = settings.alertMode(for: detection.cameraID)
        // Begun while alerts were paused, off, or the app wasn't running.
        if detection.predatesFeed { settled.insert(detection.eventID) }
        guard mode != .off, !settled.contains(detection.eventID) else { return }
        guard let camera else {
            // The feed can be up before the camera list is: at login, or after
            // the console was unreachable when the panel last opened.
            let lookup = lookUp(detection.cameraID)
            Task { [weak self] in
                await lookup.value
                guard let self, let camera = self.camera(detection.cameraID) else { return }
                self.handle(detection, camera: camera)
            }
            return
        }
        // Not settled without a match: a later update may name a chosen type.
        guard let kind = detection.kinds.intersection(settings.alertKinds(for: camera)).min() else { return }
        settled.insert(detection.eventID)

        let inView = isInView(camera.id)
        RTSPClient.log("[Alerts] \(kind.rawValue) on \(camera.name): "
            + (settings.alertsPaused ? "paused" : inView ? "tile in view" : mode.rawValue))
        guard !settings.alertsPaused, !inView else { return }
        present(CameraAlert(eventID: detection.eventID, camera: camera, kind: kind,
                            startedAt: detection.startedAt ?? Date()), mode)
    }

    /// Asks the sites for their cameras, at most every `lookupInterval`: a site
    /// whose list fails can still send a stream of events.
    private func lookUp(_ cameraID: String) -> Task<Void, Never> {
        if let last = lookups[cameraID], Date().timeIntervalSince(last.startedAt) < Self.lookupInterval { return last.task }
        let task = Task { [refreshCameras] in await refreshCameras() }
        lookups[cameraID] = (task, Date())
        return task
    }
}
