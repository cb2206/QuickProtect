import AppKit

/// Pure placement rules for the camera panel, kept out of `AppDelegate` so
/// they are unit-testable.
enum PanelPlacement {
    /// The panel's window level. As a popover it sits at `.popUpMenu`, like the
    /// status-item menus it stands in for. Kept open it is a long-lived window,
    /// so it floats above ordinary windows but no longer above other apps'
    /// menus, or is an ordinary window itself with "Always on top" off. Pinned
    /// camera windows sit above all of these (`.popUpMenu + 1`).
    static func level(keepOpen: Bool, alwaysOnTop: Bool) -> NSWindow.Level {
        guard keepOpen else { return .popUpMenu }
        return alwaysOnTop ? .floating : .normal
    }

    /// A saved origin that still makes sense: the screen holding the panel's
    /// center, with the panel pulled fully onto that screen's visible frame (a
    /// display may have shrunk or moved since). Nil when the center lands on no
    /// screen at all; that display is gone and the caller anchors the panel to
    /// the status item instead. Mirrors `MainWindow.RestorablePosition` (.NET).
    static func restoredOrigin(saved: NSPoint, size: NSSize, visibleFrames: [NSRect]) -> NSPoint? {
        let center = NSPoint(x: saved.x + size.width / 2, y: saved.y + size.height / 2)
        guard let frame = visibleFrames.first(where: { $0.contains(center) }) else { return nil }
        return NSPoint(
            x: min(max(saved.x, frame.minX), max(frame.minX, frame.maxX - size.width)),
            y: min(max(saved.y, frame.minY), max(frame.minY, frame.maxY - size.height))
        )
    }

    /// Repeats `shape` until it stops changing the size. In the smaller panel
    /// another arrangement can be the best one, which would leave bars again.
    static func settledSize(_ requested: CGSize, shape: (CGSize) -> CGSize) -> CGSize {
        var size = requested
        for _ in 0..<4 {
            let next = shape(size)
            let settled = abs(next.width - size.width) < 2 && abs(next.height - size.height) < 2
            size = next
            if settled { break }
        }
        return size
    }

    /// The panel size that shows `layout` without empty bars. `layout` was
    /// computed for `requested`, the size the user gave the panel; the result
    /// never exceeds that and never drops below `minimum`. A grid that scrolls
    /// or is empty has no shape of its own.
    static func shapedSize(requested: NSSize, chromeHeight: CGFloat, layout: GridLayout, minimum: NSSize) -> NSSize {
        guard !layout.frames.isEmpty, !layout.scrolls else { return requested }
        return NSSize(
            width: min(requested.width, max(minimum.width, layout.huggingSize.width.rounded(.up))),
            height: min(requested.height, max(minimum.height, (layout.huggingSize.height + chromeHeight).rounded(.up)))
        )
    }

    /// The frame for a panel changing to `size` in place: the top-left corner
    /// stays, unless that would push it off `visibleFrame`.
    static func resizedFrame(_ frame: NSRect, to size: NSSize, visibleFrame: NSRect) -> NSRect {
        let x = max(visibleFrame.minX, min(frame.minX, visibleFrame.maxX - size.width))
        let y = min(max(frame.maxY - size.height, visibleFrame.minY), max(visibleFrame.minY, visibleFrame.maxY - size.height))
        return NSRect(origin: NSPoint(x: x, y: y), size: size)
    }
}
