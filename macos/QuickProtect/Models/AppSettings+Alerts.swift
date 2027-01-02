import Foundation

/// What a detection on a camera does while nobody is looking at its tile.
enum AlertMode: String, CaseIterable, Sendable {
    case off, notification, liveVideo

    var displayName: String {
        switch self {
        case .off:          return String(localized: "Off")
        case .notification: return String(localized: "Notification")
        case .liveVideo:    return String(localized: "Live video")
        }
    }
}

// MARK: - Detection alerts: per camera whether and for what. Global like pins,
// not part of a layout profile.

extension AppSettings {

    func alertMode(for id: String) -> AlertMode {
        alertModes[id].flatMap(AlertMode.init(rawValue:)) ?? .off
    }

    func setAlertMode(_ mode: AlertMode, for ids: [String]) {
        var modes = alertModes
        // Off is the default, so the stored cameras are exactly those that alert.
        for id in ids { modes[id] = mode == .off ? nil : mode.rawValue }
        defaults.set(modes, forKey: Keys.alertModes)
        objectWillChange.send()
    }

    /// Cameras whose alerts are on, whether or not they are paused.
    var alertingCameraIDs: Set<String> {
        Set(alertModes.filter { AlertMode(rawValue: $0.value) != nil }.keys)
    }

    /// Whether any camera alerts this way.
    func usesAlertMode(_ mode: AlertMode) -> Bool { alertModes.values.contains(mode.rawValue) }

    /// For cameras that are gone with their site.
    func forgetAlerts(for ids: Set<String>) {
        guard !ids.isEmpty else { return }
        for key in [Keys.alertModes, Keys.alertKinds] {
            guard let stored = defaults.dictionary(forKey: key) else { continue }
            defaults.set(stored.filter { !ids.contains($0.key) }, forKey: key)
        }
        defaults.set((defaults.stringArray(forKey: Keys.rungCameras) ?? []).filter { !ids.contains($0) },
                     forKey: Keys.rungCameras)
        objectWillChange.send()
    }

    private var alertModes: [String: String] {
        (defaults.dictionary(forKey: Keys.alertModes) as? [String: String]) ?? [:]
    }

    /// The detections `camera` alerts for. Kept while its alerts are off, so
    /// turning them back on restores the choice. Until the user chooses: what
    /// usually matters, else whatever objects the camera tells apart, else
    /// motion. Always with rings, which a doorbell may not offer before its first.
    func alertKinds(for camera: Camera) -> Set<ActivityKind> {
        if let raw = (defaults.dictionary(forKey: Keys.alertKinds) as? [String: [String]])?[camera.id] {
            return Set(raw.compactMap(ActivityKind.init(rawValue:)))
        }
        let objects = Set(camera.supportedActivity()).intersection([.person, .vehicle, .animal, .package])
        let usual = objects.intersection([.person, .package])
        return (usual.isEmpty ? (objects.isEmpty ? [.motion] : objects) : usual).union([.ring])
    }

    func setAlertKinds(_ kinds: Set<ActivityKind>, for id: String) {
        var dict = (defaults.dictionary(forKey: Keys.alertKinds) as? [String: [String]]) ?? [:]
        dict[id] = kinds.sorted().map(\.rawValue)
        defaults.set(dict, forKey: Keys.alertKinds)
        objectWillChange.send()
    }

    // MARK: - Doorbells

    /// Cameras that have rung: the controller doesn't say which are doorbells
    /// (see `Camera.supportedActivity`).
    func hasRung(_ id: String) -> Bool {
        defaults.stringArray(forKey: Keys.rungCameras)?.contains(id) ?? false
    }

    func noteRing(_ id: String) {
        guard !hasRung(id) else { return }
        defaults.set((defaults.stringArray(forKey: Keys.rungCameras) ?? []) + [id], forKey: Keys.rungCameras)
        objectWillChange.send()
    }
}
