import XCTest

final class StreamWatchdogTests: XCTestCase {

    private let start = ContinuousClock.now

    func testExpiresOnlyAfterTheLimit() {
        let watchdog = StreamWatchdog(limit: .seconds(15), now: start)
        XCTAssertFalse(watchdog.isExpired(at: start + .seconds(15)))
        XCTAssertTrue(watchdog.isExpired(at: start + .seconds(16)))
    }

    func testProgressStartsTheLimitOver() {
        var watchdog = StreamWatchdog(limit: .seconds(15), now: start)
        watchdog.sawProgress(at: start + .seconds(14))
        XCTAssertFalse(watchdog.isExpired(at: start + .seconds(29)))
        XCTAssertTrue(watchdog.isExpired(at: start + .seconds(30)))
    }

    /// A controller that lost a camera's video may keep sending its sound.
    func testOnlyVideoPacketsCountAsProgress() {
        let client = RTSPClient()
        client.videoRTPChannel = 0
        client.audioRTPChannel = 2
        client.inRTPMode = true
        let long = StreamWatchdog.limit + .seconds(1)

        client.watchdog = StreamWatchdog(now: .now - long)
        client.buffer = Self.frame(channel: 2) + Self.frame(channel: 1) + Self.frame(channel: 3)
        client.processRTP()
        XCTAssertTrue(client.watchdog.isExpired(), "audio and RTCP")

        client.buffer += Self.frame(channel: 0)
        client.processRTP()
        XCTAssertFalse(client.watchdog.isExpired(), "video")
    }

    /// An interleaved frame with a bare RTP header and two payload bytes.
    private static func frame(channel: UInt8) -> [UInt8] {
        let rtp: [UInt8] = [0x80, 96, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0x09, 0xF0]
        return [0x24, channel, 0, UInt8(rtp.count)] + rtp
    }
}
