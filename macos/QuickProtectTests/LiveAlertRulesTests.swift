import XCTest

/// Where the live windows of alerts go and how long they stay.
final class LiveAlertRulesTests: XCTestCase {

    private let area = CGRect(x: 100, y: 50, width: 1400, height: 900)
    private let start = Date(timeIntervalSince1970: 1_000_000)
    private func at(_ seconds: TimeInterval) -> Date { start.addingTimeInterval(seconds) }

    // MARK: - Layout

    func testWindowsStackFromTheChosenCorner() {
        let sizes = [CGSize(width: 400, height: 225), CGSize(width: 300, height: 400)]
        XCTAssertEqual(AlertCorner.bottomRight.frames(for: sizes, in: area),
                       [CGRect(x: 1084, y: 66, width: 400, height: 225), CGRect(x: 1184, y: 301, width: 300, height: 400)])
        XCTAssertEqual(AlertCorner.topLeft.frames(for: sizes, in: area),
                       [CGRect(x: 116, y: 709, width: 400, height: 225), CGRect(x: 116, y: 299, width: 300, height: 400)])
    }

    func testAFullColumnContinuesFurtherIn() {
        let sizes = Array(repeating: CGSize(width: 400, height: 400), count: 3)
        let frames = AlertCorner.topRight.frames(for: sizes, in: area)
        XCTAssertEqual(frames[2], CGRect(x: 674, y: 534, width: 400, height: 400))
    }

    func testWindowsNeverLeaveTheScreen() {
        let sizes = Array(repeating: CGSize(width: 900, height: 506), count: 4)
        for corner in AlertCorner.allCases {
            for frame in corner.frames(for: sizes, in: area) { XCTAssertTrue(area.contains(frame), "\(corner) \(frame)") }
        }
    }

    func testAWindowIsNeverLargerThanItsLimit() {
        let limit = CGSize(width: 1000, height: 600)
        XCTAssertEqual(PinnedWindowGeometry.alertSize(aspectRatio: 2, width: 400, limit: limit), CGSize(width: 400, height: 200))
        XCTAssertEqual(PinnedWindowGeometry.alertSize(aspectRatio: 2, width: 1500, limit: limit), CGSize(width: 1000, height: 500))
        XCTAssertEqual(PinnedWindowGeometry.alertSize(aspectRatio: 0.5, width: 400, limit: limit), CGSize(width: 300, height: 600))
    }

    // MARK: - Timing

    func testAShortDetectionStaysLongEnoughToLookUp() {
        var timing = LiveAlertTiming()
        timing.begin("e", now: start)
        timing.hear("e", isOver: true, now: at(3))
        XCTAssertEqual(timing.closesAt, at(20))
    }

    func testStaysWhileTheDetectionLastsAndALittleLonger() {
        var timing = LiveAlertTiming()
        timing.begin("e", now: start)
        XCTAssertEqual(timing.closesAt, at(120))   // if the end never arrives
        timing.hear("e", isOver: false, now: at(60))
        XCTAssertEqual(timing.closesAt, at(180))
        timing.hear("e", isOver: true, now: at(70))
        XCTAssertEqual(timing.closesAt, at(80))
    }

    func testAnEndlessDetectionClosesAfterAWhile() {
        var timing = LiveAlertTiming()
        timing.begin("e", now: start)
        for second in stride(from: 30.0, through: 600, by: 30) { timing.hear("e", isOver: false, now: at(second)) }
        XCTAssertEqual(timing.closesAt, at(300))
    }

    func testARingIsOverAtOnce() {
        var timing = LiveAlertTiming()
        timing.begin("e", isMoment: true, now: start)
        timing.hear("e", isOver: false, now: at(5))
        XCTAssertEqual(timing.closesAt, at(20))
    }

    func testASecondDetectionExtendsAndOthersDoNot() {
        var timing = LiveAlertTiming()
        timing.begin("e1", now: start)
        timing.begin("e2", now: at(15))
        timing.hear("e1", isOver: true, now: at(18))
        XCTAssertEqual(timing.closesAt, at(135))
        timing.hear("other", isOver: false, now: at(90))
        XCTAssertEqual(timing.closesAt, at(135))
        timing.hear("e2", isOver: true, now: at(20))
        XCTAssertEqual(timing.closesAt, at(35))
    }
}
