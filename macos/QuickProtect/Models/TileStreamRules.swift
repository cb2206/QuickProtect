import Foundation

/// What a stream attempt of a grid tile comes from.
enum StreamTrigger {
    /// The tile appeared or its stream has to change.
    case view
    /// The Reconnect button.
    case user
    /// The backoff after a failure.
    case retry
}

/// When a grid tile asks the controller for a stream, waits, or tries again,
/// for its main lens and for the package lens. `CameraCell` carries the answers
/// out. Pure value type, as the view itself isn't under test.
struct TileStreamRules {
    var isPanelOpen = true
    /// See `ProtectHub.streamHold`: the Mac slept, or an address is being edited.
    var isHeld = false
    /// As last listed by the controller. The list is only as new as the last
    /// time it was fetched, so a camera it calls offline may be back.
    var isOnline = true
    /// The main lens has a picture, which proves that the camera is there,
    /// whatever the list says.
    var mainLensPlays = false

    /// Whether anything may be asked for, now or later.
    private var mayAsk: Bool { isPanelOpen && !isHeld }

    // MARK: - Main lens

    enum Start: Equatable {
        /// The picture is there.
        case keepPlaying
        /// A request is under way and reports for itself.
        case alreadyAsking
        /// Nothing until the panel opens or the hold ends.
        case wait
        /// Listed as offline: a turn on the backoff instead of a request now.
        case takeTurn
        /// `quietly` leaves the failure on screen: no spinner every minute on a
        /// camera that stays away.
        case ask(quietly: Bool)
    }

    func start(_ trigger: StreamTrigger, force: Bool, isAsking: Bool) -> Start {
        if mainLensPlays, !force { return .keepPlaying }
        if isAsking { return .alreadyAsking }
        guard mayAsk else { return .wait }
        // A user who asks gets a real attempt, whatever the list says.
        if !isOnline, trigger == .view { return .takeTurn }
        return .ask(quietly: !isOnline && trigger == .retry)
    }

    enum Failure: Equatable {
        /// A newer attempt is under way and reports for itself.
        case ignore
        /// Ended on purpose meanwhile; the end of the hold starts it again.
        case wait
        /// Shown, and tried again if `retries`.
        case show(retries: Bool)
    }

    /// The stream ended, or its request failed. A switch to another quality
    /// under way has nothing to hand over any more, so it doesn't count as a
    /// newer attempt.
    func failure(isAsking: Bool, isSwitching: Bool) -> Failure {
        if isAsking, !isSwitching { return .ignore }
        if isHeld { return .wait }
        return .show(retries: isPanelOpen)
    }

    // MARK: - Package lens

    /// Without `force` a lens that failed waits for its turn: this is asked on
    /// every focus change, which must not turn into a request each.
    func startsPackageLens(force: Bool, isWanted: Bool, hasFrame: Bool, isAsking: Bool,
                           hasTurn: Bool) -> Bool {
        guard isWanted, !isAsking, mayAsk, isOnline || mainLensPlays else { return false }
        return force || !(hasFrame || hasTurn)
    }

    func retriesPackageLens(isWanted: Bool) -> Bool { isWanted && mayAsk }

    // MARK: - Taking turns

    /// Extra wait of the tile at `position` in the grid. Tiles usually fail
    /// together; spread out, they stay under the controller's 10 requests a
    /// second. The package lens goes half a turn after the main lens, which
    /// usually failed with it.
    static func retryStagger(position: Int, isPackageLens: Bool = false) -> TimeInterval {
        0.15 * Double(position) + (isPackageLens ? 0.075 : 0)
    }
}
