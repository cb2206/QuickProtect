import XCTest
import AppKit

final class PanelPlacementTests: XCTestCase {
    private let main = NSRect(x: 0, y: 0, width: 1440, height: 875)
    private let right = NSRect(x: 1440, y: -200, width: 1920, height: 1055)
    private let size = NSSize(width: 640, height: 400)

    func testLevelFollowsKeepOpenAndAlwaysOnTop() {
        XCTAssertEqual(PanelPlacement.level(keepOpen: true, alwaysOnTop: true), .floating)
        XCTAssertEqual(PanelPlacement.level(keepOpen: true, alwaysOnTop: false), .normal)
        // A popover always sits with the menus, whatever the switch says.
        XCTAssertEqual(PanelPlacement.level(keepOpen: false, alwaysOnTop: true), .popUpMenu)
        XCTAssertEqual(PanelPlacement.level(keepOpen: false, alwaysOnTop: false), .popUpMenu)
        // Pinned windows (`.popUpMenu + 1`) must stay above the panel either way.
        XCTAssertLessThan(PanelPlacement.level(keepOpen: false, alwaysOnTop: true).rawValue, NSWindow.Level.popUpMenu.rawValue + 1)
    }

    func testOriginOnScreenIsKept() {
        let saved = NSPoint(x: 100, y: 200)
        XCTAssertEqual(PanelPlacement.restoredOrigin(saved: saved, size: size, visibleFrames: [main, right]), saved)
    }

    func testOriginOnSecondScreenIsKept() {
        let saved = NSPoint(x: 2000, y: 100)
        XCTAssertEqual(PanelPlacement.restoredOrigin(saved: saved, size: size, visibleFrames: [main, right]), saved)
    }

    func testPanelHangingOffTheEdgeIsPulledBack() {
        // Center still on the main screen, right and top edges past it.
        let saved = NSPoint(x: 1000, y: 600)
        let restored = PanelPlacement.restoredOrigin(saved: saved, size: size, visibleFrames: [main])
        XCTAssertEqual(restored, NSPoint(x: main.maxX - size.width, y: main.maxY - size.height))
    }

    func testGoneDisplayGivesNil() {
        // Saved on the right-hand display, which is no longer attached.
        XCTAssertNil(PanelPlacement.restoredOrigin(saved: NSPoint(x: 2000, y: 100), size: size, visibleFrames: [main]))
    }

    func testPanelLargerThanScreenPinsToItsOrigin() {
        let small = NSRect(x: 0, y: 0, width: 500, height: 300)
        let restored = PanelPlacement.restoredOrigin(saved: NSPoint(x: -50, y: -20), size: size, visibleFrames: [small])
        XCTAssertEqual(restored, NSPoint(x: 0, y: 0))
    }

    // MARK: - Shape (panel follows the grid)

    private let minimum = NSSize(width: 400, height: 300)

    private func fit(_ count: Int, in requested: NSSize, chrome: CGFloat, aspect: CGFloat = 16.0 / 9.0) -> GridLayout {
        GridLayout(items: (0..<count).map { GridLayout.Item(id: "c\($0)", aspect: aspect) }, mode: .fit,
                   viewport: CGSize(width: requested.width, height: requested.height - chrome))
    }

    /// The reported case: zooming the panel on a 1920×1080 screen shows all
    /// four cameras, edge to edge.
    func testShapeTrimsTheBarsBesideTheCameras() {
        let requested = NSSize(width: 1920, height: 1050)
        let size = PanelPlacement.shapedSize(requested: requested, chromeHeight: 71,
                                             layout: fit(4, in: requested, chrome: 71), minimum: minimum)
        XCTAssertEqual(size.height, 1050, accuracy: 1)
        XCTAssertEqual(size.width, 1738, accuracy: 5)
    }

    func testShapingAShapedPanelChangesNothing() {
        let requested = NSSize(width: 1200, height: 500)
        let once = PanelPlacement.shapedSize(requested: requested, chromeHeight: 71,
                                             layout: fit(5, in: requested, chrome: 71), minimum: minimum)
        let twice = PanelPlacement.shapedSize(requested: once, chromeHeight: 71,
                                              layout: fit(5, in: once, chrome: 71), minimum: minimum)
        XCTAssertEqual(once.width, twice.width, accuracy: 1)
        XCTAssertEqual(once.height, twice.height, accuracy: 1)
    }

    func testShapeRespectsTheMinimumAndLeavesScrollingOrEmptyGridsAlone() {
        let requested = NSSize(width: 900, height: 420)
        let portrait = PanelPlacement.shapedSize(requested: requested, chromeHeight: 71,
                                                 layout: fit(1, in: requested, chrome: 71, aspect: 0.6), minimum: minimum)
        XCTAssertEqual(portrait.width, 400)
        for count in [0, 60] {
            XCTAssertEqual(PanelPlacement.shapedSize(requested: requested, chromeHeight: 71,
                                                     layout: fit(count, in: requested, chrome: 71), minimum: minimum), requested)
        }
    }

    func testResizedFrameKeepsTheTopLeftCornerOnScreen() {
        let screen = NSRect(x: 0, y: 0, width: 1920, height: 1050)
        let frame = NSRect(x: 100, y: 200, width: 800, height: 600)
        XCTAssertEqual(PanelPlacement.resizedFrame(frame, to: NSSize(width: 700, height: 400), visibleFrame: screen),
                       NSRect(x: 100, y: 400, width: 700, height: 400))
        let grown = PanelPlacement.resizedFrame(NSRect(x: 1500, y: 0, width: 400, height: 300),
                                                to: NSSize(width: 1000, height: 900), visibleFrame: screen)
        XCTAssertEqual(grown, NSRect(x: 920, y: 0, width: 1000, height: 900))
    }

    /// Mixed shapes, seen on screen: the panel was shaped to one split, and
    /// the grid then preferred another inside it, with bars above and below.
    func testShapedPanelHasNoBarsWithMixedCameraShapes() {
        let wide: CGFloat = 16.0 / 9.0
        let aspects: [CGFloat] = [wide, wide, wide, wide, 0.75, 2560.0 / 720.0]
        let items = aspects.enumerated().map { GridLayout.Item(id: "c\($0.offset)", aspect: $0.element) }
        let minimum = CGSize(width: 400, height: 300)
        func layout(_ size: CGSize) -> GridLayout {
            GridLayout(items: items, mode: .featured, featuredID: "c3",
                       viewport: CGSize(width: size.width, height: size.height - 74.5))
        }
        let size = PanelPlacement.settledSize(CGSize(width: 700, height: 400)) {
            PanelPlacement.shapedSize(requested: $0, chromeHeight: 74.5, layout: layout($0), minimum: minimum)
        }
        XCTAssertEqual(layout(size).huggingSize.height, size.height - 74.5, accuracy: 3)
        XCTAssertEqual(layout(size).huggingSize.width, size.width, accuracy: 3)
    }

    func testSettledSizeStopsWhenNothingSettles() {
        var calls = 0
        _ = PanelPlacement.settledSize(CGSize(width: 1000, height: 1000)) { size in
            calls += 1
            return CGSize(width: size.width - 50, height: size.height)
        }
        XCTAssertEqual(calls, 4)
    }
}
