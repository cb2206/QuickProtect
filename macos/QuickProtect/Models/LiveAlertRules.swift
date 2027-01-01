import Foundation

/// The screen corner where the live windows of alerts stack up.
enum AlertCorner: String, CaseIterable {
    case topLeft, topRight, bottomLeft, bottomRight

    var displayName: String {
        switch self {
        case .topLeft:     return String(localized: "Top left")
        case .topRight:    return String(localized: "Top right")
        case .bottomLeft:  return String(localized: "Bottom left")
        case .bottomRight: return String(localized: "Bottom right")
        }
    }

    var isLeft: Bool { self == .topLeft || self == .bottomLeft }
    var isTop: Bool { self == .topLeft || self == .topRight }

    static let margin: CGFloat = 16
    static let gap: CGFloat = 10

    /// Frames for windows of these sizes within `area` (screen coordinates),
    /// the first one in the corner and the others following along the edge. A
    /// window that no longer fits starts a new column further in; where there is
    /// no room for that either, windows overlap rather than leave the screen.
    func frames(for sizes: [CGSize], in area: CGRect) -> [CGRect] {
        var frames: [CGRect] = []
        var along = Self.margin, inward = Self.margin, columnWidth: CGFloat = 0
        for size in sizes {
            if along > Self.margin, along + size.height + Self.margin > area.height {
                inward += columnWidth + Self.gap
                along = Self.margin
                columnWidth = 0
            }
            let x = isLeft ? min(area.minX + inward, area.maxX - size.width)
                           : max(area.maxX - inward - size.width, area.minX)
            let y = isTop ? area.maxY - along - size.height : area.minY + along
            frames.append(CGRect(origin: CGPoint(x: x, y: y), size: size))
            along += size.height + Self.gap
            columnWidth = max(columnWidth, size.width)
        }
        return frames
    }
}

/// How long an alert's live window stays: while something is going on, and a
/// little longer. Time is passed in, so the rules are tested without waiting.
struct LiveAlertTiming {
    /// At least, so there is time to look up and for the video to start.
    static let minimum: TimeInterval = 20
    /// After the end of the detection.
    static let tail: TimeInterval = 10
    /// A detection whose end never arrives counts as over.
    static let silence: TimeInterval = 120
    /// After the latest detection began; somebody working in the garden all
    /// day is no longer news.
    static let maximum: TimeInterval = 300
    /// How much longer the pointer over a window can hold it open. Not for
    /// good: the pointer may just have been left in that corner.
    static let pointerHold: TimeInterval = 600

    /// Detections still going on, and when they were last heard of.
    private var ongoing: [String: Date] = [:]
    private var earliestClose = Date.distantPast
    private var latestStart = Date.distantPast

    /// - Parameter isMoment: nothing follows that would say it is over (a ring).
    mutating func begin(_ eventID: String, isMoment: Bool = false, now: Date) {
        if !isMoment { ongoing[eventID] = now }
        latestStart = now
        earliestClose = max(earliestClose, now.addingTimeInterval(Self.minimum))
    }

    /// A message about an event; ignored unless the window is about it.
    mutating func hear(_ eventID: String, isOver: Bool, now: Date) {
        guard ongoing[eventID] != nil else { return }
        if isOver {
            ongoing[eventID] = nil
            earliestClose = max(earliestClose, now.addingTimeInterval(Self.tail))
        } else {
            ongoing[eventID] = now
        }
    }

    var closesAt: Date {
        let going = ongoing.values.max()?.addingTimeInterval(Self.silence) ?? .distantPast
        return max(earliestClose, min(going, latestStart.addingTimeInterval(Self.maximum)))
    }
}
