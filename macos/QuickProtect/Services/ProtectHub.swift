import Foundation
import Combine
import CoreGraphics

/// Merges every configured site's `ProtectService` into the one camera list
/// the UI shows, and routes each per-camera call (streams, PTZ, snapshots) to
/// the console that camera belongs to. Also holds the panel-wide UI state
/// (popover open, focus mode) that used to live on the single service.
///
/// A site that fails (unreachable, rejected key, changed certificate) drops
/// out of the merged list and is reported in `siteIssues`; the grid only
/// gives way to a full-screen state card when no site is usable. The exception
/// is the time right after sleep, when the network is often not up yet: see
/// "Stream holds". A site that can't be reached is tried again by itself: see
/// "Reconnecting".
@MainActor
final class ProtectHub: ObservableObject {

    /// A site that currently contributes no cameras, and why.
    struct SiteIssue: Identifiable, Equatable {
        let siteID: String
        let siteName: String
        let message: String
        let isCertificateChange: Bool
        var id: String { siteID }
    }

    /// What the grid area shows.
    enum GridState: Equatable {
        case loading
        case certificateChanged
        case error(String)
        case empty
        case cameras
    }

    /// Cameras from every healthy site, in site order (layout profiles then
    /// apply the user's order). A camera id seen twice — the same console
    /// added as two sites — is kept once.
    @Published private(set) var cameras: [Camera] = []
    /// Any site is fetching (header spinner).
    @Published private(set) var isLoading = false
    /// Every site is fetching (the grid shows the connecting card).
    @Published private(set) var isLoadingAll = false
    @Published private(set) var siteIssues: [SiteIssue] = []
    /// PTZ-only problems from any site, surfaced as a toast on the focused camera.
    @Published var ptzErrorMessage: String?
    /// Cameras that currently report motion, a detection or a ring, from every
    /// site's event feed. Empty unless `watchActivity(highlights: true, …)`.
    @Published private(set) var activity: [String: ActivityKind] = [:]
    /// Set by AppDelegate when the popover opens/closes so cells can pause players.
    @Published var isPopoverOpen = false {
        didSet {
            guard isPopoverOpen != oldValue else { return }
            // A long wait from before would outlast the panel's own attempt.
            if isPopoverOpen { reconnects.keys.forEach(endReconnect) }
            updateReconnects()
        }
    }
    /// True while a camera is focused (single-camera view). Drives the popover
    /// header swap so the camera's own top bar replaces the grid header.
    @Published var isFocusMode = false
    /// Remembers which camera was focused so it can be restored when the panel reopens.
    var lastFocusedCameraId: String?

    /// A site's address or API key is about to change (fires before the new
    /// value is stored, so teardown still addresses the old controller).
    let connectionWillChange = PassthroughSubject<String, Never>()
    /// Every message about a camera event, from the feeds that run.
    let detections = PassthroughSubject<CameraDetection, Never>()
    /// A clicked alert's camera, to enlarge as soon as the grid has it.
    struct FocusRequest: Equatable {
        let cameraID: String
        var madeAt = Date()
        /// A site that comes back much later must not change what is on screen.
        func isCurrent(at now: Date = Date()) -> Bool { now.timeIntervalSince(madeAt) < 30 }
    }
    /// The grid clears it.
    @Published var focusRequest: FocusRequest?
    /// A site was removed; its pinned windows should close.
    let siteRemoved = PassthroughSubject<String, Never>()

    private let settings: AppSettings
    private let makeService: (ControllerSite) -> ProtectService
    private(set) var sites: [ControllerSite] = []
    private var services: [String: ProtectService] = [:]
    private var feeds: [String: ActivityFeed] = [:]
    private var watchesHighlights = false
    private var alertingCameras: Set<String> = []
    /// Sites whose address or API key is being edited.
    private var editedSites: Set<String> = []

    /// Whether a site's streams must wait, and how often they had to. The count
    /// lets a tile notice a hold that came and went between two renders.
    struct StreamHold: Equatable {
        var isHeld = false
        var count = 0
    }
    @Published private(set) var streamHolds: [String: StreamHold] = [:]
    /// A site answered after sleep; whatever plays from it can connect.
    let siteReconnected = PassthroughSubject<String, Never>()
    private var isAsleep = false
    /// Whether something other than the panel waits for cameras a site hasn't
    /// listed yet, such as a pinned window to restore. Set by AppDelegate.
    var needsCamerasInBackground: () -> Bool = { false }
    private var reconnects: [String: Task<Void, Never>] = [:]
    /// Sites whose current request is an automatic one behind an error that is
    /// already on screen, which shouldn't blink with every attempt.
    private var quietFetches: Set<String> = []
    /// Failed attempts per site since waking, or since it was last reached.
    private var failedReconnects: [String: Int] = [:]
    /// Waits between attempts to reach a site. Replaced by tests.
    var reconnectSleep: @MainActor (TimeInterval) async throws -> Void = { try await Task.sleep(for: .seconds($0)) }
    private var subscriptions: [String: Set<AnyCancellable>] = [:]
    private var sitesSubscription: AnyCancellable?
    /// Last known site of every camera any service listed — including those
    /// of a currently failing site, so their streams can still be released.
    private var siteForCamera: [String: String] = [:]

    init(settings: AppSettings = .shared, makeService: ((ControllerSite) -> ProtectService)? = nil) {
        self.settings = settings
        self.makeService = makeService ?? { ProtectService(settings: $0, siteID: $0.id) }
        reconcileServices(with: settings.sites)
        // @Published delivers the new array before it is stored, so the
        // reconcile works from the emitted value, never `settings.sites`.
        sitesSubscription = settings.$sites.dropFirst().sink { [weak self] sites in
            self?.reconcileServices(with: sites)
        }
    }

    // MARK: - Services per site

    func service(forSite id: String) -> ProtectService? { services[id] }

    func service(for camera: Camera) -> ProtectService? {
        services[camera.siteID] ?? service(forCameraID: camera.id)
    }

    func service(forCameraID id: String) -> ProtectService? {
        siteForCamera[id].flatMap { services[$0] }
    }

    func site(for camera: Camera) -> ControllerSite? {
        let id = camera.siteID.isEmpty ? siteForCamera[camera.id] : camera.siteID
        return sites.first { $0.id == id }
    }

    /// Site label for a camera's tile badge; nil while only one site exists.
    func siteBadge(for camera: Camera) -> String? {
        guard sites.count > 1 else { return nil }
        return site(for: camera)?.displayName
    }

    private func reconcileServices(with newSites: [ControllerSite]) {
        let ids = Set(newSites.map(\.id))
        for (id, service) in services where !ids.contains(id) {
            siteRemoved.send(id)
            // The same console can be listed by another site as well.
            let kept = services.filter { ids.contains($0.key) }.flatMap { $0.value.cameras.map(\.id) }
            settings.forgetAlerts(for: Set(service.cameras.map(\.id)).subtracting(kept))
            service.cancelFetch()
            service.cleanupStreams()
            service.cleanupPinnedStreams()
            feeds.removeValue(forKey: id)?.stop()
            endReconnect(id)
            failedReconnects[id] = nil
            streamHolds[id] = nil
            services[id] = nil
            subscriptions[id] = nil
        }
        for site in newSites where services[site.id] == nil {
            let service = makeService(site)
            services[site.id] = service
            let feed = ActivityFeed { [weak service] in service?.makeEventSocket() }
            feed.onDetection = { [weak self] in self?.detections.send($0) }
            feeds[site.id] = feed
            subscribe(service, site: site, feed: feed)
        }
        sites = newSites
        recompute()
    }

    private func subscribe(_ service: ProtectService, site: ControllerSite, feed: ActivityFeed) {
        var bag = Set<AnyCancellable>()
        // objectWillChange fires before the change lands; the run-loop hop
        // reads the settled values.
        service.objectWillChange
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in self?.recompute() }
            .store(in: &bag)
        site.$name.dropFirst()
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in self?.recompute() }
            .store(in: &bag)
        service.$ptzErrorMessage
            .compactMap { $0 }
            .receive(on: RunLoop.main)
            .sink { [weak self, weak service] message in
                self?.ptzErrorMessage = message
                service?.ptzErrorMessage = nil
            }
            .store(in: &bag)
        feed.$active
            .dropFirst()
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in self?.mergeActivity() }
            .store(in: &bag)
        let siteID = site.id
        site.connectionChanges
            .sink { [weak self] in self?.connectionWillChange.send(siteID) }
            .store(in: &bag)
        subscriptions[site.id] = bag
    }

    // MARK: - Activity

    /// Follows the event feeds that are needed: all of them for `highlights`
    /// (only while a grid is on screen: nobody sees one otherwise), and those
    /// of the sites with a camera in `alerts` also while the panel is closed.
    func watchActivity(highlights: Bool, alerts: Set<String>) {
        guard highlights != watchesHighlights || alerts != alertingCameras else { return }
        watchesHighlights = highlights
        alertingCameras = alerts
        reconcileFeeds()
        mergeActivity()
        updateReconnects()
    }

    private func reconcileFeeds() {
        for (id, feed) in feeds {
            if needsFeed(siteID: id) { feed.start() } else { feed.stop() }
        }
    }

    private func needsFeed(siteID: String) -> Bool {
        guard !isAsleep, !editedSites.contains(siteID) else { return false }
        if watchesHighlights, !isHeld(siteID) { return true }
        // Alerts don't wait for a hold to end: after sleep that takes an open
        // panel, and the feed keeps trying by itself until the network is up.
        guard !alertingCameras.isEmpty, let service = services[siteID] else { return false }
        if service.cameras.contains(where: { alertingCameras.contains($0.id) }) { return true }
        // Until a site has delivered its list, a camera nobody has listed may be its.
        return service.cameras.isEmpty && service.lastFetchOutcome != .succeeded && hasUnlistedAlertCamera
    }

    /// The sites whose event feed is being followed.
    var followedSites: Set<String> { Set(feeds.filter { $0.value.isRunning }.keys) }

    private func mergeActivity() {
        let merged = (watchesHighlights ? Array(feeds.values) : []).reduce(into: [String: ActivityKind]()) { result, feed in
            result.merge(feed.active) { min($0, $1) }
        }
        if merged != activity { activity = merged }
    }

    // MARK: - Merged state

    /// Rebuilds the merged camera list, loading flags and per-site issues.
    /// Also distributes a newly added site's first cameras over the layout
    /// profiles (see `AppSettings.seedSiteCamerasIfNeeded`).
    func recompute() {
        var merged: [Camera] = []
        var seen = Set<String>()
        var map: [String: String] = [:]
        var issues: [SiteIssue] = []
        var toSeed: [(siteID: String, ids: [String])] = []
        var anyFetching = false
        var anyLoading = false
        var allLoading = !sites.isEmpty

        for site in sites {
            guard let service = services[site.id] else { continue }
            let showsLoading = service.isLoading && !quietFetches.contains(site.id)
            anyFetching = anyFetching || service.isLoading
            anyLoading = anyLoading || showsLoading
            allLoading = allLoading && showsLoading
            for cam in service.cameras where map[cam.id] == nil { map[cam.id] = site.id }

            if service.certificateChange != nil {
                issues.append(SiteIssue(siteID: site.id, siteName: site.displayName,
                                        message: ProtectService.certificateChangedMessage,
                                        isCertificateChange: true))
                continue
            }
            if let error = service.errorMessage {
                let keepsCameras = isReconnecting(service)
                if !keepsCameras || failedReconnects[site.id, default: 0] >= Self.quietReconnects {
                    issues.append(SiteIssue(siteID: site.id, siteName: site.displayName,
                                            message: error, isCertificateChange: false))
                }
                if !keepsCameras { continue }
            }
            for cam in service.cameras where seen.insert(cam.id).inserted {
                merged.append(cam)
            }
            // Only the cameras this site owns: the same console added twice
            // must not hide the first site's cameras in the other profiles.
            toSeed.append((site.id, service.cameras.map(\.id).filter { map[$0] == site.id }))
        }
        // Only once every site has finished loading, so camera ownership is
        // settled (the next completion recomputes again).
        if !anyFetching {
            for (siteID, ids) in toSeed { settings.seedSiteCamerasIfNeeded(siteID: siteID, cameraIDs: ids) }
            // A site that is down leaves its cameras out, and a layout judged
            // without them could settle on the wrong mode.
            if issues.isEmpty { settings.seedGridModesIfNeeded(cameraIDs: merged.map(\.id)) }
        }

        siteForCamera = map
        reconcileFeeds()
        if !Self.sameCameras(merged, cameras) { cameras = merged }
        if isLoading != anyLoading { isLoading = anyLoading }
        if isLoadingAll != allLoading { isLoadingAll = allLoading }
        if siteIssues != issues { siteIssues = issues }

        // Any fetch may be the one the console answers, such as the Retry
        // button's; the tiles shouldn't sit out the wait for the next attempt.
        for siteID in Array(reconnects.keys) where hasAnswered(siteID) { release(siteID) }
        updateReconnects()
    }

    /// Camera has no Equatable (its channel list doesn't need one); compare
    /// what the UI renders so unrelated service changes don't republish.
    private static func sameCameras(_ lhs: [Camera], _ rhs: [Camera]) -> Bool {
        lhs.count == rhs.count && zip(lhs, rhs).allSatisfy { a, b in
            a.id == b.id && a.name == b.name && a.state == b.state && a.siteID == b.siteID
                && a.isPtz == b.isPtz && a.canZoom == b.canZoom && a.secondaryLens == b.secondaryLens
                && a.channels.count == b.channels.count
                && a.detectableObjects == b.detectableObjects && a.detectsSound == b.detectsSound
        }
    }

    /// What the grid shows. With one site this is exactly the old
    /// single-controller behaviour; with several, a failing site only shows
    /// as a banner while another still delivers cameras.
    /// Cameras already on screen outrank a refresh in flight (every panel open
    /// refetches): swapping in the loading card would tear down every tile —
    /// cancelling stream requests mid-POST and fully stopping kept-alive
    /// secondary streams — only to rebuild them a moment later. The header's
    /// refresh spinner shows the refetch instead.
    var gridState: GridState {
        if !cameras.isEmpty { return .cameras }
        if isLoading { return .loading }
        if siteIssues.contains(where: \.isCertificateChange) { return .certificateChanged }
        if let message = combinedErrorMessage { return .error(message) }
        return .empty
    }

    /// The issue text for the full error card: the bare message with one
    /// site, otherwise one "Site: message" line per failing site.
    var combinedErrorMessage: String? {
        let errors = siteIssues.filter { !$0.isCertificateChange }
        guard !errors.isEmpty else { return nil }
        if sites.count == 1 { return errors[0].message }
        return errors.map { "\($0.siteName): \($0.message)" }.joined(separator: "\n")
    }

    /// The first site whose certificate change awaits review.
    var pendingCertificateService: ProtectService? {
        sites.lazy.compactMap { self.services[$0.id] }.first { $0.certificateChange != nil }
    }

    // MARK: - Fan-out

    /// Fetches the camera list of one site, or of all of them concurrently
    /// (each service coalesces and throttles on its own).
    func fetchCameras(siteID: String? = nil, forced: Bool = false) async {
        let asked = sites.map(\.id).filter { siteID == nil || $0 == siteID }
        // Someone asks for this one, also if it joins an attempt under way.
        if !quietFetches.isDisjoint(with: asked) {
            quietFetches.subtract(asked)
            recompute()
        }
        let all = asked.compactMap { services[$0] }
        await withTaskGroup(of: Void.self) { group in
            for service in all {
                group.addTask { await service.fetchCameras(forced: forced) }
            }
        }
        recompute()
    }

    /// For an event of a camera no site has listed yet; asks nothing of an
    /// address that is being edited.
    func fetchCamerasForAlert() async {
        await withTaskGroup(of: Void.self) { group in
            for site in sites where !editedSites.contains(site.id) {
                group.addTask { await self.fetchCameras(siteID: site.id) }
            }
        }
    }

    func refetchForNewConnection(siteID: String) async {
        // The open feed still talks to the old console.
        if let feed = feeds[siteID], feed.isRunning {
            feed.stop()
            reconcileFeeds()
        }
        await services[siteID]?.refetchForNewConnection()
        recompute()
    }

    func cancelFetch() {
        services.values.forEach { $0.cancelFetch() }
    }

    func cleanupStreams() {
        services.values.forEach { $0.cleanupStreams() }
    }

    func cleanupPinnedStreams() {
        services.values.forEach { $0.cleanupPinnedStreams() }
    }

    /// Waits up to `timeout` in total (not per site) for pending releases.
    func waitForStreamReleases(timeout: TimeInterval) {
        let deadline = Date().addingTimeInterval(timeout)
        for service in services.values {
            service.waitForStreamReleases(timeout: max(0, deadline.timeIntervalSinceNow))
        }
    }

    /// Trusts `host`'s pending certificate through the service(s) that use it,
    /// so their cards clear and their streams reconnect.
    func trustPendingCertificate(host: String) {
        let matching = services.values.filter { $0.certificateChange?.host == host }
        if matching.isEmpty {
            // A pin under another key format (listed in Settings) — any service
            // can promote it in the shared store.
            sites.first.flatMap { services[$0.id] }?.trustPendingCertificate(host: host)
        } else {
            matching.forEach { $0.trustPendingCertificate(host: host) }
        }
    }

    // MARK: - Stream holds
    //
    // While a site is held, its tiles ask for no streams and its event feed is
    // closed. Sleep holds every site. After waking, a site is released once its
    // console has answered, so the tiles wait for the network instead of each
    // failing at it, and a single request per site does the trying. Only the
    // feeds alerts need are back at once (see `needsFeed`).

    func isHeld(_ siteID: String) -> Bool { streamHolds[siteID]?.isHeld == true }

    func streamHold(for camera: Camera) -> StreamHold {
        service(for: camera).flatMap { streamHolds[$0.siteID] } ?? StreamHold()
    }

    /// The Mac is about to sleep.
    func suspendForSleep() {
        isAsleep = true
        hold()
    }

    /// The Mac is awake and so is a display.
    func resumeAfterWake() {
        isAsleep = false
        reconcileFeeds()
        updateReconnects()
    }

    /// A site's address or API key is being edited, which ends all streams.
    /// Until `releaseStreams`, nothing is asked of a half-typed one, and no site
    /// for its cameras; the other sites' alerts go on.
    func holdStreams(editing siteID: String) {
        editedSites.insert(siteID)
        hold()
    }

    private func hold() {
        reconnects.keys.forEach(endReconnect)
        failedReconnects.removeAll()
        for siteID in services.keys where !isHeld(siteID) {
            streamHolds[siteID, default: StreamHold()].isHeld = true
            streamHolds[siteID, default: StreamHold()].count += 1
        }
        reconcileFeeds()
        mergeActivity()
    }

    /// Ends a hold that isn't about sleep.
    func releaseStreams() {
        editedSites.removeAll()
        guard !isAsleep else { return }
        // All at once: judged while the others are still held, a site that
        // can't be reached would lose its attempts.
        services.keys.forEach(endReconnect)
        failedReconnects.removeAll()
        let held = services.keys.filter(isHeld)
        for siteID in held { streamHolds[siteID]?.isHeld = false }
        recompute()
        for siteID in held { resume(siteID) }
    }

    private func release(_ siteID: String) {
        endReconnect(siteID)
        failedReconnects[siteID] = nil
        let wasHeld = isHeld(siteID)
        // First the fresh camera list, so the tiles that start know their state.
        if wasHeld { streamHolds[siteID]?.isHeld = false }
        recompute()
        if wasHeld { resume(siteID) } else { feeds[siteID]?.retryNow() }
    }

    /// A site's hold is over.
    private func resume(_ siteID: String) {
        feeds[siteID]?.retryNow()
        siteReconnected.send(siteID)
    }

    /// Whether a failed fetch leaves the site's cameras on screen: it is being
    /// reached again, and nothing says it won't be.
    private func isReconnecting(_ service: ProtectService) -> Bool {
        guard isHeld(service.siteID), !service.cameras.isEmpty else { return false }
        return service.lastFetchOutcome == .unreachable || service.lastFetchOutcome == .cancelled
    }

    // MARK: - Reconnecting
    //
    // A site that can't be reached is asked for its cameras again and again:
    // after sleep (see above), and also when the app started before the network
    // was up or the console was away for a while.

    /// Failed attempts that are normal while Wi-Fi comes up, and not worth a
    /// notice above the grid.
    static let quietReconnects = 3

    /// Seconds to wait after the given number of failed attempts.
    static func reconnectDelay(afterFailures count: Int, longest: TimeInterval) -> TimeInterval {
        min(longest, TimeInterval(1 << min(max(count - 1, 0), 6)))
    }

    /// Short while tiles on screen wait for the network after sleep, longer for
    /// a console that may be away for good, longest with the panel closed.
    private func longestReconnectDelay(_ siteID: String) -> TimeInterval {
        guard isPopoverOpen else { return 60 }
        return isHeld(siteID) ? 10 : 30
    }

    /// Whether to keep asking a site for its cameras: it hasn't answered, and
    /// someone is waiting. With the panel closed that is a pinned window that
    /// can't be restored before the site lists its camera, or an alert that
    /// can't name it. A site that has listed its cameras only needs its feed,
    /// which reconnects by itself.
    private func needsReconnect(_ siteID: String) -> Bool {
        guard !isAsleep, editedSites.isEmpty, let service = services[siteID] else { return false }
        let outcome = service.lastFetchOutcome
        guard isHeld(siteID) || outcome == .unreachable || outcome == .cancelled else { return false }
        return isPopoverOpen
            || (service.cameras.isEmpty && (hasUnlistedAlertCamera || needsCamerasInBackground()))
    }

    private var hasUnlistedAlertCamera: Bool { alertingCameras.contains { siteForCamera[$0] == nil } }

    private func updateReconnects() {
        for (siteID, service) in services {
            let isNeeded = needsReconnect(siteID)
            if isNeeded, reconnects[siteID] == nil {
                if isHeld(siteID) { service.forgetFetchOutcome() }
                reconnects[siteID] = Task { [weak self] in await self?.reconnect(siteID) }
            } else if !isNeeded {
                endReconnect(siteID)
            }
        }
    }

    /// The only way to call the attempts off: one cancelled during its fetch
    /// returns without clearing up, and a site left in `quietFetches` would
    /// never show a spinner again.
    private func endReconnect(_ siteID: String) {
        guard let running = reconnects.removeValue(forKey: siteID) else { return }
        running.cancel()
        quietFetches.remove(siteID)
        if !isHeld(siteID) { failedReconnects[siteID] = nil }
    }

    /// Whether the console answered since the attempts began, for better or worse.
    private func hasAnswered(_ siteID: String) -> Bool {
        guard let service = services[siteID], !service.isLoading else { return false }
        return service.lastFetchOutcome == .succeeded || service.lastFetchOutcome == .rejected
    }

    private func reconnect(_ siteID: String) async {
        // A site that isn't held has just failed to answer, so that one waits first.
        var hasFailed = !isHeld(siteID)
        while !Task.isCancelled, let service = services[siteID] {
            if hasFailed {
                let failures = failedReconnects[siteID, default: 0] + 1
                failedReconnects[siteID] = failures
                recompute()
                do {
                    let longest = longestReconnectDelay(siteID)
                    try await reconnectSleep(Self.reconnectDelay(afterFailures: failures, longest: longest))
                } catch {
                    return  // cancelled: no longer needed, or released
                }
                guard !Task.isCancelled else { return }
            }
            // One the user is waiting for keeps its spinner.
            if !isHeld(siteID), !service.isLoading { quietFetches.insert(siteID) }
            await service.fetchCameras()
            // Whoever cancelled this cleared up (`endReconnect`).
            guard !Task.isCancelled else { return }
            quietFetches.remove(siteID)
            if hasAnswered(siteID) {
                release(siteID)
                return
            }
            hasFailed = true
        }
    }

    // MARK: - Per-camera routing

    func controllerAddress(for camera: Camera) -> ControllerAddress? {
        service(for: camera)?.controllerAddress
    }

    func createRtspStreamURL(for camera: Camera,
                             quality: String = "medium") async -> (url: URL, quality: String)? {
        await service(for: camera)?.createRtspStreamURL(for: camera, quality: quality)
    }

    func releaseStream(for cameraId: String, quality: String) {
        service(forCameraID: cameraId)?.releaseStream(for: cameraId, quality: quality)
    }

    func fetchPackageSnapshot(for camera: Camera) async -> CGImage? {
        await service(for: camera)?.fetchPackageSnapshot(for: camera)
    }

    func fetchCameraSnapshot(for camera: Camera) async -> CGImage? {
        await service(for: camera)?.fetchCameraSnapshot(for: camera)
    }

    /// The still image for an alert; nil if the console is slow or busy.
    func fetchAlertImage(for camera: Camera) async -> Data? {
        await service(for: camera)?.fetchAlertImage(for: camera)
    }

    func ptzSetAxes(cameraId: String, pan: Double? = nil, tilt: Double? = nil, zoom: Double? = nil) {
        service(forCameraID: cameraId)?.ptzSetAxes(cameraId: cameraId, pan: pan, tilt: tilt, zoom: zoom)
    }

    func ptzStopAll(cameraId: String) {
        service(forCameraID: cameraId)?.ptzStopAll(cameraId: cameraId)
    }
}
