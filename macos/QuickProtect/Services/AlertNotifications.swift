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
        let status = await center.notificationSettings().authorizationStatus
        switch status {
        case .denied:        permission = .denied
        case .notDetermined: permission = permission == .unavailable ? .unavailable : .notAsked
        default:             permission = .allowed
        }
    }

    /// Lets macOS ask the user, once; afterwards this only reads the answer.
    func requestPermission() async {
        var refused = false
        do {
            _ = try await center.requestAuthorization(options: [.alert, .sound])
        } catch {
            RTSPClient.log("[Alerts] permission request failed: \(error.localizedDescription)")
            refused = true
        }
        await refreshPermission()
        if refused, permission == .notAsked { permission = .unavailable }
    }

    /// `image` is a JPEG still; without one the notification is text only.
    func post(_ alert: CameraAlert, siteName: String?, sound: Bool, image: Data?) async {
        let content = UNMutableNotificationContent()
        content.title = "\(alert.kind.label) · \(alert.camera.name)"
        if let siteName { content.body = siteName }
        content.sound = sound ? .default : nil
        content.categoryIdentifier = Keys.category
        content.threadIdentifier = alert.camera.id
        content.userInfo = [Keys.camera: alert.camera.id, Keys.startedAt: alert.startedAt.timeIntervalSince1970]
        let attachment = image.flatMap(Self.attachment)
        content.attachments = attachment.map { [$0] } ?? []
        do {
            try await center.add(UNNotificationRequest(identifier: alert.eventID, content: content, trigger: nil))
        } catch {
            RTSPClient.log("[Alerts] notification refused: \(error.localizedDescription)")
            if let attachment { Self.removeLeftover(attachment.url) }
            await refreshPermission()
        }
    }

    /// The notification center moves the file into its own store.
    private static func attachment(_ jpeg: Data) -> UNNotificationAttachment? {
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

    private static func removeLeftover(_ file: URL) {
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
