import XCTest

final class GridLayoutTests: XCTestCase {

    private let wide: CGFloat = 16.0 / 9.0
    private let gap = GridLayout.spacing

    private func items(_ count: Int, aspect: CGFloat = 16.0 / 9.0, span: Int = 2) -> [GridLayout.Item] {
        (0..<count).map { GridLayout.Item(id: "c\($0)", aspect: aspect, span: span) }
    }

    private func assertSound(_ layout: GridLayout, count: Int, viewport: CGSize,
                             file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertEqual(layout.frames.count, count, file: file, line: line)
        let frames = Array(layout.frames.values)
        for (i, a) in frames.enumerated() {
            XCTAssertGreaterThanOrEqual(a.minX, 0, file: file, line: line)
            XCTAssertGreaterThanOrEqual(a.minY, 0, file: file, line: line)
            XCTAssertLessThanOrEqual(a.maxX, viewport.width + 0.5, file: file, line: line)
            XCTAssertLessThanOrEqual(a.maxY, layout.contentSize.height + 0.5, file: file, line: line)
            for b in frames[(i + 1)...] {
                let overlap = a.insetBy(dx: 0.1, dy: 0.1).intersects(b.insetBy(dx: 0.1, dy: 0.1))
                XCTAssertFalse(overlap, "\(a) overlaps \(b)", file: file, line: line)
            }
        }
    }

    // MARK: - Fit

    /// The reported case: four cameras on a full 1920×1080 screen.
    func testFourCamerasFillAFullHDScreenAsTwoByTwo() throws {
        let screen = CGSize(width: 1920, height: 1080)
        let layout = GridLayout(items: items(4), mode: .fit, viewport: screen)
        assertSound(layout, count: 4, viewport: screen)
        XCTAssertFalse(layout.scrolls)
        let first = try XCTUnwrap(layout.frames["c0"])
        XCTAssertEqual(first.width, 955, accuracy: 4)
        XCTAssertEqual(first.height, 537, accuracy: 2)
        let last = try XCTUnwrap(layout.frames["c3"])
        XCTAssertGreaterThan(last.minX, first.maxX)
        XCTAssertGreaterThan(last.minY, first.maxY)
    }

    func testFitNeverScrollsWhileTilesAreLargeEnough() {
        for count in 1...16 {
            for size in [CGSize(width: 1861, height: 979), CGSize(width: 900, height: 492),
                         CGSize(width: 3440, height: 1340), CGSize(width: 700, height: 1000)] {
                let layout = GridLayout(items: items(count), mode: .fit, viewport: size)
                assertSound(layout, count: count, viewport: size)
                XCTAssertFalse(layout.scrolls, "\(count) cameras in \(size)")
            }
        }
    }

    /// In a wide panel the height limits the tiles; 3 + 1 would be no larger.
    func testRowsAreBalanced() throws {
        let layout = GridLayout(items: items(4), mode: .fit, viewport: CGSize(width: 1700, height: 625))
        let a = try XCTUnwrap(layout.frames["c0"]), c = try XCTUnwrap(layout.frames["c2"])
        XCTAssertEqual(a.minX, c.minX, accuracy: 0.01)
        XCTAssertGreaterThan(c.minY, a.maxY)
    }

    /// No arrangement in equal columns may beat the one Fit picks.
    func testFitIsAsLargeAsTheBestColumnCount() throws {
        for count in 1...12 {
            for size in [CGSize(width: 1861, height: 979), CGSize(width: 3440, height: 1340), CGSize(width: 640, height: 900)] {
                let best = (1...count).map { columns -> CGFloat in
                    let rows = CGFloat((count + columns - 1) / columns)
                    let byWidth = (size.width - 2 * gap - CGFloat(columns - 1) * gap) / CGFloat(columns) / wide
                    let byHeight = (size.height - 2 * gap - (rows - 1) * gap) / rows
                    return min(byWidth, byHeight)
                }.max()
                let layout = GridLayout(items: items(count), mode: .fit, viewport: size)
                let height = try XCTUnwrap(layout.frames["c0"]?.height)
                XCTAssertEqual(height, try XCTUnwrap(best), accuracy: 0.5, "\(count) cameras in \(size)")
            }
        }
    }

    func testFitKeepsEachCamerasShape() throws {
        let mixed = [GridLayout.Item(id: "door", aspect: 0.75), GridLayout.Item(id: "pano", aspect: 3.55),
                     GridLayout.Item(id: "a", aspect: wide), GridLayout.Item(id: "b", aspect: wide)]
        let size = CGSize(width: 1400, height: 800)
        let layout = GridLayout(items: mixed, mode: .fit, viewport: size)
        assertSound(layout, count: 4, viewport: size)
        for item in mixed {
            let frame = try XCTUnwrap(layout.frames[item.id])
            XCTAssertEqual(frame.width / frame.height, item.aspect, accuracy: 0.01)
        }
    }

    func testFitScrollsRatherThanShowUnrecognisableTiles() {
        let size = CGSize(width: 600, height: 300)
        let layout = GridLayout(items: items(40), mode: .fit, viewport: size)
        assertSound(layout, count: 40, viewport: size)
        XCTAssertTrue(layout.scrolls)
        for frame in layout.frames.values {
            XCTAssertGreaterThanOrEqual(frame.height, GridLayout.minimumTileHeight)
        }
    }

    // MARK: - Hugging size (panel follows the grid)

    /// Shaping the panel to the hugging size must show the very same tiles,
    /// otherwise the panel would shrink again on every update.
    func testHuggingSizeIsStable() throws {
        for mode in [GridMode.fit, .featured] {
            for count in 1...9 {
                let first = GridLayout(items: items(count), mode: mode, viewport: CGSize(width: 1500, height: 700))
                let hug = CGSize(width: first.huggingSize.width.rounded(.up), height: first.huggingSize.height.rounded(.up))
                let second = GridLayout(items: items(count), mode: mode, viewport: hug)
                XCTAssertEqual(second.huggingSize.width, first.huggingSize.width, accuracy: 3, "\(mode) \(count)")
                XCTAssertEqual(second.huggingSize.height, first.huggingSize.height, accuracy: 3, "\(mode) \(count)")
            }
        }
    }

    // MARK: - Featured

    func testFeaturedGivesTheChosenCameraTheMostSpace() throws {
        for count in 2...10 {
            let size = CGSize(width: 1861, height: 979)
            let layout = GridLayout(items: items(count), mode: .featured, featuredID: "c1", viewport: size)
            assertSound(layout, count: count, viewport: size)
            XCTAssertFalse(layout.scrolls)
            let main = try XCTUnwrap(layout.frames["c1"])
            for (id, frame) in layout.frames where id != "c1" {
                XCTAssertGreaterThan(main.height, frame.height * 1.3, "\(count) cameras")
            }
        }
    }

    /// The small tiles line up with the large one instead of floating beside
    /// it as thumbnails between black bars.
    func testFeaturedKeepsTheSmallTilesUseful() throws {
        for size in [CGSize(width: 846, height: 478), CGSize(width: 1920, height: 1080), CGSize(width: 1100, height: 900)] {
            for count in 3...6 {
                let layout = GridLayout(items: items(count), mode: .featured, featuredID: "c1", viewport: size)
                let pictures = layout.frames.values.reduce(0) { $0 + $1.width * $1.height }
                let block = layout.huggingSize.width * layout.huggingSize.height
                XCTAssertGreaterThan(pictures / block, 0.9, "\(count) cameras in \(size)")
                let main = try XCTUnwrap(layout.frames["c1"]), small = try XCTUnwrap(layout.frames["c0"])
                XCTAssertGreaterThan(small.height, main.height * 0.15, "\(count) cameras in \(size)")
            }
        }
    }

    func testAPortraitFeaturedCameraStillCoversTheMost() throws {
        let mixed = [GridLayout.Item(id: "door", aspect: 0.75), GridLayout.Item(id: "pano", aspect: 3.55),
                     GridLayout.Item(id: "a", aspect: wide)]
        for size in [CGSize(width: 900, height: 500), CGSize(width: 1200, height: 900), CGSize(width: 1920, height: 1080)] {
            let layout = GridLayout(items: mixed, mode: .featured, featuredID: "door", viewport: size)
            assertSound(layout, count: 3, viewport: size)
            let largest = layout.frames.max { $0.value.width * $0.value.height < $1.value.width * $1.value.height }
            XCTAssertEqual(largest?.key, "door", "\(size)")
        }
    }

    /// Laid out on every step of a live resize, so it has to stay cheap.
    /// Measured in processor time of this thread: on a busy machine, elapsed
    /// time mostly counts the other processes. The best of three sweeps,
    /// because a slow layout is slow in each of them and a hiccup is not.
    func testLayoutIsFastEnoughForLiveResize() throws {
        let many = items(24)
        let sweeps = (0..<3).map { _ in
            let start = clock_gettime_nsec_np(CLOCK_THREAD_CPUTIME_ID)
            for width in 0..<20 {
                _ = GridLayout(items: many, mode: .featured, viewport: CGSize(width: 900 + width * 40, height: 900))
            }
            return Double(clock_gettime_nsec_np(CLOCK_THREAD_CPUTIME_ID) - start) / 1_000_000_000
        }
        let best = try XCTUnwrap(sweeps.min())
        XCTAssertGreaterThan(best, 0, "the clock must be running")
        XCTAssertLessThan(best / 20, 0.05)
    }

    func testFeaturedFallsBackToTheFirstCameraWhenItsChoiceIsGone() throws {
        let layout = GridLayout(items: items(3), mode: .featured, featuredID: "gone", viewport: CGSize(width: 1200, height: 700))
        let tallest = layout.frames.max { $0.value.height < $1.value.height }
        XCTAssertEqual(tallest?.key, "c0")
    }

    func testFeaturedInATinyPanelScrollsButShowsEveryCamera() {
        let size = CGSize(width: 400, height: 230)
        let layout = GridLayout(items: items(20), mode: .featured, featuredID: "c0", viewport: size)
        assertSound(layout, count: 20, viewport: size)
        XCTAssertTrue(layout.scrolls)
    }

    // MARK: - Custom sizes

    func testCustomSizesAreFractionsOfTheWidth() throws {
        let mixed = [GridLayout.Item(id: "l", aspect: wide, span: 4), GridLayout.Item(id: "s", aspect: wide, span: 1),
                     GridLayout.Item(id: "m", aspect: wide, span: 2)]
        // 4 columns of 100 plus 3 gaps, plus the outer margin.
        let width = 400 + 3 * gap + 2 * gap
        let layout = GridLayout(items: mixed, mode: .custom, viewport: CGSize(width: width, height: 300))
        XCTAssertEqual(try XCTUnwrap(layout.frames["s"]).width, 100, accuracy: 0.01)
        XCTAssertEqual(try XCTUnwrap(layout.frames["m"]).width, 200 + gap, accuracy: 0.01)
        XCTAssertEqual(try XCTUnwrap(layout.frames["l"]).width, 400 + 3 * gap, accuracy: 0.01)
        XCTAssertEqual(try XCTUnwrap(layout.frames["l"]).minY, gap, accuracy: 0.01)
        XCTAssertTrue(layout.scrolls)
    }

    func testCustomRowsBreakWhenTheColumnsAreUsedUp() throws {
        let layout = GridLayout(items: items(3), mode: .custom, viewport: CGSize(width: 800, height: 1000))
        let a = try XCTUnwrap(layout.frames["c0"]), b = try XCTUnwrap(layout.frames["c1"]), c = try XCTUnwrap(layout.frames["c2"])
        XCTAssertEqual(a.minY, b.minY, accuracy: 0.01)
        XCTAssertGreaterThan(c.minY, a.maxY)
        XCTAssertEqual(c.midX, 400, accuracy: 0.5)
    }

    // MARK: - Degenerate input

    func testEmptyAndZeroSizedGridsProduceNothing() {
        XCTAssertTrue(GridLayout(items: [], mode: .fit, viewport: CGSize(width: 500, height: 500)).frames.isEmpty)
        XCTAssertTrue(GridLayout(items: items(3), mode: .fit, viewport: .zero).frames.isEmpty)
    }

    func testNonsenseAspectIsTreatedAsWide() throws {
        let layout = GridLayout(items: [GridLayout.Item(id: "x", aspect: .nan)], mode: .fit,
                                viewport: CGSize(width: 500, height: 500))
        let frame = try XCTUnwrap(layout.frames["x"])
        XCTAssertEqual(frame.width / frame.height, wide, accuracy: 0.01)
    }

    // MARK: - Pan clamping (focused zoom)

    private func panMax(cellSize: CGFloat, zoomScale: CGFloat) -> CGFloat {
        cellSize * (zoomScale - 1) / 2
    }

    func testPanClampAtZoom1() { XCTAssertEqual(panMax(cellSize: 400, zoomScale: 1.0), 0) }
    func testPanClampAtZoom2() { XCTAssertEqual(panMax(cellSize: 400, zoomScale: 2.0), 200) }
    func testPanClampAtZoom4() { XCTAssertEqual(panMax(cellSize: 300, zoomScale: 4.0), 450) }

    func testPanClampSymmetric() {
        let maxPan = panMax(cellSize: 200, zoomScale: 3.0)
        XCTAssertEqual(max(-maxPan, min(maxPan, -999)), -maxPan)
        XCTAssertEqual(max(-maxPan, min(maxPan, 999)), maxPan)
    }

    func testPanWithinRange() {
        let maxPan = panMax(cellSize: 200, zoomScale: 3.0)
        XCTAssertEqual(max(-maxPan, min(maxPan, 50)), 50)
    }
}

final class GridQualityTests: XCTestCase {

    private func frames(_ count: Int, _ size: CGSize) -> [String: CGRect] {
        Dictionary(uniqueKeysWithValues: (0..<count).map { ("c\($0)", CGRect(origin: .zero, size: size)) })
    }

    func testTierFollowsPixelsNotPoints() {
        let tile = CGSize(width: 480, height: 270)
        XCTAssertEqual(GridQuality.resolve(frames: frames(1, tile), scale: 1, current: [:])["c0"], .low)
        XCTAssertEqual(GridQuality.resolve(frames: frames(1, tile), scale: 2, current: [:])["c0"], .medium)
    }

    /// Four cameras filling a 1080p screen must not play the 360-line stream.
    func testFittedTwoByTwoOnFullHDGetsMedium() {
        let result = GridQuality.resolve(frames: frames(4, CGSize(width: 957, height: 538)), scale: 1, current: [:])
        XCTAssertEqual(Set(result.values), [.medium])
    }

    func testHysteresisKeepsATileFromFlapping() {
        XCTAssertEqual(GridQuality.tier(forHeight: 470, current: .low), .low)
        XCTAssertEqual(GridQuality.tier(forHeight: 470, current: .medium), .medium)
        XCTAssertEqual(GridQuality.tier(forHeight: 400, current: .medium), .low)
        XCTAssertEqual(GridQuality.tier(forHeight: 1000, current: .high), .high)
        XCTAssertEqual(GridQuality.tier(forHeight: 1000, current: .medium), .medium)
    }

    func testHighIsLimitedToAFewTiles() {
        let large = CGSize(width: 2560, height: 1440)
        XCTAssertEqual(Set(GridQuality.resolve(frames: frames(2, large), scale: 1, current: [:]).values), [.high])
        XCTAssertEqual(Set(GridQuality.resolve(frames: frames(4, large), scale: 1, current: [:]).values), [.medium])
    }

    func testShapeDoesNotMatterOnlyPixels() {
        let portrait = GridQuality.equivalentHeight(CGSize(width: 270, height: 480), scale: 1)
        let landscape = GridQuality.equivalentHeight(CGSize(width: 480, height: 270), scale: 1)
        XCTAssertEqual(portrait, landscape, accuracy: 0.001)
        XCTAssertEqual(landscape, 270, accuracy: 0.001)
    }

    @MainActor
    func testBoardRemembersTheCurrentTier() {
        let board = GridQualityBoard()
        XCTAssertEqual(board.quality(for: "c0"), .low)
        board.update(frames: frames(1, CGSize(width: 900, height: 506)), scale: 1)
        XCTAssertEqual(board.quality(for: "c0"), .medium)
        board.update(frames: frames(1, CGSize(width: 800, height: 450)), scale: 1)
        XCTAssertEqual(board.quality(for: "c0"), .medium)
    }
}
