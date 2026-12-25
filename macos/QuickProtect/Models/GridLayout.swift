import CoreGraphics
import Foundation

/// How a layout profile arranges its cameras.
enum GridMode: String, CaseIterable, Sendable {
    /// Every camera visible at once, as large as the panel allows.
    case fit
    /// One large camera, the others small beside or below it.
    case featured
    /// Each camera has its own size (S/M/L of the panel width); scrolls.
    case custom
}

/// Computes where each grid tile goes. Pure geometry — no views, settings or
/// screens — so every rule is unit-tested, and AppDelegate can ask "how big
/// would the grid be?" when it shapes the panel around it.
///
/// Tiles are placed by absolute frame, keyed by camera id. A tile that moves
/// to another row therefore stays the same view: its stream and display layer
/// survive a resize instead of being torn down with the row that held it.
struct GridLayout: Equatable {

    struct Item: Equatable {
        let id: String
        /// Width / height of the camera's picture.
        let aspect: CGFloat
        /// Columns out of `columnCount` in `.custom` mode.
        var span: Int = 2
    }

    /// Frame per camera id, in the coordinates of the scrolled content.
    private(set) var frames: [String: CGRect] = [:]
    /// Size of the scrolled content; taller than the viewport when it scrolls.
    private(set) var contentSize: CGSize = .zero
    /// The tiles' bounding size plus the outer margin: the smallest viewport
    /// that shows this same layout.
    private(set) var huggingSize: CGSize = .zero
    /// True when the tiles don't fit the viewport's height.
    private(set) var scrolls = false

    static let columnCount = 4
    static let spacing: CGFloat = 2
    /// Below this height a camera is no longer recognisable; Fit scrolls instead.
    static let minimumTileHeight: CGFloat = 90
    /// The small tiles next to a featured camera may be a little smaller.
    static let minimumStripTileHeight: CGFloat = 64

    init(items: [Item], mode: GridMode, featuredID: String? = nil, viewport: CGSize) {
        let area = CGSize(width: viewport.width - Self.spacing * 2, height: viewport.height - Self.spacing * 2)
        guard !items.isEmpty, area.width > 1, area.height > 1 else { return }
        let items = items.map { Item(id: $0.id, aspect: Self.sane($0.aspect), span: $0.span) }

        let block: Block
        switch mode {
        case .custom:
            block = Self.customBlock(items, width: area.width)
        case .fit:
            block = Self.fitBlock(items, in: area, minimumHeight: Self.minimumTileHeight)
        case .featured:
            if items.count == 1 {
                block = Self.fitBlock(items, in: area, minimumHeight: Self.minimumTileHeight)
            } else {
                block = Self.featuredBlock(items, featuredID: featuredID ?? items[0].id, in: area)
            }
        }

        scrolls = block.size.height > area.height + 0.5
        // Sized modes are centred in the panel; custom sizes start at the top.
        let slackY = mode == .custom ? 0 : max(0, (area.height - block.size.height) / 2)
        let slackX = max(0, (area.width - block.size.width) / 2)
        frames = block.frames.mapValues {
            $0.offsetBy(dx: Self.spacing + slackX, dy: Self.spacing + slackY)
        }
        contentSize = CGSize(width: viewport.width, height: max(viewport.height, block.size.height + Self.spacing * 2))
        huggingSize = CGSize(width: block.size.width + Self.spacing * 2, height: block.size.height + Self.spacing * 2)
    }

    /// A stream reporting nonsense dimensions must not break the whole grid.
    private static func sane(_ aspect: CGFloat) -> CGFloat {
        aspect.isFinite && aspect > 0 ? min(max(aspect, 0.25), 8) : 16.0 / 9.0
    }

    // MARK: - Blocks

    /// Tiles laid out from (0, 0), before centring.
    private struct Block {
        var frames: [String: CGRect] = [:]
        var size: CGSize = .zero

        mutating func add(_ other: Block, at origin: CGPoint) {
            for (id, rect) in other.frames { frames[id] = rect.offsetBy(dx: origin.x, dy: origin.y) }
            size.width = max(size.width, origin.x + other.size.width)
            size.height = max(size.height, origin.y + other.size.height)
        }
    }

    /// Fills rows in order with tiles of one height, breaking where the next
    /// tile would no longer fit `width`.
    private static func rows(_ items: [Item], height: CGFloat, width: CGFloat) -> [[Item]] {
        var rows: [[Item]] = []
        var row: [Item] = []
        var used: CGFloat = 0
        for item in items {
            let tile = item.aspect * height
            if !row.isEmpty, used + spacing + tile > width + 0.01 {
                rows.append(row)
                row = []
                used = 0
            }
            used += (row.isEmpty ? 0 : spacing) + tile
            row.append(item)
        }
        if !row.isEmpty { rows.append(row) }
        return rows
    }

    /// The same number of rows, but as narrow as possible: 2 + 2 rather than
    /// 3 + 1 when the height is what limits the tiles.
    private static func balancedRows(_ items: [Item], height: CGFloat, width: CGFloat) -> [[Item]] {
        let count = rows(items, height: height, width: width).count
        var narrow = (items.map(\.aspect).max() ?? 1) * height
        var wide = width
        if rows(items, height: height, width: narrow).count <= count { return rows(items, height: height, width: narrow) }
        while wide - narrow > 0.5 {
            let mid = (narrow + wide) / 2
            if rows(items, height: height, width: mid).count <= count { wide = mid } else { narrow = mid }
        }
        return rows(items, height: height, width: wide)
    }

    private static func stackHeight(rows: Int, tile: CGFloat) -> CGFloat {
        CGFloat(rows) * tile + CGFloat(rows - 1) * spacing
    }

    /// The largest tile height for which `accepts(rowCount, height)` holds.
    /// Growing the tiles only ever adds rows and height, so bisection finds it.
    private static func largestHeight(_ items: [Item], width: CGFloat, upTo limit: CGFloat,
                                      where accepts: (Int, CGFloat) -> Bool) -> CGFloat {
        let widest = items.map(\.aspect).max() ?? 1
        var low: CGFloat = 0
        var high = min(limit, width / widest)
        if accepts(rows(items, height: high, width: width).count, high) { return high }
        for _ in 0..<40 {
            let mid = (low + high) / 2
            if accepts(rows(items, height: mid, width: width).count, mid) { low = mid } else { high = mid }
        }
        return low
    }

    /// Every tile the same height, uncropped, as large as possible with all of
    /// them in `area`. With too many cameras for that, tiles stay at least
    /// `minimumHeight` tall and the block grows past the area (it scrolls).
    private static func fitBlock(_ items: [Item], in area: CGSize, minimumHeight: CGFloat) -> Block {
        var height = largestHeight(items, width: area.width, upTo: area.height) {
            stackHeight(rows: $0, tile: $1) <= area.height
        }
        if height < minimumHeight {
            let widest = items.map(\.aspect).max() ?? 1
            let floor = min(minimumHeight, area.width / widest)
            if floor > height {
                // Use the width those rows leave over.
                let rowCount = rows(items, height: floor, width: area.width).count
                height = max(floor, largestHeight(items, width: area.width, upTo: .greatestFiniteMagnitude) { count, _ in
                    count <= rowCount
                })
            }
        }
        return place(balancedRows(items, height: height, width: area.width), height: height)
    }

    /// Stacks rows of equal-height tiles, each row centred.
    private static func place(_ rows: [[Item]], height: CGFloat) -> Block {
        let widths = rows.map { row in
            row.reduce(0) { $0 + $1.aspect * height } + CGFloat(row.count - 1) * spacing
        }
        var block = Block()
        block.size = CGSize(width: widths.max() ?? 0, height: stackHeight(rows: rows.count, tile: height))
        for (index, row) in rows.enumerated() {
            var x = (block.size.width - widths[index]) / 2
            let y = CGFloat(index) * (height + spacing)
            for item in row {
                let width = item.aspect * height
                block.frames[item.id] = CGRect(x: x, y: y, width: width, height: height)
                x += width + spacing
            }
        }
        return block
    }

    /// One large tile with the others beside or below it, whichever split
    /// shows the most picture. The large tile gets at least half of the panel.
    private static func featuredBlock(_ items: [Item], featuredID: String, in area: CGSize) -> Block {
        let main = items.first { $0.id == featuredID } ?? items[0]
        let others = items.filter { $0.id != main.id }

        var best: (block: Block, score: CGFloat, beside: Bool, share: CGFloat)?
        func consider(beside: Bool, share: CGFloat) {
            guard let (block, score) = split(main, others, in: area, beside: beside, share: share),
                  score > (best?.score ?? 0) else { return }
            best = (block, score, beside, share)
        }
        for beside in [true, false] {
            for share in stride(from: CGFloat(0.92), through: 0.5, by: -0.02) { consider(beside: beside, share: share) }
        }
        // Then close in on the best split. A coarse step would leave bars, and
        // pick another split once the panel has been shaped to this one.
        for step in [CGFloat(0.004), 0.0008, 0.0002] {
            guard let (_, _, beside, share) = best else { break }
            for offset in -5...5 { consider(beside: beside, share: share + CGFloat(offset) * step) }
        }
        if let best { return best.block }

        // Too many cameras or too small a panel: the large tile on top, the
        // others scroll below it.
        let mainHeight = min(area.height * 0.6, area.width / main.aspect)
        let strip = fitBlock(others, in: CGSize(width: area.width, height: max(1, area.height - mainHeight - spacing)),
                             minimumHeight: minimumTileHeight)
        return join(main, CGSize(width: mainHeight * main.aspect, height: mainHeight), strip, beside: false)
    }

    /// One way to split the panel: `share` of its width (or height) for the
    /// large tile. Nil when the small tiles come out too small, or so large
    /// that nothing stands out.
    private static func split(_ main: Item, _ others: [Item], in area: CGSize,
                              beside: Bool, share: CGFloat) -> (block: Block, score: CGFloat)? {
        let mainHeight = beside ? min(area.height, area.width * share / main.aspect)
                                : min(area.height * share, area.width / main.aspect)
        let mainSize = CGSize(width: mainHeight * main.aspect, height: mainHeight)
        let rest = beside
            ? CGSize(width: area.width - mainSize.width - spacing, height: area.height)
            : CGSize(width: area.width, height: area.height - mainSize.height - spacing)
        guard rest.width > 1, rest.height > 1 else { return nil }
        let strip = fitBlock(others, in: rest, minimumHeight: 0)
        guard let tile = strip.frames.values.first?.height, tile >= minimumStripTileHeight,
              tile <= mainHeight * 0.75 else { return nil }
        let block = join(main, mainSize, strip, beside: beside)
        let mainArea = mainSize.width * mainSize.height
        let stripArea = strip.frames.values.reduce(0) { $0 + $1.width * $1.height }
        // Weighted towards the large tile: the point of this mode. A product,
        // not a sum: the large tile's last few percent must not cost the small
        // ones most of their size. `fill` counts against black bars.
        let fill = (mainArea + stripArea) / (block.size.width * block.size.height)
        // A panorama can cover more than a portrait "large" tile; last resort.
        let largestSmall = strip.frames.values.map { $0.width * $0.height }.max() ?? 0
        let standsOut: CGFloat = largestSmall < mainArea ? 1 : 0.1
        return (block, pow(mainArea, 0.7) * pow(stripArea, 0.3) * fill * standsOut)
    }

    /// Puts the strip next to the large tile, the two centred on each other.
    private static func join(_ main: Item, _ mainSize: CGSize, _ strip: Block, beside: Bool) -> Block {
        var block = Block()
        var big = Block()
        big.frames[main.id] = CGRect(origin: .zero, size: mainSize)
        big.size = mainSize
        if beside {
            let height = max(mainSize.height, strip.size.height)
            block.add(big, at: CGPoint(x: 0, y: (height - mainSize.height) / 2))
            block.add(strip, at: CGPoint(x: mainSize.width + spacing, y: (height - strip.size.height) / 2))
        } else {
            let width = max(mainSize.width, strip.size.width)
            block.add(big, at: CGPoint(x: (width - mainSize.width) / 2, y: 0))
            block.add(strip, at: CGPoint(x: (width - strip.size.width) / 2, y: mainSize.height + spacing))
        }
        return block
    }

    /// Widths are 1, 2 or 4 columns of the panel; heights follow each picture.
    /// Rows fill left to right and are centred, tiles centred within a row.
    private static func customBlock(_ items: [Item], width: CGFloat) -> Block {
        let column = (width - spacing * CGFloat(columnCount - 1)) / CGFloat(columnCount)
        func size(_ item: Item) -> CGSize {
            let span = CGFloat(min(max(item.span, 1), columnCount))
            let width = span * column + (span - 1) * spacing
            return CGSize(width: width, height: width / item.aspect)
        }

        var rows: [[Item]] = []
        var used = columnCount
        for item in items {
            if used + item.span > columnCount {
                rows.append([])
                used = 0
            }
            rows[rows.count - 1].append(item)
            used += item.span
        }

        var block = Block()
        var y: CGFloat = 0
        for row in rows {
            let sizes = row.map(size)
            let rowHeight = sizes.map(\.height).max() ?? 0
            let rowWidth = sizes.reduce(0) { $0 + $1.width } + CGFloat(row.count - 1) * spacing
            var x = (width - rowWidth) / 2
            for (item, size) in zip(row, sizes) {
                block.frames[item.id] = CGRect(x: x, y: y + (rowHeight - size.height) / 2,
                                               width: size.width, height: size.height)
                x += size.width + spacing
            }
            y += rowHeight + spacing
        }
        block.size = CGSize(width: width, height: max(0, y - spacing))
        return block
    }
}
