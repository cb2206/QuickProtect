import XCTest

final class AudioTimelineTests: XCTestCase {

    private let rate: Int64 = 16_000
    private let packet: Int64 = 1024
    private func makeTimeline() -> AudioTimeline { AudioTimeline(sampleRate: rate, framesPerPacket: packet) }

    func testPacketsFollowEachOther() {
        var timeline = makeTimeline()
        XCTAssertEqual(timeline.place(clock: nil, rendererReady: true), 0)
        XCTAssertEqual(timeline.place(clock: -timeline.lead, rendererReady: true), packet)
        XCTAssertEqual(timeline.place(clock: -timeline.lead + packet, rendererReady: true), packet * 2)
    }

    /// The old bug: the dropped packet took no time, so everything after it
    /// played a packet later than the clock.
    func testAPacketTheRendererCannotTakeStillTakesUpItsTime() {
        var timeline = makeTimeline()
        _ = timeline.place(clock: nil, rendererReady: true)
        XCTAssertNil(timeline.place(clock: 0, rendererReady: false))
        XCTAssertNil(timeline.place(clock: 0, rendererReady: false))
        XCTAssertEqual(timeline.place(clock: 0, rendererReady: true), packet * 3)
    }

    /// A stalled network delivers the backlog in a burst: the part whose time
    /// has passed is dropped and the sound goes on in step.
    func testABurstAfterAStallIsSkippedWithoutMovingTheTimeline() {
        var timeline = makeTimeline()
        _ = timeline.place(clock: nil, rendererReady: true)
        let clock = packet * 3 + 1
        XCTAssertNil(timeline.place(clock: clock, rendererReady: true))
        XCTAssertNil(timeline.place(clock: clock, rendererReady: true))
        XCTAssertNil(timeline.place(clock: clock, rendererReady: true))
        XCTAssertEqual(timeline.place(clock: clock, rendererReady: true), packet * 4)
    }

    /// Lost packets never arrive late; the count would stay behind forever.
    func testALastingGapStartsOverAtAHealthyDistance() {
        var timeline = makeTimeline()
        _ = timeline.place(clock: nil, rendererReady: true)
        var clock = rate * 10
        var silent = 0
        while timeline.place(clock: clock, rendererReady: true) == nil {
            silent += 1
            clock += packet
            guard silent < 100 else { return XCTFail("never recovered") }
        }
        XCTAssertLessThanOrEqual(Int64(silent) * packet, rate, "silent for at most a second")
        XCTAssertEqual(timeline.place(clock: clock, rendererReady: true), clock + timeline.lead + packet)
    }

    /// A camera clock that runs fast would build up a delay.
    func testTooMuchLeadIsDroppedWithoutTakingUpTime() {
        var timeline = makeTimeline()
        var last: Int64 = 0
        for _ in 0..<100 { last = timeline.place(clock: 0, rendererReady: true) ?? last }
        XCTAssertLessThanOrEqual(last, rate + packet)
        XCTAssertEqual(timeline.place(clock: last, rendererReady: true), last + packet)
    }
}
