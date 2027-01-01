import XCTest

@MainActor
final class StreamRequestTests: XCTestCase {
    /// A controller that answers when the test says so.
    @MainActor
    private final class Controller {
        private(set) var asked: [String] = []
        private var waiting: [String: CheckedContinuation<String?, Never>] = [:]

        func ask(_ name: String) async -> String? {
            asked.append(name)
            return await withCheckedContinuation { waiting[name] = $0 }
        }

        func answer(_ name: String, _ reply: String?) {
            waiting.removeValue(forKey: name)?.resume(returning: reply)
        }
    }

    @MainActor
    private final class Log {
        var entries: [String] = []
    }

    private let controller = Controller()
    private let log = Log()
    private let request = StreamRequest()

    private func start(_ name: String, after delay: Duration = .zero, reportsCancelled: Bool = false) {
        request.start(after: delay, reportsCancelled: reportsCancelled) { [controller] in
            await controller.ask(name)
        } report: { [log, request] reply in
            log.entries.append("\(name): \(reply ?? "failed"), running: \(request.isRunning)")
        }
    }

    /// Lets everything that can run on the main actor run.
    private func settle() async {
        for _ in 0..<20 { await Task.yield() }
    }

    func testTheRequestIsOverWhenItReports() async {
        start("a")
        XCTAssertTrue(request.isRunning)
        await settle()
        controller.answer("a", "url")
        await settle()
        XCTAssertEqual(log.entries, ["a: url, running: false"])
        XCTAssertFalse(request.isRunning)
    }

    func testAFailedRequestReportsSo() async {
        start("a")
        await settle()
        controller.answer("a", nil)
        await settle()
        XCTAssertEqual(log.entries, ["a: failed, running: false"])
    }

    func testACancelledRequestIsNotAFailure() async {
        start("a")
        await settle()
        request.cancel()
        XCTAssertFalse(request.isRunning)
        controller.answer("a", nil)
        await settle()
        XCTAssertEqual(log.entries, [])
    }

    func testARequestCancelledBeforeItsTurnIsNeverSent() async {
        start("a")
        request.cancel()
        start("b", after: .seconds(60))
        await settle()
        request.cancel()
        await settle()
        XCTAssertEqual(controller.asked, [])
        XCTAssertEqual(log.entries, [])
    }

    func testTheEndOfACancelledRequestLeavesTheNewerOneAlone() async {
        start("old")
        await settle()
        start("new")
        await settle()
        controller.answer("old", nil)
        await settle()
        XCTAssertTrue(request.isRunning)
        XCTAssertEqual(log.entries, [])
        controller.answer("new", "url")
        await settle()
        XCTAssertEqual(log.entries, ["new: url, running: false"])
    }

    /// Its reply says what to give back to the controller.
    func testARequestLetGoStillReportsButDoesNotCount() async {
        start("old", reportsCancelled: true)
        await settle()
        request.letGo()
        XCTAssertFalse(request.isRunning)
        start("new")
        await settle()
        controller.answer("old", "url")
        await settle()
        XCTAssertEqual(log.entries, ["old: url, running: true"])
        XCTAssertTrue(request.isRunning)
        controller.answer("new", "url")
        await settle()
        XCTAssertEqual(log.entries.last, "new: url, running: false")
    }

    func testAQualitySwitchIsSettledEvenWhenCancelled() async {
        start("a", reportsCancelled: true)
        await settle()
        request.cancel()
        controller.answer("a", "url")
        await settle()
        XCTAssertEqual(log.entries, ["a: url, running: false"])
    }
}
