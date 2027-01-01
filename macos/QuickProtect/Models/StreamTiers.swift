/// Bookkeeping for one tile's substream while its quality changes: what plays,
/// what is being switched to, and which server-side allocations nobody needs
/// any more. Switches overlap (the panel grows, then the tile is clicked), and
/// the allocations are shared per camera and quality, so only the newest
/// switch may decide where the tile is heading.
struct StreamTiers {
    /// The quality on screen, or being connected to while there is no picture.
    private(set) var playing: StreamQuality?
    /// The quality the newest switch is heading for.
    private(set) var pending: StreamQuality?
    private var newest = 0
    /// What the controller served for a quality this camera doesn't have.
    private var fallbacks: [StreamQuality: StreamQuality] = [:]

    /// Where the tile is or will be.
    var current: StreamQuality? { pending ?? playing }

    /// Whether showing `desired` takes a switch. A camera without that quality
    /// already plays the best substitute; asking again would never end.
    func needsSwitch(to desired: StreamQuality) -> Bool {
        let target = fallbacks[desired] ?? desired
        return target != current
    }

    /// Whether `desired` is on screen already, whatever is being switched to.
    func isPlaying(_ desired: StreamQuality) -> Bool { (fallbacks[desired] ?? desired) == playing }

    /// Drops the switch in flight: the old quality is wanted after all.
    mutating func cancelSwitch() {
        newest += 1
        pending = nil
    }

    /// Whether an ended switch leaves the tile somewhere nobody chose: it
    /// landed although it had been superseded, and no newer one follows.
    func isStray(_ id: Int, adopted: StreamQuality?) -> Bool {
        adopted != nil && id != newest && pending == nil
    }

    /// A fresh connection, not a handover.
    mutating func connect(to quality: StreamQuality) {
        newest += 1
        playing = quality
        pending = nil
    }

    /// The controller answered `connect` with `served`.
    mutating func connected(requested: StreamQuality, served: StreamQuality) {
        noteFallback(requested: requested, served: served)
        playing = served
    }

    /// The stream ended. Returns the quality whose allocation it held. A switch
    /// under way is superseded and gives its own allocation back.
    mutating func stop() -> StreamQuality? {
        newest += 1
        let held = playing
        playing = nil
        pending = nil
        return held
    }

    /// Starts a switch; the result identifies it in the calls below.
    mutating func beginSwitch(to desired: StreamQuality) -> Int {
        newest += 1
        pending = desired
        return newest
    }

    /// The controller allocated `served`. False when there is nothing to hand
    /// over: the switch was superseded, or this quality is already playing.
    mutating func allocated(_ id: Int, requested: StreamQuality, served: StreamQuality) -> Bool {
        noteFallback(requested: requested, served: served)
        guard id == newest else { return false }
        pending = served == playing ? nil : served
        return pending != nil
    }

    /// Ends a switch. `adopted` is the quality now on screen because of it, or
    /// nil if the old picture stayed. Returns the quality that was replaced.
    mutating func finishSwitch(_ id: Int, adopted: StreamQuality?) -> StreamQuality? {
        if id == newest { pending = nil }
        guard let adopted else { return nil }
        let replaced = playing
        playing = adopted
        return replaced
    }

    /// Whether the allocation for `quality` must stay.
    func uses(_ quality: StreamQuality) -> Bool { quality == playing || quality == pending }

    func isNewest(_ id: Int) -> Bool { id == newest }

    private mutating func noteFallback(requested: StreamQuality, served: StreamQuality) {
        fallbacks[requested] = served == requested ? nil : served
    }
}
