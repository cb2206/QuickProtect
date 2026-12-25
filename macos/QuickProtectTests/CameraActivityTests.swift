import XCTest

final class CameraActivityTests: XCTestCase {

    private let start = Date(timeIntervalSince1970: 1_000_000)
    private func at(_ seconds: TimeInterval) -> Date { start.addingTimeInterval(seconds) }

    // MARK: - Messages

    func testParsesADetection() throws {
        let json = #"{"type":"add","item":{"id":"e1","modelKey":"event","type":"smartDetectZone","start":1,"end":null,"device":"cam","smartDetectTypes":["vehicle","person"]}}"#
        let event = try XCTUnwrap(ProtectEvent(message: Data(json.utf8)))
        XCTAssertEqual(event, ProtectEvent(id: "e1", type: "smartDetectZone", cameraID: "cam", detected: ["vehicle", "person"]))
        XCTAssertEqual(event.kind, .person)
    }

    func testParsesAPartialUpdate() throws {
        let event = try XCTUnwrap(ProtectEvent(message: Data(#"{"type":"update","item":{"id":"e1","end":1445408048748}}"#.utf8)))
        XCTAssertTrue(event.ended)
        XCTAssertNil(event.cameraID)
        XCTAssertNil(event.kind)
    }

    func testIgnoresOtherMessagesAndEventTypes() {
        XCTAssertNil(ProtectEvent(message: Data("hello".utf8)))
        XCTAssertNil(ProtectEvent(message: Data(#"{"type":"add"}"#.utf8)))
        XCTAssertNil(ProtectEvent(id: "e", type: "sensorBatteryLow", cameraID: "s").kind)
    }

    // MARK: - Tracker

    func testMotionLastsUntilShortlyAfterItsEnd() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"), now: start)
        XCTAssertEqual(tracker.active(now: at(30)), ["cam": .motion])
        tracker.apply(ProtectEvent(id: "e", ended: true), now: at(40))
        XCTAssertEqual(tracker.active(now: at(44)), ["cam": .motion])
        XCTAssertEqual(tracker.active(now: at(46)), [:])
    }

    func testAnEventWhoseEndNeverArrivesExpires() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"), now: start)
        XCTAssertEqual(tracker.nextExpiry(now: start), at(ActivityTracker.maximumDuration))
        XCTAssertEqual(tracker.active(now: at(ActivityTracker.maximumDuration + 1)), [:])
    }

    func testOngoingMotionStaysActiveAndALateUpdateDoesNotRevive() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"), now: start)
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"), now: at(100))
        XCTAssertEqual(tracker.active(now: at(200)), ["cam": .motion])
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam", ended: true), now: at(200))
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"), now: at(202))
        XCTAssertEqual(tracker.active(now: at(206)), [:])
    }

    func testRingOutlastsItsImmediateEndAndIsNotExtended() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "r", type: "ring", cameraID: "door", ended: true), now: start)
        tracker.apply(ProtectEvent(id: "r", type: "ring", cameraID: "door", ended: true), now: at(10))
        XCTAssertEqual(tracker.active(now: at(19)), ["door": .ring])
        XCTAssertEqual(tracker.active(now: at(21)), [:])
    }

    func testTheMostUrgentReasonWins() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "m", type: "motion", cameraID: "door"), now: start)
        tracker.apply(ProtectEvent(id: "p", type: "smartDetectZone", cameraID: "door", detected: ["person"]), now: start)
        tracker.apply(ProtectEvent(id: "r", type: "ring", cameraID: "door"), now: start)
        XCTAssertEqual(tracker.active(now: at(1)), ["door": .ring])
        XCTAssertEqual(tracker.active(now: at(25)), ["door": .person])
    }

    func testADetectionRefinesAnEarlierUpdateOfTheSameEvent() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "z", type: "smartDetectZone", cameraID: "cam"), now: start)
        XCTAssertEqual(tracker.active(now: start), ["cam": .motion])
        tracker.apply(ProtectEvent(id: "z", type: "smartDetectZone", detected: ["animal"]), now: at(1))
        XCTAssertEqual(tracker.active(now: at(1)), ["cam": .animal])
    }

    func testTheEndOfAnUnknownEventIsIgnored() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "x", ended: true), now: start)
        XCTAssertNil(tracker.nextExpiry(now: start))
    }

    // MARK: - Feed

    @MainActor
    func testFeedPublishesAndClearsOnStop() {
        let feed = ActivityFeed { nil }
        feed.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"))
        XCTAssertEqual(feed.active, ["cam": .motion])
        feed.stop()
        XCTAssertEqual(feed.active, [:])
        XCTAssertFalse(feed.isRunning)
    }
}
