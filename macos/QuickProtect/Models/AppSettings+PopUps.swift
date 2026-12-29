import Foundation

// MARK: - Per-camera detection pop-ups: on/off and which detections trigger one.

extension AppSettings {

    /// Whether a detection on this camera opens its floating window. Off
    /// until the user turns it on; the dict only holds explicit choices.
    func popUpEnabled(for id: String) -> Bool {
        let dict = defaults.dictionary(forKey: Keys.popUpCameras) as? [String: Bool]
        return dict?[id] ?? false
    }

    func setPopUpEnabled(_ on: Bool, for id: String) {
        var dict = (defaults.dictionary(forKey: Keys.popUpCameras) as? [String: Bool]) ?? [:]
        dict[id] = on
        defaults.set(dict, forKey: Keys.popUpCameras)
        objectWillChange.send()
    }

    /// The detections that open this camera's window. Kept while pop-ups are
    /// switched off for the camera, so turning them back on restores the choice.
    func popUpTriggers(for id: String) -> Set<DetectionTrigger> {
        guard let dict = defaults.dictionary(forKey: Keys.popUpTriggers) as? [String: [String]],
              let raw = dict[id] else { return DetectionTrigger.defaults }
        return Set(raw.compactMap(DetectionTrigger.init(rawValue:)))
    }

    func setPopUpTriggers(_ triggers: Set<DetectionTrigger>, for id: String) {
        var dict = (defaults.dictionary(forKey: Keys.popUpTriggers) as? [String: [String]]) ?? [:]
        dict[id] = triggers.map(\.rawValue).sorted()
        defaults.set(dict, forKey: Keys.popUpTriggers)
        objectWillChange.send()
    }

    // MARK: - Browser URL builder (Local address vs unifi.ui.com)

    /// Builds the browser URL for a Protect web route (such as
    /// `"protect/timelapse/<cameraId>"`), respecting `browserTarget`.
    /// When `browserTarget == .unifiPortal`, accepts either a pasted
    /// `https://unifi.ui.com/consoles/<id>/...` link or a raw `<id>`, falling
    /// back to `https://unifi.ui.com` when `unifiPortalConsole` is empty.
    func protectBrowserURL(localAddress: String?, path: String) -> URL? {
        let cleanPath = path.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        switch browserTarget {
        case .local:
            guard let raw = localAddress, let addr = ControllerAddress.parse(raw) else { return nil }
            return cleanPath.isEmpty
                ? URL(string: addr.httpsBase)
                : URL(string: "\(addr.httpsBase)/\(cleanPath)")
        case .unifiPortal:
            guard let consoleID = Self.extractUnifiConsoleSegment(from: unifiPortalConsole) else {
                return URL(string: "https://unifi.ui.com")
            }
            return cleanPath.isEmpty
                ? URL(string: "https://unifi.ui.com/consoles/\(consoleID)")
                : URL(string: "https://unifi.ui.com/consoles/\(consoleID)/\(cleanPath)")
        }
    }

    /// Extracts the `{console_id}` (or `{console_id}:{site_id}`) segment from
    /// either a pasted `https://unifi.ui.com/consoles/...` URL or a bare ID.
    nonisolated static func extractUnifiConsoleSegment(from raw: String) -> String? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        if let range = trimmed.range(of: "/consoles/", options: .caseInsensitive) {
            let after = trimmed[range.upperBound...]
            let segment = after.prefix { $0 != "/" && $0 != "?" && $0 != "#" }
            return segment.isEmpty ? nil : String(segment)
        }
        // Bare console ID (ignore if they pasted just "https://unifi.ui.com" with no console path).
        if trimmed.localizedCaseInsensitiveContains("unifi.ui.com") {
            return nil
        }
        let segment = trimmed
            .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
            .prefix { $0 != "/" && $0 != "?" && $0 != "#" && !$0.isWhitespace }
        return segment.isEmpty ? nil : String(segment)
    }
}
