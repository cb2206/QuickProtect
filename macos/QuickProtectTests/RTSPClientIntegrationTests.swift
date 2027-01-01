import XCTest
import AVFoundation

/// Drives the real `RTSPClient` against a local RTSPS server: mediamtx serves a
/// self-signed certificate, ffmpeg publishes a synthetic test pattern into it,
/// and the client must negotiate TLS (trust-on-first-use pin), run the RTSP
/// handshake, demux interleaved RTP, reassemble NALs and put a first frame on
/// its display layer — the whole streaming core, without a controller.
///
/// Skipped when `mediamtx`, `ffmpeg` or `openssl` is not on PATH, so it runs on
/// developer Macs that have them (`brew install mediamtx ffmpeg`) and stays
/// silent in CI.
final class RTSPClientIntegrationTests: XCTestCase {

    private var workDir: URL!
    private var processes: [Process] = []
    private var server: Process?
    private var serverIsStopped = false
    /// Every server has a certificate of its own, so each test pins under its
    /// own key. Sharing one would make tests that run at the same time reject
    /// each other's servers.
    private let pinKey = "integration-test-\(UUID().uuidString)"

    override func setUpWithError() throws {
        try super.setUpWithError()
        for tool in ["mediamtx", "ffmpeg", "openssl"] where Self.path(of: tool) == nil {
            throw XCTSkip("\(tool) not on PATH — install with `brew install mediamtx ffmpeg`")
        }
        workDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("qp-rtsps-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: workDir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        // A stopped process wouldn't act on the signal that ends it.
        resumeServer()
        server = nil
        for p in processes where p.isRunning { p.terminate() }
        for p in processes { p.waitUntilExit() }
        processes.removeAll()
        if let workDir { try? FileManager.default.removeItem(at: workDir) }
        // Leave nothing behind in the defaults.
        CertificateTrust.Store().setPinned(nil, host: pinKey)
        CertificateTrust.Store().setPending(nil, host: pinKey)
        try super.tearDownWithError()
    }

    func testDecodesH264OverRTSPS() throws {
        try streamAndExpectFrame(encoder: "libx264", extraArgs: ["-x264-params", "repeat-headers=1"])
    }

    func testDecodesH265OverRTSPS() throws {
        try streamAndExpectFrame(encoder: "libx265", extraArgs: ["-x265-params", "repeat-headers=1"])
    }

    func testChangedCertificateIsRejected() throws {
        // Pin a bogus key first: the server's real key must then be refused and
        // parked as pending, and no frame may arrive.
        CertificateTrust.Store().setPinned(String(repeating: "0", count: 64), host: pinKey)
        let (client, url) = try launchServerAndClient(encoder: "libx264", extraArgs: [])
        client.connect(to: url, pinKey: pinKey)
        XCTAssertFalse(pump(until: { client.hasFrame }, timeout: 6))
        XCTAssertNotNil(CertificateTrust.Store().pending(host: pinKey))
        // Whatever the connection reported after that, this is what the user
        // has to act on.
        XCTAssertEqual(client.error, RTSPClient.certificateChangedMessage)
        XCTAssertEqual(client.failures, 1)
        client.disconnect()
    }

    // MARK: - Losing the stream

    func testNoticesAtOnceThatTheServerClosed() throws {
        let client = try playingClient()
        try XCTUnwrap(server).terminate()
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 3), "the close went unnoticed")
        XCTAssertEqual(client.error, String(localized: "The controller closed the stream."), "a close, not an error")
        assertLost(client)
    }

    func testNoticesThatTheServerWentSilent() throws {
        let client = try playingClient(silenceLimit: .seconds(3))
        stopServer()
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 8), "the silence went unnoticed")
        assertLost(client)
    }

    /// Nobody is looking, but a frozen picture must not greet them later.
    func testNoticesSilenceWhilePaused() throws {
        let client = try playingClient(silenceLimit: .seconds(3))
        client.setRenderPaused(true)
        XCTAssertFalse(pump(until: { client.failures > 0 }, timeout: 5), "video still arrives")
        stopServer()
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 8))
        assertLost(client)
    }

    /// Accepts the connection (the kernel does), never answers.
    func testNoticesAServerThatNeverAnswers() throws {
        let (client, url) = try launchServerAndClient(encoder: "libx264", extraArgs: [], silenceLimit: .seconds(3))
        stopServer()
        client.connect(to: url, pinKey: pinKey)
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 8))
        assertLost(client)
    }

    /// After a quality switch the picture comes from the adopted connection.
    func testNoticesACloseAfterASwitch() throws {
        let client = try switchedClient(silenceLimit: .seconds(3))
        try XCTUnwrap(server).terminate()
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 3))
        assertLost(client)
    }

    func testNoticesSilenceAfterASwitch() throws {
        let client = try switchedClient(silenceLimit: .seconds(3))
        stopServer()
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 8))
        assertLost(client)
    }

    /// A switch that can't connect ends the switch, not the stream.
    func testAFailedSwitchLeavesTheStreamAlone() throws {
        let client = try playingClient()
        let outcome = Outcome()
        client.switchStream(to: URL(string: "rtsps://127.0.0.1:\(Self.freePort())/test")!) { outcome.value = $0 }
        XCTAssertTrue(pump(until: { outcome.value != nil }, timeout: 20))
        XCTAssertEqual(outcome.value, false)
        XCTAssertFalse(pump(until: { client.failures > 0 || !client.hasFrame }, timeout: 1))
        client.disconnect()
    }

    /// Ending a stream on purpose is not a loss: nothing may retry it.
    func testADisconnectIsNoFailure() throws {
        let client = try playingClient(silenceLimit: .seconds(2))
        client.disconnect()
        XCTAssertFalse(pump(until: { client.failures > 0 || client.error != nil }, timeout: 4))
        XCTAssertFalse(client.hasFrame)
    }

    func testPlaysAgainOnceTheServerIsBack() throws {
        let client = try playingClient(silenceLimit: .seconds(3))
        stopServer()
        XCTAssertTrue(pump(until: { client.failures > 0 }, timeout: 8))
        resumeServer()
        client.connect(to: try XCTUnwrap(streamURL), pinKey: pinKey)
        XCTAssertTrue(pump(until: { client.hasFrame }, timeout: 15), "error: \(client.error ?? "none")")
        XCTAssertNil(client.error)
        client.disconnect()
    }

    // MARK: - Audio

    /// Muted, nothing is decoded; unmuting needs no new session.
    func testAMutedStreamHasNoAudioRenderer() throws {
        let client = try playingClient(withAudio: true)
        func isDecoding() -> Bool { client.queue.sync { client.audioRenderer != nil } }
        XCTAssertTrue(client.hasAudio)
        client.setAudioActive(true)
        XCTAssertFalse(isDecoding(), "starts muted")
        client.setMuted(false)
        XCTAssertTrue(isDecoding())
        client.setMuted(true)
        XCTAssertFalse(isDecoding())
        client.setMuted(false)
        XCTAssertTrue(isDecoding())
        client.setAudioActive(false)
        XCTAssertFalse(isDecoding())
        XCTAssertEqual(client.failures, 0)
        client.disconnect()
    }

    // MARK: - Helpers

    /// How a switch ended; delivered on the main thread, where the test waits.
    private final class Outcome: @unchecked Sendable {
        var value: Bool?
    }

    private var streamURL: URL?

    private func playingClient(silenceLimit: Duration = StreamWatchdog.limit, withAudio: Bool = false) throws -> RTSPClient {
        let (client, url) = try launchServerAndClient(encoder: "libx264", extraArgs: [], withAudio: withAudio,
                                                       silenceLimit: silenceLimit)
        streamURL = url
        client.connect(to: url, pinKey: pinKey)
        XCTAssertTrue(pump(until: { client.hasFrame }, timeout: 25), "no frame within 25 s (error: \(client.error ?? "none"))")
        XCTAssertEqual(client.failures, 0)
        return client
    }

    /// A client whose connection was replaced by a switch (to the same path).
    private func switchedClient(silenceLimit: Duration) throws -> RTSPClient {
        let client = try playingClient(silenceLimit: silenceLimit)
        let outcome = Outcome()
        client.switchStream(to: try XCTUnwrap(streamURL)) { outcome.value = $0 }
        XCTAssertTrue(pump(until: { outcome.value != nil }, timeout: 15))
        XCTAssertEqual(outcome.value, true)
        // The new connection is watched as patiently as the old one was.
        XCTAssertFalse(pump(until: { client.failures > 0 }, timeout: 5))
        return client
    }

    private func assertLost(_ client: RTSPClient, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertFalse(client.hasFrame, "the last picture must not pass for live", file: file, line: line)
        XCTAssertFalse(client.isConnected, file: file, line: line)
        XCTAssertNotNil(client.error, file: file, line: line)
        // One loss is one failure, or every retry would be scheduled twice.
        XCTAssertFalse(pump(until: { client.failures > 1 }, timeout: 1), file: file, line: line)
    }

    private func stopServer() {
        guard let server else { return XCTFail("no server") }
        XCTAssertEqual(kill(server.processIdentifier, SIGSTOP), 0)
        serverIsStopped = true
    }

    private func resumeServer() {
        guard serverIsStopped, let server else { return }
        kill(server.processIdentifier, SIGCONT)
        serverIsStopped = false
    }

    private func streamAndExpectFrame(encoder: String, extraArgs: [String]) throws {
        let (client, url) = try launchServerAndClient(encoder: encoder, extraArgs: extraArgs)
        client.connect(to: url, pinKey: pinKey)
        XCTAssertTrue(pump(until: { client.hasFrame }, timeout: 25), "no frame within 25 s (error: \(client.error ?? "none"))")
        XCTAssertTrue(client.isConnected)
        XCTAssertNil(client.error)
        XCTAssertEqual(client.videoDimensions, CGSize(width: 320, height: 240))
        // First use pinned the server's key.
        XCTAssertNotNil(CertificateTrust.Store().pinned(host: pinKey))
        client.disconnect()
        XCTAssertTrue(pump(until: { !client.isConnected }, timeout: 5))
    }

    /// Starts mediamtx (RTSP + RTSPS with a fresh self-signed certificate) and
    /// an ffmpeg publisher, returning a client and the rtsps:// URL to play.
    private func launchServerAndClient(encoder: String, extraArgs: [String], withAudio: Bool = false,
                                       silenceLimit: Duration = StreamWatchdog.limit) throws -> (RTSPClient, URL) {
        let key = workDir.appendingPathComponent("server.key").path
        let crt = workDir.appendingPathComponent("server.crt").path
        try run("openssl", ["req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256", "-nodes",
                            "-keyout", key, "-out", crt, "-days", "2", "-subj", "/CN=127.0.0.1",
                            "-addext", "subjectAltName=IP:127.0.0.1"]).waitUntilExit()

        let rtspPort = Self.freePort()
        let rtspsPort = Self.freePort()
        let config = """
            logLevel: error
            api: false
            metrics: false
            pprof: false
            playback: false
            rtmp: false
            hls: false
            webrtc: false
            srt: false
            rtsp: true
            rtspTransports: [tcp]
            rtspEncryption: "optional"
            rtspAddress: 127.0.0.1:\(rtspPort)
            rtspsAddress: 127.0.0.1:\(rtspsPort)
            rtspServerKey: \(key)
            rtspServerCert: \(crt)
            paths:
              all_others:

            """
        let configPath = workDir.appendingPathComponent("mediamtx.yml")
        try config.write(to: configPath, atomically: true, encoding: .utf8)
        // Newer versions also listen for MoQ, on fixed ports that a second
        // server can't have. As a variable, because older ones refuse to start
        // with a setting they don't know.
        let server = try run("mediamtx", [configPath.path], environment: ["MTX_MOQ": "no"])
        processes.append(server)
        self.server = server
        XCTAssertTrue(Self.waitForPort(rtspPort, timeout: 10), "mediamtx did not start")

        var args = ["-hide_banner", "-loglevel", "error", "-re",
                    "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=15"]
        if withAudio { args += ["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=16000"] }
        args += ["-t", "40", "-c:a", "aac",
                 "-c:v", encoder, "-preset", "ultrafast", "-tune", "zerolatency",
                 "-g", "15", "-pix_fmt", "yuv420p"]
        args += extraArgs
        args += ["-f", "rtsp", "-rtsp_transport", "tcp", "rtsp://127.0.0.1:\(rtspPort)/test"]
        let publisher = try run("ffmpeg", args)
        processes.append(publisher)
        // Let the publisher's ANNOUNCE/RECORD land before a player subscribes.
        Thread.sleep(forTimeInterval: 1.5)
        if !publisher.isRunning { throw XCTSkip("ffmpeg could not publish with \(encoder) (encoder missing?)") }

        let client = RTSPClient(silenceLimit: silenceLimit)
        return (client, URL(string: "rtsps://127.0.0.1:\(rtspsPort)/test")!)
    }

    /// Runs the main run loop until `condition` holds or the timeout passes —
    /// the client publishes its state on the main queue.
    private func pump(until condition: () -> Bool, timeout: TimeInterval) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if condition() { return true }
            RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        }
        return condition()
    }

    private static func path(of tool: String) -> String? {
        let candidates = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]
        for dir in candidates where FileManager.default.isExecutableFile(atPath: "\(dir)/\(tool)") {
            return "\(dir)/\(tool)"
        }
        return nil
    }

    @discardableResult
    private func run(_ tool: String, _ args: [String], environment: [String: String] = [:]) throws -> Process {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: try XCTUnwrap(Self.path(of: tool)))
        p.arguments = args
        p.environment = ProcessInfo.processInfo.environment.merging(environment) { $1 }
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try p.run()
        return p
    }

    private static func freePort() -> Int {
        let sock = socket(AF_INET, SOCK_STREAM, 0)
        defer { close(sock) }
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        addr.sin_port = 0
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.bind(sock, $0, len) } }
        _ = withUnsafeMutablePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(sock, $0, &len) } }
        return Int(UInt16(bigEndian: addr.sin_port))
    }

    private static func waitForPort(_ port: Int, timeout: TimeInterval) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            let sock = socket(AF_INET, SOCK_STREAM, 0)
            var addr = sockaddr_in()
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_addr.s_addr = inet_addr("127.0.0.1")
            addr.sin_port = in_port_t(port).bigEndian
            let ok = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.connect(sock, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) == 0
                }
            }
            close(sock)
            if ok { return true }
            Thread.sleep(forTimeInterval: 0.2)
        }
        return false
    }
}
