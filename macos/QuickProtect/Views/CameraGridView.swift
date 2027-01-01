import SwiftUI
import AVFoundation
import AppKit

extension Notification.Name {
    static let enterTrueFullscreen = Notification.Name("enterTrueFullscreen")
    static let exitTrueFullscreen  = Notification.Name("exitTrueFullscreen")
}

// MARK: - Grid

struct CameraGridView: View {
    @ObservedObject var service: ProtectHub
    /// Layout, sizes and learned picture shapes live here, not in the hub.
    @ObservedObject private var settings = AppSettings.shared
    /// Owned by AppDelegate so stream teardown doesn't depend on this view's
    /// lifetime — see AppDelegate.closePanel().
    let clientManager: RTSPClientManager
    var searchQuery: String = ""
    var onOpenSettings: () -> Void = {}
    @State var dragCameraId: String?
    @State var focusedCameraId: String?
    /// A camera the layout or the search hides, in the grid for as long as an
    /// alert has it enlarged.
    @State private var revealedCameraId: String?
    @State var lastRetryAt: Date?
    /// The focused camera, and after focus ends still the last one: it has to
    /// stay above its neighbours while it shrinks back into the grid.
    @State private var raisedCameraId: String?
    @State private var qualityBoard = GridQualityBoard()
    @State private var keyMonitor: Any?
    @Environment(\.appState) private var appState
    @Environment(\.displayScale) private var displayScale

    /// On appear, restore the last focused camera so reopening the panel
    /// picks up where the user left off.
    func restoreFocus() {
        if let saved = service.lastFocusedCameraId,
           orderedCameras.contains(where: { $0.id == saved }) {
            focusedCameraId = saved
        }
    }

    /// Enlarges the camera of a clicked alert once its site has delivered it.
    private func honorFocusRequest() {
        guard let request = service.focusRequest, request.isCurrent(),
              service.cameras.contains(where: { $0.id == request.cameraID }) else { return }
        let id = request.cameraID
        service.focusRequest = nil
        if !orderedCameras.contains(where: { $0.id == id }) { revealedCameraId = id }
        focusedCameraId = id
    }

    @Environment(\.colorScheme) var colorScheme
    var palette: AuroraTokens.Palette { AuroraTokens.palette(for: colorScheme) }

    var body: some View {
        ZStack {
            palette.gridBg.ignoresSafeArea()
            // With one site this is the single-controller behaviour: a changed
            // certificate or an error replaces the grid. With several, a site
            // that fails only shows in the banner while others have cameras.
            switch service.gridState {
            case .certificateChanged:
                certificateChangedView
            case .loading:
                loadingView
            case .error(let message):
                errorView(message)
            case .empty:
                emptyView
            case .cameras:
                VStack(spacing: 0) {
                    if !service.siteIssues.isEmpty && focusedCameraId == nil {
                        SiteIssuesBanner(issues: service.siteIssues, hub: service,
                                         onOpenSettings: onOpenSettings)
                    }
                    cameraGrid
                }
            }
        }
        .preferredColorScheme(.dark)
        // A focused camera that left the list (removed, hidden, or another
        // controller configured) ends focus — otherwise every tile stays
        // collapsed around a cell that no longer exists — and fullscreen with it.
        .onChange(of: orderedCameras.map(\.id)) { ids in
            guard let focused = focusedCameraId, !ids.contains(focused) else { return }
            if !appState.fullscreenStartedFromGrid {
                NotificationCenter.default.post(name: .exitTrueFullscreen, object: nil)
            }
            focusedCameraId = nil
            service.lastFocusedCameraId = nil
        }
    }

    var loadingView: some View {
        VStack(spacing: 12) {
            ProgressView().scaleEffect(1.2).tint(palette.text)
            Text("Connecting…").foregroundColor(palette.subtext)
        }
    }

    func errorView(_ message: String) -> some View {
        AuroraStateCard(
            tone: .warning,
            systemImage: "exclamationmark.circle",
            title: String(localized: "Can't reach controller"),
            message: message,
            primary: (String(localized: "Retry"), { lastRetryAt = Date(); Task { await service.fetchCameras(forced: true) } }),
            secondary: (String(localized: "Open Settings"), onOpenSettings),
            footer: lastRetryAt.map { String(localized: "Last try: \(Self.relativeAgo(from: $0))") }
        )
        .padding(24)
    }

    var certificateChangedView: some View {
        AuroraStateCard(
            tone: .warning,
            systemImage: "lock.trianglebadge.exclamationmark",
            title: String(localized: "Controller certificate changed"),
            // swiftlint:disable:next line_length
            message: String(localized: "QuickProtect stopped connecting because the controller presented a different certificate. This is expected after reinstalling, resetting or replacing the controller. If you didn't, someone may be intercepting the connection."),
            primary: (String(localized: "Review Certificate…"), {
                if let pending = service.pendingCertificateService {
                    CertificateReviewAlert.present(service: pending)
                }
            }),
            secondary: (String(localized: "Open Settings"), onOpenSettings),
            footer: nil
        )
        .padding(24)
    }

    var emptyView: some View {
        AuroraStateCard(
            tone: .neutral,
            systemImage: "video.slash",
            title: String(localized: "No cameras yet"),
            message: String(localized: "Connected, but no cameras came back. Adopt one in the Protect app, then refresh."),
            primary: (String(localized: "Refresh"), { Task { await service.fetchCameras(forced: true) } }),
            secondary: (String(localized: "Open in Protect"), openProtectDashboard),
            footer: nil
        )
        .padding(24)
    }

    func openProtectDashboard() {
        // The first configured site: with an empty grid there is no camera
        // to pick a console from.
        let ip = AppSettings.shared.sites.first { !$0.ipAddress.isEmpty }?.ipAddress ?? ""
        guard !ip.isEmpty, let url = URL(string: "https://\(ip)/protect") else { return }
        NotificationCenter.default.post(name: .closeCameraPanel, object: nil)
        NSWorkspace.shared.open(url)
    }

    static func relativeAgo(from date: Date) -> String {
        let secs = Int(max(0, Date().timeIntervalSince(date)))
        if secs < 2 { return String(localized: "just now") }
        if secs < 60 { return String(localized: "\(secs) seconds ago") }
        let mins = secs / 60
        if mins < 60 { return String(localized: "\(mins) minutes ago") }
        return DateFormatter.localizedString(from: date, dateStyle: .none, timeStyle: .short)
    }

    // MARK: - Grid

    var orderedCameras: [Camera] {
        let found = foundCameras
        guard let id = revealedCameraId, !found.contains(where: { $0.id == id }),
              let revealed = service.cameras.first(where: { $0.id == id }) else { return found }
        return found + [revealed]
    }

    /// What the layout and the search let through, in the user's order.
    private var foundCameras: [Camera] {
        let visible = AppSettings.shared.visibleCameras(service.cameras)
        let ordered = AppSettings.shared.orderedCameras(visible)
        let q = searchQuery.trimmingCharacters(in: .whitespaces)
        guard !q.isEmpty else { return ordered }
        return ordered.filter {
            $0.name.localizedCaseInsensitiveContains(q)
                || (service.siteBadge(for: $0)?.localizedCaseInsensitiveContains(q) ?? false)
        }
    }

    var cameraGrid: some View {
        GeometryReader { geo in
            let cameras = orderedCameras
            let hasFocus = focusedCameraId != nil
            let topInset = cameraHousingInset(geo)
            let layout = currentLayout(cameras, viewport: CGSize(width: geo.size.width, height: geo.size.height - topInset))
            let viewport = GridViewport(frames: layout.frames.mapValues { $0.offsetBy(dx: 0, dy: topInset) },
                                        size: geo.size, focusedCameraID: focusedCameraId)
            let contentHeight = hasFocus ? geo.size.height : layout.contentSize.height + topInset

            // Every tile sits at an absolute frame under its camera's id and is
            // resized in place — by focus, a new layout, or the panel — so its
            // AVSampleBufferDisplayLayer never needs reparenting.
            ScrollView {
                ZStack(alignment: .topLeading) {
                    ForEach(Array(cameras.enumerated()), id: \.element.id) { index, camera in
                        tile(camera, index: index, cameras: cameras,
                             frame: (layout.frames[camera.id] ?? .zero).offsetBy(dx: 0, dy: topInset),
                             viewport: geo.size)
                    }
                }
                .frame(width: geo.size.width, height: contentHeight, alignment: .topLeading)
                .clipped()
                .animation(.easeInOut(duration: 0.25), value: arrangement(of: cameras))
                .background(scrollReporter)
            }
            .coordinateSpace(name: Self.scrollSpace)
            .scrollDisabled(hasFocus || !layout.scrolls)
            .onAppear {
                reportChrome(geo)
                appState.gridViewport = viewport
            }
            .onChange(of: viewport) { appState.gridViewport = $0 }
            .onChange(of: geo.frame(in: .global).minY) { _ in reportChrome(geo) }
        }
        .onAppear {
            restoreFocus()
            honorFocusRequest()
            service.isFocusMode = focusedCameraId != nil
            installKeyMonitor()
        }
        // A state card (loading, error, certificate) replacing the grid has no
        // focus top bar, so the panel header must come back while it shows.
        .onDisappear {
            service.isFocusMode = false
            removeKeyMonitor()
        }
        .onChange(of: focusedCameraId) { newId in
            if let newId { raisedCameraId = newId }
            if newId != revealedCameraId { revealedCameraId = nil }
            service.lastFocusedCameraId = newId
            service.isFocusMode = newId != nil
        }
        .onChange(of: service.focusRequest) { _ in honorFocusRequest() }
        .onChange(of: service.cameras.map(\.id)) { _ in honorFocusRequest() }
    }

    private static let scrollSpace = "cameraGrid"

    /// Keeps `appState.gridScrollOffset` current without redrawing the grid.
    private var scrollReporter: some View {
        GeometryReader { content in
            let top = content.frame(in: .named(Self.scrollSpace)).minY
            Color.clear
                .onAppear { appState.gridScrollOffset = -top }
                .onChange(of: top) { appState.gridScrollOffset = -$0 }
        }
    }

    private func tile(_ camera: Camera, index: Int, cameras: [Camera], frame: CGRect, viewport: CGSize) -> some View {
        let isFocused = focusedCameraId == camera.id
        let isHidden = focusedCameraId != nil && !isFocused
        return CameraCell(camera: camera, service: service, isProminent: frame.width >= 700,
                          focusedCameraId: $focusedCameraId, clientManager: clientManager, loadOrder: index,
                          qualityBoard: qualityBoard, gridQuality: qualityBoard.quality(for: camera.id),
                          activity: service.activity[camera.id])
            // Neighbours fade out faster than the focused tile grows, so the
            // eye locks onto it instead of watching it slide over them.
            .opacity(isHidden ? 0 : 1)
            .animation(.easeOut(duration: 0.18), value: isHidden)
            .frame(width: isFocused ? viewport.width : frame.width,
                   height: isFocused ? viewport.height : frame.height)
            .allowsHitTesting(!isHidden)
            .accessibilityHidden(isHidden)
            .onDrag {
                dragCameraId = camera.id
                return NSItemProvider(object: camera.id as NSString)
            }
            .onDrop(of: [.text], delegate: CameraDropDelegate(
                targetId: camera.id,
                cameras: cameras,
                dragCameraId: $dragCameraId,
                service: service
            ))
            .offset(x: isFocused ? 0 : frame.minX, y: isFocused ? 0 : frame.minY)
            .zIndex(raisedCameraId == camera.id ? 1 : 0)
    }

    /// What a layout change animates on. Resizing the panel is not part of it:
    /// tiles must follow the window edge without lagging behind.
    private struct Arrangement: Equatable {
        let mode: GridMode
        let featured: String?
        let ids: [String]
    }

    private func arrangement(of cameras: [Camera]) -> Arrangement {
        Arrangement(mode: settings.gridMode(visible: cameras), featured: settings.featuredCameraID(),
                    ids: cameras.map(\.id))
    }

    /// The layout for this render; also tells the board which tier each tile's
    /// size calls for, before the tiles read it. That is frozen while a camera
    /// is focused: nobody sees the others, and they return to the size they had.
    private func currentLayout(_ cameras: [Camera], viewport: CGSize) -> GridLayout {
        let layout = AppSettings.shared.gridLayout(for: cameras, viewport: viewport)
        if focusedCameraId == nil, !layout.frames.isEmpty {
            qualityBoard.update(frames: layout.frames, scale: displayScale)
        }
        return layout
    }

    /// In fullscreen, keeps the tiles clear of the camera housing at the top of
    /// a MacBook's display. 0 where the view is already inset, or in a window.
    private func cameraHousingInset(_ geo: GeometryProxy) -> CGFloat {
        guard appState.isInTrueFullscreen,
              let screen = NSApp.windows.first(where: { $0 is CameraPanel && $0.isVisible })?.screen else { return 0 }
        return max(0, screen.safeAreaInsets.top - geo.frame(in: .global).minY)
    }

    /// AppDelegate shapes the panel around the grid and needs to know how much
    /// of the panel isn't grid.
    private func reportChrome(_ geo: GeometryProxy) {
        guard focusedCameraId == nil, !appState.isInTrueFullscreen, !appState.isWallMonitor else { return }
        appState.gridChromeHeight = geo.frame(in: .global).minY
    }

    // MARK: - Keys (grid only; a focused camera handles its own)

    private func installKeyMonitor() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            handleGridKey(event) ? nil : event
        }
    }

    private func removeKeyMonitor() {
        if let monitor = keyMonitor { NSEvent.removeMonitor(monitor) }
        keyMonitor = nil
    }

    private func handleGridKey(_ event: NSEvent) -> Bool {
        guard focusedCameraId == nil, let window = event.window as? CameraPanel,
              // Typing in the search field.
              !(window.firstResponder is NSText),
              event.modifierFlags.isDisjoint(with: [.command, .control, .option]) else { return false }
        switch event.keyCode {
        // With keyboard navigation on, Space presses the focused button.
        case 49 where NSApp.isFullKeyboardAccessEnabled:
            return false
        case 3, 49:  // F, Space
            if !event.isARepeat {
                NotificationCenter.default.post(name: appState.isInTrueFullscreen ? .exitTrueFullscreen : .enterTrueFullscreen,
                                                object: nil)
            }
            return true
        case 53 where appState.isInTrueFullscreen:  // Escape
            NotificationCenter.default.post(name: .exitTrueFullscreen, object: nil)
            return true
        default:
            return false
        }
    }
}

// MARK: - Drag & drop reordering

struct CameraDropDelegate: DropDelegate {
    let targetId: String
    let cameras: [Camera]
    @Binding var dragCameraId: String?
    let service: ProtectHub

    func performDrop(info: DropInfo) -> Bool {
        dragCameraId = nil
        return true
    }

    func dropEntered(info: DropInfo) {
        guard let dragId = dragCameraId, dragId != targetId else { return }
        let settings = AppSettings.shared
        // Dragging onto (or away) the large tile trades places with it.
        if settings.gridMode(visible: cameras) == .featured {
            let saved = settings.featuredCameraID()
            let large = cameras.contains { $0.id == saved } ? saved : cameras.first?.id
            if targetId == large || dragId == large {
                settings.setFeaturedCamera(targetId == large ? dragId : targetId)
                service.objectWillChange.send()
                return
            }
        }
        var ids = cameras.map(\.id)
        guard let fromIndex = ids.firstIndex(of: dragId),
              let toIndex = ids.firstIndex(of: targetId) else { return }
        ids.move(fromOffsets: IndexSet(integer: fromIndex), toOffset: toIndex > fromIndex ? toIndex + 1 : toIndex)
        AppSettings.shared.setCameraOrder(ids)
        service.objectWillChange.send()
    }

    func dropUpdated(info: DropInfo) -> DropProposal? {
        DropProposal(operation: .move)
    }

    func dropExited(info: DropInfo) {}
}
