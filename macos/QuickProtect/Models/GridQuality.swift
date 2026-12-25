import CoreGraphics

/// Picks the stream quality `.auto` cameras use in the grid from how many
/// screen pixels each tile covers. The controller's tiers are roughly 360 lines
/// (low), 720 (medium) and the sensor's native resolution (high).
///
/// Every change costs the controller a new session, so a tile must clearly
/// outgrow or undercut its tier before it switches.
enum GridQuality {
    /// Tile height (16:9 equivalent, in pixels) above which a tier looks soft…
    static let lowUpTo: CGFloat = 480
    static let mediumUpTo: CGFloat = 1100
    /// …and how far below that a tile must shrink before it steps back down.
    static let hysteresis: CGFloat = 0.85
    /// Native streams are 4K and up; decoding many at once isn't worth it.
    static let maximumHighTiles = 2

    /// Height of a 16:9 tile with the same number of pixels, so a portrait
    /// doorbell and a panorama are judged by the detail they can show.
    static func equivalentHeight(_ size: CGSize, scale: CGFloat) -> CGFloat {
        (max(0, size.width) * max(0, size.height) * 9 / 16).squareRoot() * scale
    }

    static func tier(forHeight height: CGFloat, current: StreamQuality?) -> StreamQuality {
        let rank = current?.rank ?? 0
        if height > mediumUpTo * (rank >= StreamQuality.high.rank ? hysteresis : 1) { return .high }
        if height > lowUpTo * (rank >= StreamQuality.medium.rank ? hysteresis : 1) { return .medium }
        return .low
    }

    /// Qualities for a whole grid. When more tiles than `maximumHighTiles`
    /// would qualify for high, all of them stay at medium rather than two
    /// arbitrary ones looking sharper than their neighbours.
    static func resolve(frames: [String: CGRect], scale: CGFloat,
                        current: [String: StreamQuality]) -> [String: StreamQuality] {
        var result = frames.reduce(into: [String: StreamQuality]()) { result, tile in
            result[tile.key] = tier(forHeight: equivalentHeight(tile.value.size, scale: scale),
                                    current: current[tile.key])
        }
        if result.values.filter({ $0 == .high }).count > maximumHighTiles {
            result = result.mapValues { $0 == .high ? .medium : $0 }
        }
        return result
    }
}

/// The grid's current per-tile qualities. A reference shared with the cells:
/// their stream tasks and delayed switches capture the view struct by value,
/// so a plain property would leave them deciding from an outdated tile size.
@MainActor
final class GridQualityBoard {
    private(set) var qualities: [String: StreamQuality] = [:]

    func quality(for cameraId: String) -> StreamQuality { qualities[cameraId] ?? .low }

    func update(frames: [String: CGRect], scale: CGFloat) {
        qualities = GridQuality.resolve(frames: frames, scale: scale, current: qualities)
    }
}
