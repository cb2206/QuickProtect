import Foundation
import UserNotifications

/// Posts alerts as macOS notifications and reports what the user does with them.
@MainActor
final class AlertNotifications: NSObject, ObservableObject {

    enum Permission: Equatable {
        case unknown, notAsked, allowed, denied
        /// macOS refuses without asking: it doesn't know the app, which is so
        /// while it runs from a disk image or a temporary folder.
        case unavailable
    }

    @Published private(set) var permission: Permission = .unknown

    /// A notification was clicked: camera id.
    var onOpenCamera: ((String) -> Void)?
    /// Its second button: camera id and when the detection started.
    var onOpenRecording: ((String, Date) -> Void)?

    private enum Keys {
        static let category = "cameraAlert"
        static let openRecording = "openRecording"
        static let camera = "camera"
        static let startedAt = "startedAt"
    }

    /// Not touched before `start()`: a process without a bundle crashes on it.
    private var center: UNUserNotificationCenter { .current() }

    /// Must run before launch ends, or a click that launched the app is lost.
    func start() {
        center.delegate = self
        let recording = UNNotificationAction(identifier: Keys.openRecording, title: String(localized: "Open Recording"))
        center.setNotificationCategories([UNNotificationCategory(identifier: Keys.category, actions: [recording],
                                                                 intentIdentifiers: [])])
    }

    func refreshPermission() async {
        switch await Self.authorizationStatus() {
        case .denied:        permission = .denied
        case .notDetermined: permission = permission == .unavailable ? .unavailable : .notAsked
        default:             permission = .allowed
        }
    }

    // UserNotifications' own types stay off the main actor: older compilers
    // don't know them as Sendable.
    private nonisolated static func authorizationStatus() async -> UNAuthorizationStatus {
        await UNUserNotificationCenter.current().notificationSettings().authorizationStatus
    }

    private nonisolated static func askForAuthorization() async throws {
        _ = try await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound])
    }

    /// Lets macOS ask the user, once; afterwards this only reads the answer.
    func requestPermission() async {
        var refused = false
        do {
            try await Self.askForAuthorization()
        } catch {
            RTSPClient.log("[Alerts] permission request failed: \(error.localizedDescription)")
            refused = true
        }
        await refreshPermission()
        if refused, permission == .notAsked { permission = .unavailable }
    }

    /// `image` is a JPEG still; without one the notification is text only.
    func post(_ alert: CameraAlert, siteName: String?, sound: Bool, image: Data?) async {
        do {
            try await Self.deliver(alert, siteName: siteName, sound: sound, image: image)
        } catch {
            RTSPClient.log("[Alerts] notification refused: \(error.localizedDescription)")
            await refreshPermission()
        }
    }

    private nonisolated static func deliver(_ alert: CameraAlert, siteName: String?, sound: Bool, image: Data?) async throws {
        let content = UNMutableNotificationContent()
        content.title = "\(alert.kind.label) · \(alert.camera.name)"
        if let siteName { content.body = siteName }
        content.sound = sound ? .default : nil
        content.categoryIdentifier = Keys.category
        content.threadIdentifier = alert.camera.id
        content.userInfo = [Keys.camera: alert.camera.id, Keys.startedAt: alert.startedAt.timeIntervalSince1970]
        let still = image.flatMap(attachment)
        let file = still?.url
        content.attachments = still.map { [$0] } ?? []
        do {
            try await UNUserNotificationCenter.current()
                .add(UNNotificationRequest(identifier: alert.eventID, content: content, trigger: nil))
        } catch {
            if let file { removeLeftover(file) }
            throw error
        }
    }

    /// The notification center moves the file into its own store.
    private nonisolated static func attachment(_ jpeg: Data) -> UNNotificationAttachment? {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID().uuidString).jpg")
        do {
            try jpeg.write(to: file)
            return try UNNotificationAttachment(identifier: "still", url: file)
        } catch {
            RTSPClient.log("[Alerts] still image not attached: \(error.localizedDescription)")
            removeLeftover(file)
            return nil
        }
    }

    private nonisolated static func removeLeftover(_ file: URL) {
        guard FileManager.default.fileExists(atPath: file.path) else { return }
        do {
            try FileManager.default.removeItem(at: file)
        } catch {
            RTSPClient.log("[Alerts] still image left behind: \(error.localizedDescription)")
        }
    }

    private func respond(action: String, cameraID: String, startedAt: Date) {
        switch action {
        case UNNotificationDefaultActionIdentifier: onOpenCamera?(cameraID)
        case Keys.openRecording:                      onOpenRecording?(cameraID, startedAt)
        default:                                    break
        }
    }
}

extension AlertNotifications: UNUserNotificationCenterDelegate {

    /// Without this macOS shows nothing while one of the app's windows is active.
    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter,
                                            willPresent notification: UNNotification) async -> UNNotificationPresentationOptions {
        [.banner, .list, .sound]
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter,
                                            didReceive response: UNNotificationResponse) async {
        let info = response.notification.request.content.userInfo
        guard let camera = info[Keys.camera] as? String else { return }
        let started = Date(timeIntervalSince1970: info[Keys.startedAt] as? Double ?? Date().timeIntervalSince1970)
        await respond(action: response.actionIdentifier, cameraID: camera, startedAt: started)
    }
}
