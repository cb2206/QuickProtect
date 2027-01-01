import SwiftUI

/// Window-level state that AppDelegate owns but views need to read: whether
/// the panel is in true fullscreen, and the pinned floating-window manager.
/// Injected into the SwiftUI environment (`\.appState`) so views never reach
/// for `NSApp.delegate`.
@MainActor
final class AppState: ObservableObject {
    @Published var isInTrueFullscreen = false
    /// Fullscreen was entered from the grid, so leaving a camera goes back to
    /// the fullscreen grid instead of the window.
    var fullscreenStartedFromGrid = false
    /// The panel fills a display as a wall monitor until it is ended.
    @Published var isWallMonitor = false
    /// Height of everything above the grid (title bar, header, site notices),
    /// reported by the grid; AppDelegate shapes the panel with it.
    var gridChromeHeight: CGFloat?
    /// What the grid shows and how far it is scrolled, reported by the grid;
    /// AppDelegate tells from it whether an alert's camera is already in view.
    var gridViewport: GridViewport?
    var gridScrollOffset: CGFloat = 0
    /// Set by AppDelegate once the manager exists; nil in previews and tests.
    var pinnedWindows: PinnedWindowManager?
}

private struct AppStateKey: EnvironmentKey {
    /// Inert instance for views hosted without an injection: never
    /// fullscreen, no pinning available. SwiftUI materialises environment
    /// defaults on the main thread.
    static let defaultValue = MainActor.assumeIsolated { AppState() }
}

extension EnvironmentValues {
    var appState: AppState {
        get { self[AppStateKey.self] }
        set { self[AppStateKey.self] = newValue }
    }
}
