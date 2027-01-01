import XCTest

final class TileStreamRulesTests: XCTestCase {
    private typealias Rules = TileStreamRules

    private func start(_ rules: Rules, _ trigger: StreamTrigger, force: Bool = false,
                       isAsking: Bool = false) -> Rules.Start {
        rules.start(trigger, force: force, isAsking: isAsking)
    }

    private func startsPackageLens(_ rules: Rules, force: Bool = false, isWanted: Bool = true, hasFrame: Bool = false,
                                   isAsking: Bool = false, hasTurn: Bool = false) -> Bool {
        rules.startsPackageLens(force: force, isWanted: isWanted, hasFrame: hasFrame,
                                isAsking: isAsking, hasTurn: hasTurn)
    }

    // MARK: - Main lens

    func testAnOnlineCameraIsAskedForWhateverTheTrigger() {
        for trigger in [StreamTrigger.view, .user, .retry] {
            XCTAssertEqual(start(Rules(), trigger), .ask(quietly: false))
        }
    }

    func testAPlayingStreamIsReplacedOnlyByForce() {
        XCTAssertEqual(start(Rules(mainLensPlays: true), .view), .keepPlaying)
        XCTAssertEqual(start(Rules(mainLensPlays: true), .view, force: true), .ask(quietly: false))
    }

    func testThereIsNoSecondRequestWhileOneIsUnderWay() {
        XCTAssertEqual(start(Rules(), .view, isAsking: true), .alreadyAsking)
        XCTAssertEqual(start(Rules(), .user, force: true, isAsking: true), .alreadyAsking)
    }

    func testNothingIsAskedForWhileThePanelIsClosedOrTheStreamsAreHeld() {
        for rules in [Rules(isPanelOpen: false), Rules(isHeld: true), Rules(isHeld: true, isOnline: false)] {
            for trigger in [StreamTrigger.view, .user, .retry] {
                XCTAssertEqual(start(rules, trigger, force: true), .wait)
            }
        }
    }

    /// What is on screen or under way outranks a closed panel and a hold, which
    /// end streams in their own time.
    func testAClosedPanelOrAHoldDoesNotContradictWhatIsThere() {
        for rules in [Rules(isPanelOpen: false), Rules(isHeld: true)] {
            var playing = rules
            playing.mainLensPlays = true
            XCTAssertEqual(start(playing, .view), .keepPlaying)
            XCTAssertEqual(start(playing, .view, isAsking: true), .keepPlaying)
            XCTAssertEqual(start(rules, .view, isAsking: true), .alreadyAsking)
        }
    }

    /// The list may be old, so it only decides how eagerly the app asks.
    func testACameraListedAsOfflineTakesTurnsUnlessTheUserAsks() {
        let rules = Rules(isOnline: false)
        XCTAssertEqual(start(rules, .view), .takeTurn)
        XCTAssertEqual(start(rules, .view, force: true), .takeTurn)
        XCTAssertEqual(start(rules, .retry, force: true), .ask(quietly: true))
        XCTAssertEqual(start(rules, .user, force: true), .ask(quietly: false))
    }

    func testAFailureIsShownAndTriedAgainOnlyWhileThePanelIsOpen() {
        XCTAssertEqual(Rules().failure(isAsking: false, isSwitching: false), .show(retries: true))
        XCTAssertEqual(Rules(isOnline: false).failure(isAsking: false, isSwitching: false), .show(retries: true))
        XCTAssertEqual(Rules(isPanelOpen: false).failure(isAsking: false, isSwitching: false), .show(retries: false))
    }

    func testAFailureDuringANewerAttemptIsIgnored() {
        XCTAssertEqual(Rules().failure(isAsking: true, isSwitching: false), .ignore)
        XCTAssertEqual(Rules(isHeld: true).failure(isAsking: true, isSwitching: false), .ignore)
    }

    /// The switch would hand over from the very stream that is gone.
    func testAFailureDuringAQualitySwitchCounts() {
        XCTAssertEqual(Rules().failure(isAsking: true, isSwitching: true), .show(retries: true))
    }

    func testAStreamThatEndedForAHoldIsNotAFailure() {
        XCTAssertEqual(Rules(isHeld: true).failure(isAsking: false, isSwitching: false), .wait)
        XCTAssertEqual(Rules(isHeld: true).failure(isAsking: true, isSwitching: true), .wait)
    }

    // MARK: - Package lens

    func testThePackageLensStartsWhenItIsWanted() {
        XCTAssertTrue(startsPackageLens(Rules()))
        XCTAssertFalse(startsPackageLens(Rules(), isWanted: false))
        XCTAssertFalse(startsPackageLens(Rules(), force: true, isWanted: false))
    }

    /// This is asked on every focus change.
    func testThePackageLensIsLeftAloneWhileItPlaysOrHasATurnUnlessForced() {
        XCTAssertFalse(startsPackageLens(Rules(), hasFrame: true))
        XCTAssertFalse(startsPackageLens(Rules(), hasTurn: true))
        XCTAssertTrue(startsPackageLens(Rules(), force: true, hasFrame: true))
        XCTAssertTrue(startsPackageLens(Rules(), force: true, hasTurn: true))
        XCTAssertFalse(startsPackageLens(Rules(), force: true, isAsking: true))
    }

    func testThePackageLensWaitsForThePanelAndTheHold() {
        for rules in [Rules(isPanelOpen: false, mainLensPlays: true), Rules(isHeld: true, mainLensPlays: true)] {
            XCTAssertFalse(startsPackageLens(rules, force: true))
            XCTAssertFalse(rules.retriesPackageLens(isWanted: true))
        }
    }

    func testAPlayingMainLensProvesThatTheCameraIsThere() {
        XCTAssertFalse(startsPackageLens(Rules(isOnline: false), force: true))
        XCTAssertTrue(startsPackageLens(Rules(isOnline: false, mainLensPlays: true)))
    }

    /// Also on a camera listed as offline, as the main lens may be back first.
    func testThePackageLensIsTriedAgainWhileItIsWanted() {
        XCTAssertTrue(Rules().retriesPackageLens(isWanted: true))
        XCTAssertTrue(Rules(isOnline: false).retriesPackageLens(isWanted: true))
        XCTAssertFalse(Rules().retriesPackageLens(isWanted: false))
    }

    // MARK: - Taking turns

    func testAFullGridStaysUnderTheControllersLimitWhenItFailsAtOnce() {
        let turns = (0..<20).map { Rules.retryStagger(position: $0) }
        for (index, turn) in turns.enumerated() {
            let inTheSameSecond = turns[index...].filter { $0 < turn + 1 }
            XCTAssertLessThan(inTheSameSecond.count, 10)
        }
    }

    func testThePackageLensGoesBetweenItsMainLensAndTheNextTile() {
        let package = Rules.retryStagger(position: 3, isPackageLens: true)
        XCTAssertGreaterThan(package, Rules.retryStagger(position: 3))
        XCTAssertLessThan(package, Rules.retryStagger(position: 4))
    }
}
