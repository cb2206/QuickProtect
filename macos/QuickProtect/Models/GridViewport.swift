import CoreGraphics

/// What the grid has on screen, reported by it so that AppDelegate can tell
/// whether a camera's tile is in view.
struct GridViewport: Equatable {
    /// Tile frames in the coordinates of the scrolled content; only the
    /// cameras the layout and the search let through.
    let frames: [String: CGRect]
    let size: CGSize
    /// The enlarged camera, which covers all others.
    let focusedCameraID: String?

    /// At least half of the camera's tile is in the visible part.
    func shows(_ id: String, scrolledBy offset: CGFloat) -> Bool {
        if let focusedCameraID { return focusedCameraID == id }
        guard let frame = frames[id], frame.width > 0, frame.height > 0 else { return false }
        let visible = frame.intersection(CGRect(x: 0, y: offset, width: size.width, height: size.height))
        return !visible.isNull && visible.width * visible.height >= frame.width * frame.height / 2
    }
}
