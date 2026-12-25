import SwiftUI

/// Root view shown inside the status-bar popover.
struct PopoverContentView: View {
    @ObservedObject var service: ProtectHub
    let clientManager: RTSPClientManager
    @ObservedObject var appState: AppState
    @ObservedObject private var settings = AppSettings.shared
    @Environment(\.colorScheme) private var colorScheme
    @State private var searchQuery: String = ""
    /// Download rate of all streams, refreshed once a second while the panel
    /// is open; nil until the second sample.
    @State private var bitrate: String?
    @State private var bitrateMeter = BitrateMeter()
    /// The fullscreen grid shows its header only while the pointer moves.
    @State private var fullscreenHeaderVisible = false
    @State private var headerHideWork: DispatchWorkItem?
    let openSettings: () -> Void

    private var palette: AuroraTokens.Palette { AuroraTokens.palette(for: colorScheme) }

    var body: some View {
        ZStack(alignment: .top) {
            VStack(spacing: 0) {
                // When a camera is focused, its own top bar replaces this grid header.
                if !service.isFocusMode && !appState.isInTrueFullscreen { headerBar }
                CameraGridView(service: service, clientManager: clientManager,
                               searchQuery: searchQuery, onOpenSettings: openSettings)
            }
            if !service.isFocusMode && appState.isInTrueFullscreen && fullscreenHeaderVisible {
                headerBar
                    .background(palette.popoverBg)
                    .transition(.opacity)
            }
        }
        .onContinuousHover { phase in
            switch phase {
            case .active(let point): revealFullscreenHeader(pointerAt: point)
            case .ended: hideFullscreenHeader()
            }
        }
        .onChange(of: appState.isInTrueFullscreen) { fullscreen in
            headerHideWork?.cancel()
            fullscreenHeaderVisible = false
            if fullscreen { searchQuery = "" }
        }
        .background(palette.popoverBg)
        .accentColor(Color(hex: settings.accentColorHex))
        // Still needed despite NSApp.appearance: the grid asks for .dark, and
        // a color-scheme preference applies to the whole window, so without
        // this the header would turn dark in the Light setting too.
        .preferredColorScheme(settings.appearance.preferredColorScheme)
    }

    // MARK: - Fullscreen header

    /// The pointer left for another display: it isn't ours to hide any more.
    /// Hovering also ends over one of the header's open menus, which stay.
    private func hideFullscreenHeader() {
        let panel = NSApp.windows.first { $0 is CameraPanel && $0.isVisible }
        if let panel, panel.frame.contains(NSEvent.mouseLocation) { return }
        headerHideWork?.cancel()
        guard fullscreenHeaderVisible else { return }
        withAnimation(.easeOut(duration: 0.3)) { fullscreenHeaderVisible = false }
    }

    /// Shows the header for a moment, or for as long as the pointer is on it.
    private func revealFullscreenHeader(pointerAt point: CGPoint) {
        guard appState.isInTrueFullscreen, !service.isFocusMode else { return }
        if !fullscreenHeaderVisible {
            withAnimation(.easeOut(duration: 0.15)) { fullscreenHeaderVisible = true }
        }
        headerHideWork?.cancel()
        guard point.y > Self.headerHeight + 8 else { return }
        let work = DispatchWorkItem {
            withAnimation(.easeOut(duration: 0.3)) { fullscreenHeaderVisible = false }
            NSCursor.setHiddenUntilMouseMoves(true)
        }
        headerHideWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 2, execute: work)
    }

    // MARK: - Header bar

    /// The header and its hairline.
    static let headerHeight: CGFloat = 42.5

    private var headerBar: some View {
        VStack(spacing: 0) {
            header
            AuroraHairline(color: palette.chromeBorder)
        }
    }

    /// How much of the header fits; each step sheds one more thing.
    private enum HeaderDensity: CaseIterable {
        case full, narrowSearch, noBrandText, countOnly, compact, minimal

        var searchWidth: CGFloat { self == .full ? 100 : (self == .minimal ? 52 : 64) }
        /// The last step also moves together, to fit the smallest panel.
        var spacing: CGFloat { self == .minimal ? 5 : 10 }
        var showsBrandText: Bool { self == .full || self == .narrowSearch }
        var showsStreamsWord: Bool { self == .full || self == .narrowSearch || self == .noBrandText }
        var showsProfileName: Bool { self != .compact && self != .minimal }
        /// The menu-bar icon's right-click menu offers it too.
        var showsQuit: Bool { self != .minimal }
    }

    /// Never wraps (a narrow panel, long translations): the first layout
    /// that fits wins, shedding in order the search field's width, the brand
    /// text (the mark stays), the word "streams" (the count stays, full text
    /// in its tooltip), the profile name (the menu icon stays) and Quit. The
    /// other icon buttons always keep their place.
    private var header: some View {
        ViewThatFits(in: .horizontal) {
            ForEach(HeaderDensity.allCases, id: \.self) { headerRow($0) }
        }
        .padding(.horizontal, 14)
        .frame(height: 42)
        .task { await sampleBitrate() }
        .background(
            ZStack {
                VisualEffectBackground(material: .hudWindow, blending: .withinWindow)
                palette.chrome
            }
        )
    }

    private func headerRow(_ density: HeaderDensity) -> some View {
        HStack(spacing: density.spacing) {
            HStack(spacing: 8) {
                AuroraBrandMark(size: 15, color: Color(hex: settings.accentColorHex))
                if density.showsBrandText {
                    Text("QuickProtect")
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(palette.text)
                        .tracking(-0.1)
                        .lineLimit(1)
                }
            }
            .fixedSize()

            statusPill(showsWord: density.showsStreamsWord)
                .padding(.leading, 2)

            profileMenu(showsName: density.showsProfileName)

            Spacer(minLength: 8)

            // Space reserved either way: the header's layout must depend on
            // the panel width only, or a switch would rebuild the search
            // field (and drop its focus) mid-typing.
            ProgressView().scaleEffect(0.55).frame(width: 16, height: 16)
                .opacity(service.isLoading ? 1 : 0)
                .accessibilityHidden(!service.isLoading)

            searchField(width: density.searchWidth)

            layoutMenu

            HeaderIconButton(systemName: appState.isInTrueFullscreen ? "arrow.down.right.and.arrow.up.left"
                                                                     : "arrow.up.left.and.arrow.down.right",
                             help: appState.isInTrueFullscreen ? String(localized: "Exit fullscreen (F)")
                                                               : String(localized: "Show all cameras fullscreen (F)")) {
                NotificationCenter.default.post(name: appState.isInTrueFullscreen ? .exitTrueFullscreen : .enterTrueFullscreen,
                                                object: nil)
            }

            HeaderIconButton(systemName: "arrow.clockwise", help: String(localized: "Refresh cameras")) {
                Task { await service.fetchCameras(forced: true) }
            }
            .disabled(service.isLoading)

            HeaderIconButton(systemName: "gearshape", help: String(localized: "Settings"), action: openSettings)

            if density.showsQuit {
                HeaderIconButton(systemName: "power", help: String(localized: "Quit QuickProtect")) {
                    NSApp.terminate(nil)
                }
            }
        }
    }

    /// Samples `StreamTraffic` once a second for as long as the header exists
    /// (the panel's content is rebuilt on every open, so this ends on close).
    private func sampleBitrate() async {
        bitrateMeter = BitrateMeter()
        while !Task.isCancelled {
            let rate = bitrateMeter.sample(totalBytes: StreamTraffic.shared.totalBytes,
                                           at: ProcessInfo.processInfo.systemUptime)
            bitrate = rate.map { BitrateMeter.format(bitsPerSecond: $0) }
            do {
                try await Task.sleep(for: .seconds(1))
            } catch {
                return  // cancelled: the header went away
            }
        }
    }

    private var visibleCount: Int {
        let visible = settings.visibleCameras(service.cameras).filter { $0.isOnline }
        return visible.count
    }

    private func statusPill(showsWord: Bool) -> some View {
        let isDark = colorScheme == .dark
        let green = isDark ? AuroraTokens.statusGreenDark : AuroraTokens.statusGreenLight
        let bg = isDark
            ? AuroraTokens.statusGreenDark.opacity(0.14)
            : AuroraTokens.statusGreenDark.opacity(0.18)
        return HStack(spacing: 6) {
            Circle().fill(AuroraTokens.statusGreenDark)
                .frame(width: 5, height: 5)
            Group {
                if showsWord {
                    Text("\(visibleCount) streams")
                    if let bitrate { Text(verbatim: "· \(bitrate)") }
                } else {
                    Text(verbatim: "\(visibleCount)")
                }
            }
            .font(.system(size: 11))
            .monospacedDigit()
            .lineLimit(1)
        }
        .padding(.horizontal, 8).padding(.vertical, 3)
        .foregroundColor(green)
        .background(Capsule().fill(bg))
        .fixedSize()
        .help(String(localized: "\(visibleCount) streams"))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text("\(visibleCount) streams"))
    }

    // MARK: - Grid layout

    private var gridMode: GridMode {
        settings.gridMode(visible: settings.visibleCameras(service.cameras))
    }

    /// How the cameras are arranged, and where: this panel or a wall monitor.
    private var layoutMenu: some View {
        Menu {
            Picker("Layout", selection: Binding(
                get: { gridMode },
                set: { mode in
                    settings.setGridMode(mode)
                    service.objectWillChange.send()
                }
            )) {
                ForEach(GridMode.allCases, id: \.self) { mode in
                    Label(mode.displayName, systemImage: mode.symbolName).tag(mode)
                }
            }
            .pickerStyle(.inline)

            Divider()

            Menu("Wall Monitor") {
                ForEach(NSScreen.screens.compactMap { screen in screen.displayUUID.map { ($0, screen.displayName) } }, id: \.0) { display in
                    Button {
                        NotificationCenter.default.post(name: .toggleWallMonitor, object: display.0)
                    } label: {
                        if appState.isWallMonitor, settings.wallMonitorDisplay == display.0 {
                            Label(display.1, systemImage: "checkmark")
                        } else {
                            Text(display.1)
                        }
                    }
                }
            }
        } label: {
            Image(systemName: gridMode.symbolName)
                .font(.system(size: 12))
                .foregroundColor(palette.subtext)
                .frame(width: 24, height: 24)
                .contentShape(Rectangle())
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(Text("Layout"))
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .help(String(localized: "Layout"))
    }

    // MARK: - Layout profile switcher

    /// The profile name is user-defined, so it is capped and truncates.
    private func profileMenu(showsName: Bool) -> some View {
        Menu {
            ForEach(settings.profiles()) { profile in
                Button {
                    withAnimation(.easeInOut(duration: 0.2)) {
                        settings.switchProfile(to: profile.id)
                    }
                    service.objectWillChange.send()
                } label: {
                    if profile.id == settings.activeProfileID {
                        Label(profile.name, systemImage: "checkmark")
                    } else {
                        Text(profile.name)
                    }
                }
            }

            Divider()

            Button(String(localized: "Save Current View as New Profile…")) {
                promptForName(
                    title: String(localized: "Save Current View as New Profile"),
                    initial: "",
                    confirm: String(localized: "Save")
                ) {
                    settings.createProfile(named: $0)
                    service.objectWillChange.send()
                }
            }

            Button(String(localized: "Rename Profile…")) {
                let current = settings.activeProfile
                promptForName(
                    title: String(localized: "Rename Profile"),
                    initial: current.name,
                    confirm: String(localized: "Rename")
                ) { settings.renameProfile(current.id, to: $0) }
            }

            Button(String(localized: "Delete Profile"), role: .destructive) {
                settings.deleteProfile(settings.activeProfileID)
                service.objectWillChange.send()
            }
            .disabled(settings.profiles().count <= 1)
        } label: {
            HStack(spacing: 4) {
                Image(systemName: "rectangle.3.group")
                    .font(.system(size: 10, weight: .medium))
                if showsName {
                    Text(settings.activeProfile.name)
                        .font(.system(size: 11, weight: .medium))
                        .lineLimit(1)
                        .truncationMode(.tail)
                        .frame(maxWidth: 120)
                }
                Image(systemName: "chevron.down")
                    .font(.system(size: 7, weight: .bold))
            }
            .padding(.horizontal, 8).padding(.vertical, 3)
            .foregroundColor(palette.subtext)
            .background(
                Capsule().fill(colorScheme == .dark
                               ? Color.white.opacity(0.06) : Color.black.opacity(0.04))
            )
            .contentShape(Capsule())
            // The menu takes its accessible name from this label; without one
            // VoiceOver reads the symbol ("group of three rectangles"), and
            // the name may be hidden on a narrow panel.
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(Text(settings.activeProfile.name))
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .help(String(localized: "Switch layout profile"))
    }

    /// Prompts for a profile name with a modal alert. The popover stays open —
    /// its dismiss-on-outside-click monitor only fires for events outside the app.
    private func promptForName(title: String, initial: String, confirm: String,
                               onConfirm: @escaping (String) -> Void) {
        let alert = NSAlert()
        alert.messageText = title
        alert.addButton(withTitle: confirm)
        alert.addButton(withTitle: String(localized: "Cancel"))
        let field = NSTextField(frame: NSRect(x: 0, y: 0, width: 220, height: 24))
        field.stringValue = initial
        field.placeholderString = String(localized: "Profile name")
        alert.accessoryView = field
        alert.window.initialFirstResponder = field
        // Elevated panels would draw over the alert and its name field.
        let response = alert.runModalAboveFloatingWindows()
        guard response == .alertFirstButtonReturn else { return }
        let name = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        if !name.isEmpty { onConfirm(name) }
    }

    private func searchField(width: CGFloat) -> some View {
        HStack(spacing: 5) {
            Image(systemName: "magnifyingglass")
                .font(.system(size: 10, weight: .medium))
            AuroraSearchField(text: $searchQuery, placeholder: String(localized: "Search cameras"))
                .frame(width: width)
            // Always laid out (see the loading indicator): only its visibility follows the text.
            Button { searchQuery = "" } label: {
                Image(systemName: "xmark.circle.fill")
                    .font(.system(size: 11, weight: .medium))
            }
            .buttonStyle(.plain)
            .foregroundColor(palette.subtext)
            .help("Clear search")
            .accessibilityLabel(Text("Clear search"))
            .opacity(searchQuery.isEmpty ? 0 : 1)
            .disabled(searchQuery.isEmpty)
            .accessibilityHidden(searchQuery.isEmpty)
        }
        .animation(.easeInOut(duration: 0.12), value: searchQuery.isEmpty)
        .padding(.horizontal, 9).padding(.vertical, 4)
        .foregroundColor(palette.subtext)
        .background(
            RoundedRectangle(cornerRadius: 6)
                .fill(colorScheme == .dark ? Color.white.opacity(0.06) : Color.black.opacity(0.04))
        )
    }
}

extension GridMode {
    var displayName: String {
        switch self {
        case .fit:      return String(localized: "Fit All Cameras")
        case .featured: return String(localized: "One Large Camera")
        case .custom:   return String(localized: "Custom Sizes")
        }
    }

    var symbolName: String {
        switch self {
        case .fit:      return "square.grid.2x2"
        case .featured: return "rectangle.inset.topleft.filled"
        case .custom:   return "rectangle.3.group"
        }
    }
}

// MARK: - Header icon button

private struct HeaderIconButton: View {
    let systemName: String
    let help: String
    let action: () -> Void
    @State private var hover = false
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        Button(action: action) {
            Image(systemName: systemName)
                .font(.system(size: 12, weight: .regular))
                .frame(width: 24, height: 24)
                .foregroundColor(hover ? AuroraTokens.palette(for: colorScheme).text
                                       : AuroraTokens.palette(for: colorScheme).subtext)
                .background(
                    RoundedRectangle(cornerRadius: 5)
                        .fill(hover
                              ? (colorScheme == .dark ? Color.white.opacity(0.08) : Color.black.opacity(0.06))
                              : Color.clear)
                )
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
        .help(help)
        // .help is only the tooltip; without a label VoiceOver reads the
        // symbol's name ("gear", "power").
        .accessibilityLabel(Text(help))
    }
}

// MARK: - Plain text field for header search (no border, inherits color)

private struct AuroraSearchField: NSViewRepresentable {
    @Binding var text: String
    var placeholder: String

    func makeNSView(context: Context) -> NSTextField {
        let f = NSTextField()
        f.isBordered = false
        f.isBezeled = false
        f.drawsBackground = false
        f.placeholderString = placeholder
        f.font = .systemFont(ofSize: 11.5)
        f.focusRingType = .none
        f.delegate = context.coordinator
        f.stringValue = text
        return f
    }

    func updateNSView(_ v: NSTextField, context: Context) {
        if v.stringValue != text { v.stringValue = text }
    }

    func makeCoordinator() -> Coordinator { Coordinator(text: $text) }

    final class Coordinator: NSObject, NSTextFieldDelegate {
        var text: Binding<String>
        init(text: Binding<String>) { self.text = text }
        func controlTextDidChange(_ obj: Notification) {
            if let f = obj.object as? NSTextField { text.wrappedValue = f.stringValue }
        }
    }
}
