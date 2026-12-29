import Foundation
import AppKit
import Combine
import ServiceManagement
import Security

extension Notification.Name {
    /// Posted when the active layout profile changes, so the open panel can
    /// restore that profile's saved window size for the current display.
    static let layoutProfileChanged = Notification.Name("layoutProfileChanged")
}

/// Main-actor isolated: SwiftUI reads and writes it there, and the few
/// off-main consumers (RTSP TLS pinning, stream teardown) take value
/// snapshots on the main actor instead of reaching in.
@MainActor
final class AppSettings: ObservableObject {
    static let shared = AppSettings()

    /// Every configured UniFi console, in display order. Cameras from all of
    /// them share one grid and one set of layout profiles. Managed through
    /// `AppSettings+Sites`; never empty after init (a fresh install gets one
    /// blank site so onboarding has something to fill in).
    @Published var sites: [ControllerSite] = []

    /// Where a captured snapshot goes: the clipboard, or a user-picked folder.
    enum SnapshotDestination: Int { case clipboard = 0, folder = 1 }

    /// Snapshot destination. Defaults to the clipboard; `.folder` additionally
    /// requires `snapshotFolderBookmark` to be set.
    @Published var snapshotDestination: SnapshotDestination {
        didSet { defaults.set(snapshotDestination.rawValue, forKey: Keys.snapshotDestination) }
    }

    /// Global fallback stream quality, used for any camera without a per-camera
    /// override (see `streamQuality(for:)`). Defaults to `.auto`.
    @Published var defaultStreamQuality: StreamQuality {
        didSet { defaults.set(defaultStreamQuality.rawValue, forKey: Keys.defaultStreamQuality) }
    }

    /// Bounds and default (seconds) for `streamKeepAliveSeconds`.
    nonisolated static let streamKeepAliveRange = 0...60
    nonisolated static let streamKeepAliveDefault = 10

    /// Clamps a stored keep-alive value into the supported range. Pure, so the
    /// bounds are unit-testable without touching UserDefaults.
    nonisolated static func clampStreamKeepAlive(_ value: Int) -> Int {
        min(max(value, streamKeepAliveRange.lowerBound), streamKeepAliveRange.upperBound)
    }

    /// How long (seconds) camera streams stay connected after the panel closes,
    /// so a quick reopen shows video instantly instead of re-fetching and
    /// re-creating every stream. 0 disconnects immediately on close.
    @Published var streamKeepAliveSeconds: Int {
        didSet { defaults.set(streamKeepAliveSeconds, forKey: Keys.streamKeepAliveSeconds) }
    }

    /// Whether video decoding is paused while the panel is closed during the
    /// keep-alive grace: streams stay connected (instant reopen) but the CPU
    /// drops to network-only. Only consulted when `streamKeepAliveSeconds > 0`.
    /// Defaults to on.
    @Published var pauseDecodeWhileClosed: Bool {
        didSet { defaults.set(pauseDecodeWhileClosed, forKey: Keys.pauseDecodeWhileClosed) }
    }

    /// Whether the camera panel stays open until closed explicitly (✕, the
    /// menu-bar icon, the hotkey) instead of closing on a click elsewhere or
    /// an app switch. A kept-open panel moves by its header and reopens where
    /// it was left (`panelOrigin`). Default off.
    @Published var keepPanelOpen: Bool {
        didSet { defaults.set(keepPanelOpen, forKey: Keys.keepPanelOpen) }
    }

    /// Whether a kept-open camera panel floats above other windows (`.floating`)
    /// or behaves like a normal window (`.normal`) so other windows can cover it.
    /// Only applies when `keepPanelOpen` is on. Default on.
    @Published var panelAlwaysOnTop: Bool {
        didSet { defaults.set(panelAlwaysOnTop, forKey: Keys.panelAlwaysOnTop) }
    }

    /// Temporarily stops every camera's detection pop-ups without touching
    /// the per-camera choices. Default off.
    @Published var popUpsPaused: Bool {
        didSet { defaults.set(popUpsPaused, forKey: Keys.popUpsPaused) }
    }

    /// How long a detection pop-up stays open after its detection ends.
    @Published var popUpLingerSeconds: Int {
        didSet { defaults.set(popUpLingerSeconds, forKey: Keys.popUpLingerSeconds) }
    }
    static let defaultPopUpLingerSeconds = 15

    /// Where detection pop-ups stack: the corner they grow out of, their
    /// size, and whether they stack in a column or a row.
    @Published var popUpCorner: PopUpCorner {
        didSet { defaults.set(popUpCorner.rawValue, forKey: Keys.popUpCorner) }
    }
    @Published var popUpSize: PopUpSize {
        didSet { defaults.set(popUpSize.rawValue, forKey: Keys.popUpSize) }
    }
    @Published var popUpDirection: PopUpDirection {
        didSet { defaults.set(popUpDirection.rawValue, forKey: Keys.popUpDirection) }
    }
    /// Name of the display pop-ups appear on; empty means the main display
    /// (also used when the named display isn't connected).
    @Published var popUpDisplay: String {
        didSet { defaults.set(popUpDisplay, forKey: Keys.popUpDisplay) }
    }
    /// Name of the system sound played when a chosen detection starts;
    /// empty for silence (the default).
    @Published var popUpSound: String {
        didSet { defaults.set(popUpSound, forKey: Keys.popUpSound) }
    }
    /// Where clicking an alert pop-up (or Open in Protect) opens the camera
    /// in the browser: the controller's local address or `unifi.ui.com`.
    enum BrowserTarget: String, CaseIterable {
        case local
        case unifiPortal

        var displayName: String {
            switch self {
            case .local:       return String(localized: "Local address")
            case .unifiPortal: return "unifi.ui.com"
            }
        }
    }

    @Published var browserTarget: BrowserTarget {
        didSet { defaults.set(browserTarget.rawValue, forKey: Keys.browserTarget) }
    }

    /// Optional `unifi.ui.com/consoles/<id>` URL or raw console ID used to
    /// deep-link directly to a camera's playback timeline on `unifi.ui.com`.
    @Published var unifiPortalConsole: String {
        didSet { defaults.set(unifiPortalConsole, forKey: Keys.unifiPortalConsole) }
    }

    /// When true and the main camera panel is open (e.g. kept open behind
    /// other windows), a matching detection brings the panel to the front and
    /// highlights the camera tile instead of opening a separate pop-up window.
    @Published var bringPanelToFrontOnDetection: Bool {
        didSet { defaults.set(bringPanelToFrontOnDetection, forKey: Keys.bringPanelToFrontOnDetection) }
    }
    /// The macOS alert sounds offered for detections.
    static let popUpSoundNames = ["Basso", "Blow", "Bottle", "Frog", "Funk", "Glass", "Hero",
                                  "Morse", "Ping", "Pop", "Purr", "Sosumi", "Submarine", "Tink"]
    /// Bottom-left corner (screen coordinates) where a kept-open panel was last
    /// left; nil until it has been shown once in that mode.
    var panelOrigin: NSPoint? {
        get {
            guard let xy = defaults.array(forKey: Keys.panelOrigin) as? [Double], xy.count == 2 else { return nil }
            return NSPoint(x: xy[0], y: xy[1])
        }
        set {
            if let p = newValue {
                defaults.set([Double(p.x), Double(p.y)], forKey: Keys.panelOrigin)
            } else {
                defaults.removeObject(forKey: Keys.panelOrigin)
            }
        }
    }

    /// Security-scoped bookmark to the folder where snapshots are saved.
    /// Used when `snapshotDestination` is `.folder`. The sandbox requires a
    /// bookmark to regain write access to a user-chosen folder across launches.
    @Published var snapshotFolderBookmark: Data? {
        didSet {
            if let data = snapshotFolderBookmark {
                defaults.set(data, forKey: Keys.snapshotFolderBookmark)
            } else {
                defaults.removeObject(forKey: Keys.snapshotFolderBookmark)
            }
            cachedSnapshotFolderPath = nil
        }
    }

    /// Display path memoised per bookmark, so Settings doesn't resolve the
    /// security-scoped bookmark on every render pass.
    var cachedSnapshotFolderPath: String?

    // MARK: - Stores

    /// Preference and secret backends. The app uses defaults and
    /// the Keychain; tests pass a private suite and an in-memory secret store.
    let defaults: UserDefaults
    let secrets: any SecretStoring

    // MARK: - Layout profile state (methods in AppSettings+LayoutProfiles)

    /// The currently selected profile's id. Drives all order/size/visibility
    /// reads below; publishing it re-renders the grid and header on switch.
    @Published var activeProfileID: String {
        didSet {
            guard activeProfileID != oldValue else { return }
            defaults.set(activeProfileID, forKey: Keys.activeProfileID)
        }
    }

    /// In-memory copy of the stored profile layouts. The grid consults
    /// order/size/visibility once per camera per body evaluation (and again per
    /// cell), which used to decode the whole UserDefaults dictionary every
    /// time — hundreds of decodes per render with a dozen cameras. All writes
    /// go through `writeProfileLayouts`, which keeps this in sync.
    var profileLayoutsCache: [String: [String: Any]]?

    // MARK: - Launch at login

    /// Set while reconciling the published value with the real registration state,
    /// to stop `didSet` from recursing back into `updateLoginItem()`.
    var isSyncingLoginItem = false

    @Published var launchAtLogin: Bool {
        didSet {
            guard !isSyncingLoginItem else { return }
            defaults.set(launchAtLogin, forKey: Keys.launchAtLogin)
            updateLoginItem()
        }
    }

    // MARK: - Appearance (Aurora UI)

    enum Appearance: Int, CaseIterable { case auto = 0, light = 1, dark = 2 }

    @Published var appearance: Appearance {
        didSet { defaults.set(appearance.rawValue, forKey: Keys.appearance) }
    }

    /// Hex string (without '#') for the user's chosen accent color.
    /// Defaults to system blue (0a84ff).
    @Published var accentColorHex: String {
        didSet { defaults.set(accentColorHex, forKey: Keys.accentColorHex) }
    }

    /// Whether the first-run onboarding has been completed / skipped.
    @Published var hasCompletedOnboarding: Bool {
        didSet { defaults.set(hasCompletedOnboarding, forKey: Keys.hasCompletedOnboarding) }
    }

    /// Whether the focus-view overlay help (keyboard-shortcut hints) and the
    /// on-screen PTZ d-pad are shown. Defaults to on.
    @Published var showFocusOverlayControls: Bool {
        didSet { defaults.set(showFocusOverlayControls, forKey: Keys.showFocusOverlayControls) }
    }

    /// Global speaker preference: whether focused streams play audio. Off (muted)
    /// by default so opening a camera never blasts sound unexpectedly.
    @Published var speakerEnabled: Bool {
        didSet { defaults.set(speakerEnabled, forKey: Keys.speakerEnabled) }
    }

    // MARK: - Keys

    enum Keys {
        static let ipAddress      = "unifi.ipAddress"
        static let apiKey         = "unifi.apiKey"
        // "unifi.usePlainRtsp" retired: the Integration API's stream tokens are
        // only valid on rtsps://:7441, so a plain-RTSP mode can't exist for
        // these on-demand streams (see ProtectService.toPlayableURL). Old
        // preference files may still carry the key; it's ignored.
        static let perDisplay     = "unifi.perDisplay"
        static let hiddenCameras  = "unifi.hiddenCameras"
        static let profiles       = "unifi.profiles"
        static let profileLayout  = "unifi.profileLayout"
        static let activeProfileID = "unifi.activeProfileID"
        static let videoDimensions = "unifi.videoDimensions"
        static let cameraFillModes = "unifi.cameraFillModes"
        static let secondaryLensPip = "unifi.secondaryLensPip"
        static let secondaryLensPipGrid = "unifi.secondaryLensPipGrid"
        static let hotkeyCode     = "unifi.hotkeyCode"
        static let hotkeyMods     = "unifi.hotkeyMods"
        static let username       = "unifi.username"
        static let password       = "unifi.password"
        static let launchAtLogin  = "unifi.launchAtLogin"
        static let autoStartPromptShown = "unifi.autoStartPromptShown"
        static let appearance     = "unifi.appearance"
        static let accentColorHex = "unifi.accentColorHex"
        static let hasCompletedOnboarding = "unifi.hasCompletedOnboarding"
        static let showFocusOverlayControls = "unifi.showFocusOverlayControls"
        static let speakerEnabled = "unifi.speakerEnabled"
        static let snapshotDestination = "unifi.snapshotDestination"
        static let snapshotFolderBookmark = "unifi.snapshotFolderBookmark"
        static let defaultStreamQuality = "unifi.defaultStreamQuality"
        static let cameraStreamQualities = "unifi.cameraStreamQualities"
        static let pinnedCameras  = "unifi.pinnedCameras"
        static let pinnedLastFrames = "unifi.pinnedLastFrames"
        static let popUpCameras = "unifi.popUpCameras"
        static let popUpTriggers = "unifi.popUpTriggers"
        static let popUpsPaused = "unifi.popUpsPaused"
        static let popUpLingerSeconds = "unifi.popUpLingerSeconds"
        static let popUpCorner = "unifi.popUpCorner"
        static let popUpSize = "unifi.popUpSize"
        static let popUpDirection = "unifi.popUpDirection"
        static let popUpDisplay = "unifi.popUpDisplay"
        static let popUpSound = "unifi.popUpSound"
        static let bringPanelToFrontOnDetection = "unifi.bringPanelToFrontOnDetection"
        static let browserTarget = "unifi.browserTarget"
        static let unifiPortalConsole = "unifi.unifiPortalConsole"
        static let sites          = "unifi.sites"
        /// Sites whose cameras were already distributed over the existing
        /// layout profiles (see `seedSiteCamerasIfNeeded`).
        static let seededSites    = "unifi.seededSites"
        static let appStorePromoShown = "unifi.appStorePromoShown"
        static let streamKeepAliveSeconds = "unifi.streamKeepAliveSeconds"
        static let pauseDecodeWhileClosed = "unifi.pauseDecodeWhileClosed"
        static let keepPanelOpen = "unifi.keepPanelOpen"
        static let panelAlwaysOnTop = "unifi.panelAlwaysOnTop"
        static let panelOrigin = "unifi.panelOrigin"
        static let lastPromotedUpdateVersion = "unifi.lastPromotedUpdateVersion"
    }

    /// Loads a sensitive value from the Keychain. On first run after upgrading,
    /// migrates any plaintext value still living in UserDefaults into the Keychain
    /// and clears the old copy.
    static func loadSecret(_ account: String, defaults: UserDefaults, secrets: any SecretStoring) -> String {
        if let value = secrets.get(account) { return value }
        if let legacy = defaults.string(forKey: account), !legacy.isEmpty {
            // Only drop the plaintext copy once the Keychain write succeeded;
            // otherwise the credential would be lost on this launch.
            if secrets.set(legacy, account: account) {
                defaults.removeObject(forKey: account)
            }
            return legacy
        }
        return ""
    }

    /// `shared` uses the real stores; tests inject a throwaway UserDefaults
    /// suite and an in-memory secret store so nothing touches the Keychain.
    init(defaults: UserDefaults = .standard, secrets: any SecretStoring = KeychainSecretStore()) {
        self.defaults = defaults
        self.secrets = secrets
        launchAtLogin = defaults.bool(forKey: Keys.launchAtLogin)
        let raw = defaults.object(forKey: Keys.appearance) as? Int
        appearance = Appearance(rawValue: raw ?? 0) ?? .auto
        accentColorHex = defaults.string(forKey: Keys.accentColorHex) ?? "0a84ff"
        hasCompletedOnboarding = defaults.bool(forKey: Keys.hasCompletedOnboarding)
        let showControls = defaults.object(forKey: Keys.showFocusOverlayControls)
        showFocusOverlayControls = showControls != nil
            ? defaults.bool(forKey: Keys.showFocusOverlayControls)
            : true
        speakerEnabled = defaults.bool(forKey: Keys.speakerEnabled)
        snapshotDestination = SnapshotDestination(
            rawValue: defaults.integer(forKey: Keys.snapshotDestination)) ?? .clipboard
        defaultStreamQuality = StreamQuality(
            rawValue: defaults.string(forKey: Keys.defaultStreamQuality) ?? "") ?? .auto
        snapshotFolderBookmark = defaults.data(forKey: Keys.snapshotFolderBookmark)
        let keepAlive = defaults.object(forKey: Keys.streamKeepAliveSeconds) as? Int
        streamKeepAliveSeconds = Self.clampStreamKeepAlive(keepAlive ?? Self.streamKeepAliveDefault)
        let pauseDecode = defaults.object(forKey: Keys.pauseDecodeWhileClosed)
        pauseDecodeWhileClosed = pauseDecode != nil
            ? defaults.bool(forKey: Keys.pauseDecodeWhileClosed)
            : true
        keepPanelOpen = defaults.bool(forKey: Keys.keepPanelOpen)
        let alwaysOnTop = defaults.object(forKey: Keys.panelAlwaysOnTop)
        panelAlwaysOnTop = alwaysOnTop != nil
            ? defaults.bool(forKey: Keys.panelAlwaysOnTop)
            : true
        popUpsPaused = defaults.bool(forKey: Keys.popUpsPaused)
        let linger = defaults.integer(forKey: Keys.popUpLingerSeconds)
        popUpLingerSeconds = linger > 0 ? linger : Self.defaultPopUpLingerSeconds
        popUpCorner = defaults.string(forKey: Keys.popUpCorner).flatMap(PopUpCorner.init(rawValue:)) ?? .bottomRight
        popUpSize = defaults.string(forKey: Keys.popUpSize).flatMap(PopUpSize.init(rawValue:)) ?? .medium
        popUpDirection = defaults.string(forKey: Keys.popUpDirection)
            .flatMap(PopUpDirection.init(rawValue:)) ?? .vertical
        popUpDisplay = defaults.string(forKey: Keys.popUpDisplay) ?? ""
        popUpSound = defaults.string(forKey: Keys.popUpSound) ?? ""
        let bringToFront = defaults.object(forKey: Keys.bringPanelToFrontOnDetection)
        bringPanelToFrontOnDetection = bringToFront != nil
            ? defaults.bool(forKey: Keys.bringPanelToFrontOnDetection)
            : true
        browserTarget = defaults.string(forKey: Keys.browserTarget)
            .flatMap(BrowserTarget.init(rawValue:)) ?? .local
        unifiPortalConsole = defaults.string(forKey: Keys.unifiPortalConsole) ?? ""
        activeProfileID = defaults.string(forKey: Keys.activeProfileID) ?? Self.defaultProfileID
        migrateLayoutProfilesIfNeeded()
        sites = loadSites()
    }

    /// One-time migration of the pre-profiles layout into a built-in "Default"
    /// profile: the global hidden set plus the main display's order/sizes become
    /// the Default profile's content. Panel sizes stay per-display, untouched.
    private func migrateLayoutProfilesIfNeeded() {
        let d = defaults
        guard d.array(forKey: Keys.profiles) == nil else { return }

        var content: [String: Any] = [:]
        if let hidden = d.stringArray(forKey: Keys.hiddenCameras), !hidden.isEmpty {
            content["hidden"] = hidden
        }
        if let all = d.dictionary(forKey: Keys.perDisplay) as? [String: [String: Any]] {
            let entry = all[Self.displayKey()]
                ?? all.values.first { $0["order"] != nil || $0["sizes"] != nil }
            if let order = entry?["order"] as? [String] { content["order"] = order }
            if let sizes = entry?["sizes"] as? [String: Int] { content["sizes"] = sizes }
        }

        var layouts = (d.dictionary(forKey: Keys.profileLayout) as? [String: [String: Any]]) ?? [:]
        layouts[Self.defaultProfileID] = content
        d.set(layouts, forKey: Keys.profileLayout)
        d.set([["id": Self.defaultProfileID, "name": defaultProfileName]], forKey: Keys.profiles)
        d.set(Self.defaultProfileID, forKey: Keys.activeProfileID)
        // Retire the global hidden set — visibility now lives in the profile.
        d.removeObject(forKey: Keys.hiddenCameras)
    }
}
