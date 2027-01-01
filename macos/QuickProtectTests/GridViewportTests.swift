import XCTest

final class GridViewportTests: XCTestCase {

    private let frames = ["top": CGRect(x: 0, y: 0, width: 400, height: 200),
                          "bottom": CGRect(x: 0, y: 200, width: 400, height: 200)]

    private func viewport(height: CGFloat, focused: String? = nil) -> GridViewport {
        GridViewport(frames: frames, size: CGSize(width: 400, height: height), focusedCameraID: focused)
    }

    func testTilesInTheGridShow() {
        XCTAssertTrue(viewport(height: 400).shows("top", scrolledBy: 0))
        XCTAssertTrue(viewport(height: 400).shows("bottom", scrolledBy: 0))
        XCTAssertFalse(viewport(height: 400).shows("hidden", scrolledBy: 0))
    }

    func testTheEnlargedCameraCoversTheOthers() {
        XCTAssertTrue(viewport(height: 400, focused: "top").shows("top", scrolledBy: 0))
        XCTAssertFalse(viewport(height: 400, focused: "top").shows("bottom", scrolledBy: 0))
    }

    func testAScrolledOutTileDoesNotShow() {
        let short = viewport(height: 210)
        XCTAssertFalse(short.shows("bottom", scrolledBy: 0))
        XCTAssertTrue(short.shows("bottom", scrolledBy: 150))
        XCTAssertFalse(short.shows("top", scrolledBy: 150))
    }
}
