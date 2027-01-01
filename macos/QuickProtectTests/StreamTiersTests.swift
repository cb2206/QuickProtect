import XCTest

final class StreamTiersTests: XCTestCase {

    private func playing(_ quality: StreamQuality) -> StreamTiers {
        var tiers = StreamTiers()
        tiers.connect(to: quality)
        tiers.connected(requested: quality, served: quality)
        return tiers
    }

    func testAStoppedStreamHandsBackItsQualityOnce() {
        var tiers = playing(.low)
        XCTAssertEqual(tiers.stop(), .low)
        XCTAssertFalse(tiers.uses(.low))
        XCTAssertNil(tiers.stop())
    }

    /// The stream died while a switch was warming up: the switch decides
    /// nothing any more, and its allocation can go.
    func testStoppingSupersedesASwitch() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .high)
        XCTAssertEqual(tiers.stop(), .low)
        XCTAssertFalse(tiers.isNewest(id))
        XCTAssertFalse(tiers.allocated(id, requested: .high, served: .high))
        XCTAssertFalse(tiers.uses(.high))
        XCTAssertNil(tiers.finishSwitch(id, adopted: nil))
    }

    func testAFinishedSwitchFreesTheOldQuality() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .medium)
        XCTAssertFalse(tiers.needsSwitch(to: .medium))
        XCTAssertTrue(tiers.allocated(id, requested: .medium, served: .medium))
        XCTAssertEqual(tiers.finishSwitch(id, adopted: .medium), .low)
        XCTAssertEqual(tiers.current, .medium)
        XCTAssertFalse(tiers.uses(.low))
    }

    /// The panel grew (low → medium warms up), then the tile was clicked. The
    /// abandoned warm-up must not pull the tile back or free the new stream.
    func testASupersededSwitchDecidesNothing() {
        var tiers = playing(.low)
        let first = tiers.beginSwitch(to: .medium)
        XCTAssertTrue(tiers.allocated(first, requested: .medium, served: .medium))
        let second = tiers.beginSwitch(to: .high)
        XCTAssertTrue(tiers.allocated(second, requested: .high, served: .high))

        XCTAssertNil(tiers.finishSwitch(first, adopted: nil))
        XCTAssertFalse(tiers.isNewest(first))
        XCTAssertEqual(tiers.current, .high)
        XCTAssertFalse(tiers.uses(.medium), "the abandoned allocation can go")
        XCTAssertTrue(tiers.uses(.high))
        XCTAssertTrue(tiers.uses(.low), "still on screen")

        XCTAssertEqual(tiers.finishSwitch(second, adopted: .high), .low)
    }

    /// low → medium lands just after the tile was told to go back to low: the
    /// low allocation is being requested again and must survive.
    func testAnOldSwitchThatStillLandsKeepsWhatTheNewOneNeeds() {
        var tiers = playing(.low)
        let first = tiers.beginSwitch(to: .medium)
        XCTAssertTrue(tiers.allocated(first, requested: .medium, served: .medium))
        let second = tiers.beginSwitch(to: .low)
        XCTAssertEqual(tiers.finishSwitch(first, adopted: .medium), .low)
        XCTAssertTrue(tiers.uses(.low))
        XCTAssertTrue(tiers.allocated(second, requested: .low, served: .low))
        XCTAssertEqual(tiers.finishSwitch(second, adopted: .low), .medium)
        XCTAssertFalse(tiers.uses(.medium))
    }

    func testAFailedSwitchLeavesThePlayingQualityInCharge() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .high)
        XCTAssertNil(tiers.finishSwitch(id, adopted: nil))
        XCTAssertEqual(tiers.current, .low)
        XCTAssertTrue(tiers.needsSwitch(to: .high))
    }

    /// A camera without a medium stream is served low: that is as good as it
    /// gets, not a reason to ask again.
    func testAMissingQualityIsAskedForOnce() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .medium)
        XCTAssertFalse(tiers.allocated(id, requested: .medium, served: .low), "already playing it")
        XCTAssertFalse(tiers.needsSwitch(to: .medium))
        XCTAssertTrue(tiers.uses(.low))
        XCTAssertTrue(tiers.needsSwitch(to: .high))
    }

    func testAFallbackOnConnectIsSettledToo() {
        var tiers = StreamTiers()
        tiers.connect(to: .medium)
        tiers.connected(requested: .medium, served: .low)
        XCTAssertFalse(tiers.needsSwitch(to: .medium))
        XCTAssertFalse(tiers.needsSwitch(to: .low))
    }

    func testAReconnectEndsSwitchesInFlight() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .medium)
        tiers.connect(to: .high)
        XCTAssertFalse(tiers.allocated(id, requested: .medium, served: .medium))
        XCTAssertNil(tiers.finishSwitch(id, adopted: nil))
        XCTAssertEqual(tiers.current, .high)
    }

    /// A quick look: low → high warms up, Esc wants low again. Low never left
    /// the screen, so the switch is only called off.
    func testGoingBackToThePlayingQualityCallsTheSwitchOff() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .high)
        XCTAssertTrue(tiers.allocated(id, requested: .high, served: .high))
        XCTAssertTrue(tiers.needsSwitch(to: .low))
        XCTAssertTrue(tiers.isPlaying(.low))
        tiers.cancelSwitch()
        XCTAssertNil(tiers.finishSwitch(id, adopted: nil))
        XCTAssertFalse(tiers.isStray(id, adopted: nil))
        XCTAssertEqual(tiers.current, .low)
        XCTAssertFalse(tiers.uses(.high))
    }

    /// …and if the high picture lands before the cancellation does.
    func testASwitchThatLandsAfterBeingCalledOffIsCorrected() {
        var tiers = playing(.low)
        let id = tiers.beginSwitch(to: .high)
        XCTAssertTrue(tiers.allocated(id, requested: .high, served: .high))
        tiers.cancelSwitch()
        XCTAssertEqual(tiers.finishSwitch(id, adopted: .high), .low)
        XCTAssertTrue(tiers.isStray(id, adopted: .high))
        XCTAssertTrue(tiers.needsSwitch(to: .low))
    }
}
