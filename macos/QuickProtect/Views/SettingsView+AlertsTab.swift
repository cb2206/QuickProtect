import SwiftUI

// MARK: - Alerts tab: which cameras alert, for which detections, and how.

extension SettingsView {

    var alertsTab: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text("Get an alert when a camera detects something. A camera you can already see in the panel is only highlighted there.")
                .font(.system(size: 11))
                .foregroundColor(palette.subtext)
                .fixedSize(horizontal: false, vertical: true)
            if settings.usesAlertMode(.notification) { AlertPermissionNotice(notifications: notifications) }
            AuroraSettingsSection {
                AuroraSettingsRow(
                    String(localized: "Pause alerts"),
                    hint: String(localized: "Silences every camera without changing the choices below. Also in the menu of the QuickProtect icon."),
                    labelExpands: true
                ) {
                    Toggle("", isOn: $settings.alertsPaused)
                        .toggleStyle(.switch)
                        .labelsHidden()
                }
                AuroraSettingsRow(
                    String(localized: "Play a sound"),
                    hint: settings.usesAlertMode(.liveVideo)
                        ? String(localized: "Notifications use the notification sound of your Mac, live windows its alert sound.")
                        : String(localized: "Uses the notification sound of your Mac."),
                    isLast: !settings.usesAlertMode(.liveVideo),
                    labelExpands: true
                ) {
                    Toggle("", isOn: $settings.alertSound)
                        .toggleStyle(.switch)
                        .labelsHidden()
                }
                if settings.usesAlertMode(.liveVideo) { liveVideoRow }
            }
            alertCameraSections
        }
        .task { await notifications.refreshPermission() }
        // Back from System Settings.
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            Task { await notifications.refreshPermission() }
        }
    }

    private var liveVideoRow: some View {
        AuroraSettingsRow(
            String(localized: "Live windows open at"),
            hint: String(localized: "They close by themselves shortly after the detection, but not while the pointer is over them."),
            isLast: true,
            labelExpands: true
        ) {
            Picker("", selection: $settings.alertCorner) {
                ForEach(AlertCorner.allCases, id: \.self) { Text($0.displayName).tag($0) }
            }
            .pickerStyle(.menu)
            .labelsHidden()
            .fixedSize()
        }
    }

    @ViewBuilder
    private var alertCameraSections: some View {
        let cameras = settings.orderedCameras(service.cameras)
        if cameras.isEmpty {
            AuroraSettingsSection(String(localized: "Cameras")) {
                AuroraSettingsRow(isLast: true) {
                    Text("No cameras discovered yet. Run Test Connection on the Connection tab.")
                        .font(.system(size: 12))
                        .foregroundColor(palette.subtext)
                }
            }
        } else {
            AuroraSettingsSection {
                AuroraSettingsRow(String(localized: "All cameras"), isLast: true, labelExpands: true) {
                    AlertModePicker(mode: commonAlertMode(cameras)) { setAlertModeForAll($0, listed: cameras) }
                }
            }
            if settings.hasMultipleSites {
                ForEach(settings.sites) { site in
                    let own = cameras.filter { service.site(for: $0)?.id == site.id }
                    if !own.isEmpty { alertCameraSection(title: site.displayName, cameras: own) }
                }
            } else {
                alertCameraSection(title: String(localized: "Cameras"), cameras: cameras)
            }
        }
    }

    private func alertCameraSection(title: String, cameras: [Camera]) -> some View {
        AuroraSettingsSection(title) {
            ForEach(cameras) { camera in
                AlertCameraRow(
                    camera: camera,
                    mode: settings.alertMode(for: camera.id),
                    offered: camera.supportedActivity(hasRung: settings.hasRung(camera.id)),
                    chosen: settings.alertKinds(for: camera),
                    isLast: camera.id == cameras.last?.id,
                    onMode: { setAlertMode($0, for: [camera]) },
                    onKinds: { settings.setAlertKinds($0, for: camera.id) }
                )
            }
        }
    }

    /// Nil while the cameras differ. Counts those of a site that is down, too.
    private func commonAlertMode(_ cameras: [Camera]) -> AlertMode? {
        let modes = Set(settings.alertingCameraIDs.union(cameras.map(\.id)).map { settings.alertMode(for: $0) })
        return modes.count == 1 ? modes.first : nil
    }

    private func setAlertModeForAll(_ mode: AlertMode, listed cameras: [Camera]) {
        if mode == .off { settings.setAlertMode(.off, for: Array(settings.alertingCameraIDs)) }
        setAlertMode(mode, for: cameras)
    }

    private func setAlertMode(_ mode: AlertMode, for cameras: [Camera]) {
        settings.setAlertMode(mode, for: cameras.map(\.id))
        if mode == .notification { Task { await notifications.requestPermission() } }
    }
}

// MARK: - Permission

/// Shown while cameras are set to alert but macOS doesn't let them.
private struct AlertPermissionNotice: View {
    @ObservedObject var notifications: AlertNotifications
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        switch notifications.permission {
        case .denied:
            notice(String(localized: "Notifications are turned off for QuickProtect, so none can appear."),
                   button: String(localized: "Open System Settings"), action: openSystemSettings)
        case .unavailable:
            notice(String(localized: "macOS doesn't accept notifications from QuickProtect where it is now. Move it to the Applications folder and open it again."),
                   button: String(localized: "Retry")) { Task { await notifications.requestPermission() } }
        case .notAsked:
            notice(String(localized: "QuickProtect needs your permission to show notifications."),
                   button: String(localized: "Allow…")) { Task { await notifications.requestPermission() } }
        case .allowed, .unknown:
            EmptyView()
        }
    }

    private func notice(_ text: String, button: String? = nil, action: @escaping () -> Void = {}) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "bell.slash.fill")
                .font(.system(size: 13))
                .foregroundColor(AuroraTokens.statusOrange)
                .accessibilityHidden(true)
            Text(text)
                .font(.system(size: 12))
                .foregroundColor(AuroraTokens.palette(for: colorScheme).text)
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
            if let button { AuroraSecondaryButton(title: button, action: action).fixedSize() }
        }
        .padding(.horizontal, 14).padding(.vertical, 10)
        .background(RoundedRectangle(cornerRadius: 8).fill(AuroraTokens.statusOrange.opacity(0.14)))
    }

    private func openSystemSettings() {
        let pane = "x-apple.systempreferences:com.apple.Notifications-Settings.extension"
        let id = Bundle.main.bundleIdentifier ?? ""
        if let url = URL(string: "\(pane)?id=\(id)") { NSWorkspace.shared.open(url) }
    }
}

// MARK: - Rows

private struct AlertModePicker: View {
    let mode: AlertMode?
    let onChange: (AlertMode) -> Void

    var body: some View {
        AuroraSegmented(options: AlertMode.allCases.map { ($0.displayName, AlertMode?.some($0)) },
                        selection: Binding(get: { mode }, set: { if let new = $0 { onChange(new) } }))
    }
}

/// One camera: whether it alerts and, while it does, for which detections.
private struct AlertCameraRow: View {
    let camera: Camera
    let mode: AlertMode
    let offered: [ActivityKind]
    let chosen: Set<ActivityKind>
    let isLast: Bool
    let onMode: (AlertMode) -> Void
    let onKinds: (Set<ActivityKind>) -> Void

    @Environment(\.colorScheme) private var colorScheme
    private var palette: AuroraTokens.Palette { AuroraTokens.palette(for: colorScheme) }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 12) {
                    Text(camera.name)
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundColor(palette.text)
                        .lineLimit(1)
                    Spacer()
                    AlertModePicker(mode: mode, onChange: onMode)
                }
                if mode != .off {
                    // One line where it fits, otherwise two.
                    ViewThatFits(in: .horizontal) {
                        chips(offered)
                        VStack(alignment: .leading, spacing: 5) {
                            chips(Array(offered.prefix(4)))
                            chips(Array(offered.dropFirst(4)))
                        }
                    }
                    if chosen.isDisjoint(with: offered) {
                        Text("Choose at least one detection, or this camera never alerts.")
                            .font(.system(size: 11))
                            .foregroundColor(AuroraTokens.statusOrange)
                    }
                }
            }
            .padding(.horizontal, 14).padding(.vertical, 9)
            if !isLast { AuroraHairline(color: palette.divider) }
        }
    }

    private func chips(_ kinds: [ActivityKind]) -> some View {
        HStack(spacing: 5) {
            ForEach(kinds, id: \.self) { chip($0) }
        }
    }

    private func chip(_ kind: ActivityKind) -> some View {
        let isOn = chosen.contains(kind)
        return Button {
            onKinds(isOn ? chosen.subtracting([kind]) : chosen.union([kind]))
        } label: {
            Label(kind.choiceLabel, systemImage: kind.symbolName)
                .font(.system(size: 11, weight: isOn ? .medium : .regular))
                .lineLimit(1)
                .fixedSize()
                .padding(.horizontal, 8).padding(.vertical, 3)
                .foregroundColor(isOn ? Color.accentColor : palette.subtext)
                .background(Capsule().fill(isOn ? Color.accentColor.opacity(0.15) : palette.divider.opacity(0.6)))
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(isOn ? .isSelected : [])
    }
}

private extension ActivityKind {
    /// The bare name, for choosing; `label` is the sentence an alert uses.
    var choiceLabel: String {
        switch self {
        case .ring:    return String(localized: "Ring")
        case .person:  return String(localized: "Person")
        case .vehicle: return String(localized: "Vehicle")
        case .animal:  return String(localized: "Animal")
        case .package: return String(localized: "Package")
        case .sound:   return String(localized: "Sound")
        case .motion:  return String(localized: "Motion")
        }
    }
}
