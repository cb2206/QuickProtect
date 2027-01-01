import XCTest

final class CameraActivityTests: XCTestCase {

    private let start = Date(timeIntervalSince1970: 1_000_000)
    private func at(_ seconds: TimeInterval) -> Date { start.addingTimeInterval(seconds) }

    // MARK: - Messages

    func testParsesADetection() throws {
        let json = #"{"type":"add","item":{"id":"e1","modelKey":"event","type":"smartDetectZone","start":1,"end":null,"device":"cam","smartDetectTypes":["vehicle","person"]}}"#
        let event = try XCTUnwrap(ProtectEvent(message: Data(json.utf8)))
        XCTAssertEqual(event.id, "e1")
        XCTAssertEqual(event.cameraID, "cam")
        XCTAssertFalse(event.ended)
        XCTAssertTrue(event.isAnnouncement)
        XCTAssertEqual(event.startedAt, Date(timeIntervalSince1970: 0.001))
        XCTAssertEqual(event.kinds, [.vehicle, .person])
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

    func testKindsAreOnlyWhatWasClassified() {
        func kinds(_ type: String, _ detected: [String] = []) -> Set<ActivityKind> {
            ProtectEvent(id: "e", type: type, cameraID: "cam", detected: detected).kinds
        }
        XCTAssertEqual(kinds("smartDetectLine", ["face", "licensePlate", "package", "animal"]), [.person, .vehicle, .package, .animal])
        XCTAssertEqual(kinds("smartDetectZone"), [])
        XCTAssertEqual(kinds("smartAudioDetect", ["alrmBark"]), [.sound])
        XCTAssertEqual(kinds("ring"), [.ring])
        XCTAssertEqual(kinds("motion"), [.motion])
        XCTAssertEqual(kinds("somethingNew", ["person"]), [])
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

    func testAnUpdateWithoutTheEventTypeStillClassifies() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "z", type: "smartDetectZone", cameraID: "cam"), now: start)
        tracker.apply(ProtectEvent(id: "z", detected: ["person"]), now: at(1))
        XCTAssertEqual(tracker.active(now: at(1)), ["cam": .person])
    }

    func testALateUpdateOfAFinishedEventDoesNotHighlightAgain() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam", ended: true), now: start)
        XCTAssertNil(tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam", ended: true), now: at(60)))
        XCTAssertNil(tracker.apply(ProtectEvent(id: "e", type: "motion", cameraID: "cam"), now: at(61)))
        XCTAssertEqual(tracker.active(now: at(61)), [:])
    }

    /// The controller edits finished events; the first thing heard about one
    /// can be such an edit, long after it happened.
    func testOldNewsIsIgnored() {
        var tracker = ActivityTracker()
        var event = ProtectEvent(id: "old", type: "ring", cameraID: "door", ended: true)
        event.endedAt = at(-31)
        XCTAssertNil(tracker.apply(event, now: start))
        XCTAssertNil(tracker.apply(event, now: start))
        event = ProtectEvent(id: "recent", type: "ring", cameraID: "door", ended: true)
        event.endedAt = at(-5)
        XCTAssertEqual(tracker.apply(event, now: start)?.phase, .ended)
        // Announced just now: a controller whose clock is behind.
        event = ProtectEvent(id: "behind", type: "ring", cameraID: "door", ended: true)
        event.endedAt = at(-300)
        event.isAnnouncement = true
        XCTAssertNotNil(tracker.apply(event, now: start))
    }

    func testWhatBeganBeforeTheFeedIsMarked() {
        var tracker = ActivityTracker()
        tracker.feedStart = start
        func event(_ id: String, began: TimeInterval, announced: Bool = false) -> ProtectEvent {
            var event = ProtectEvent(id: id, type: "smartDetectZone", cameraID: "cam", detected: ["person"])
            event.startedAt = at(began)
            event.isAnnouncement = announced
            return event
        }
        XCTAssertEqual(tracker.apply(event("old", began: -20), now: at(1))?.predatesFeed, true)
        XCTAssertEqual(tracker.active(now: at(1)), ["cam": .person], "it is still highlighted")
        XCTAssertEqual(tracker.apply(ProtectEvent(id: "old", ended: true), now: at(2))?.predatesFeed, true)
        // First heard of after a reconnect, and announced by a console whose clock is behind.
        XCTAssertEqual(tracker.apply(event("missed", began: 5), now: at(9))?.predatesFeed, false)
        XCTAssertEqual(tracker.apply(event("behind", began: -60, announced: true), now: at(9))?.predatesFeed, false)
    }

    func testARingWithoutAnEndDoesNotComeBack() {
        var tracker = ActivityTracker()
        tracker.apply(ProtectEvent(id: "r", type: "ring", cameraID: "door"), now: start)
        XCTAssertNil(tracker.apply(ProtectEvent(id: "r", type: "ring", cameraID: "door"), now: at(60)))
        XCTAssertEqual(tracker.active(now: at(61)), [:])
    }

    func testRecentIDsForgetTheOldest() {
        var ids = RecentIDs(capacity: 2)
        ids.insert("a"); ids.insert("b"); ids.insert("a"); ids.insert("c")
        XCTAssertFalse(ids.contains("a"))
        XCTAssertTrue(ids.contains("b"))
        XCTAssertTrue(ids.contains("c"))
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
