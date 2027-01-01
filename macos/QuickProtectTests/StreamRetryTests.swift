import XCTest

@MainActor
final class StreamRetryTests: XCTestCase {

    /// Sleeps that end when the test says so.
    private actor Sleeper {
        private(set) var waits: [TimeInterval] = []
        private var continuations: [CheckedContinuation<Void, Never>] = []

        func sleep(_ seconds: TimeInterval) async {
            waits.append(seconds)
            await withCheckedContinuation { continuations.append($0) }
        }

        func finish() {
            continuations.forEach { $0.resume() }
            continuations = []
        }
    }

    private let sleeper = Sleeper()
    private func makeRetry() -> StreamRetry {
        let sleeper = self.sleeper
        return StreamRetry { await sleeper.sleep($0) }
    }

    private func settle(until condition: () async -> Bool) async {
        for _ in 0..<1000 {
            if await condition() { return }
            await Task.yield()
        }
    }

    func testRunsTheAttemptAfterTheBackoffAndItsTurn() async {
        let retry = makeRetry()
        var attempts = 0
        XCTAssertEqual(retry.schedule(stagger: 0.3) { attempts += 1 }, 5)
        XCTAssertTrue(retry.isPending)
        await settle { await !self.sleeper.waits.isEmpty }
        let waits = await sleeper.waits
        XCTAssertEqual(waits, [5.3])
        XCTAssertEqual(attempts, 0)

        await sleeper.finish()
        await settle { attempts == 1 }
        XCTAssertEqual(attempts, 1)
        XCTAssertFalse(retry.isPending)
        XCTAssertEqual(retry.schedule {}, 10)
        retry.cancel()
        await sleeper.finish()
    }

    /// Two reports of one loss must not mean two requests, nor a longer wait.
    func testOnlyOneAttemptIsPending() {
        let retry = StreamRetry()
        XCTAssertEqual(retry.schedule {}, 5)
        XCTAssertNil(retry.schedule {})
        retry.cancel()
        XCTAssertEqual(retry.schedule {}, 10)
        retry.cancel()
    }

    /// Cancelled at the last moment: the sleep has ended, the attempt hasn't
    /// begun. The tile may be gone.
    func testACancelledAttemptNeverRuns() async {
        let retry = makeRetry()
        var attempts = 0
        retry.schedule { attempts += 1 }
        await settle { await !self.sleeper.waits.isEmpty }
        retry.cancel()
        XCTAssertFalse(retry.isPending)
        await sleeper.finish()
        for _ in 0..<50 { await Task.yield() }
        XCTAssertEqual(attempts, 0)
    }

    func testResetStartsTheScheduleOver() {
        let retry = StreamRetry()
        retry.schedule {}
        retry.reset()
        XCTAssertFalse(retry.isPending)
        XCTAssertEqual(retry.schedule {}, 5)
        retry.cancel()
    }

    func testAShortPictureKeepsThePlaceInTheSchedule() {
        let retry = StreamRetry()
        let start = ContinuousClock.now
        XCTAssertEqual(retry.schedule(now: start) {}, 5)
        retry.playing(at: start)
        XCTAssertFalse(retry.isPending, "a picture calls the attempt off")
        XCTAssertEqual(retry.schedule(now: start + .seconds(4)) {}, 10)
        retry.playing(at: start)
        // Reported again on every panel open; the first time counts.
        retry.playing(at: start + .seconds(59))
        XCTAssertEqual(retry.schedule(now: start + .seconds(60)) {}, 5)
        retry.cancel()
    }
}
