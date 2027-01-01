import XCTest

/// Whose failure it is. The "server" is a socket that accepts and never
/// answers, so no session fails by itself while a test runs.
@MainActor
final class RTSPClientFailureTests: XCTestCase {

    private var listener: Int32 = -1
    private var url: URL!

    override func setUp() async throws {
        let sock = socket(AF_INET, SOCK_STREAM, 0)
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        var size = socklen_t(MemoryLayout<sockaddr_in>.size)
        let isListening = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(sock, $0, size) == 0 && listen(sock, 8) == 0 && getsockname(sock, $0, &size) == 0
            }
        }
        XCTAssertTrue(isListening)
        listener = sock
        url = URL(string: "rtsps://127.0.0.1:\(UInt16(bigEndian: addr.sin_port))/a")
    }

    override func tearDown() async throws { close(listener) }

    /// Lets the main queue deliver what the client published.
    private func deliver() async throws { try await Task.sleep(for: .milliseconds(100)) }

    private func failSession(of client: RTSPClient) {
        client.queue.sync { client.failConnection("lost") }
    }

    func testAFailureIsReportedOnceWithItsReason() async throws {
        let client = RTSPClient()
        client.connect(to: url)
        failSession(of: client)
        try await deliver()
        XCTAssertEqual(client.failures, 1)
        XCTAssertEqual(client.error, "lost")
        client.disconnect()
    }

    /// The same text twice is still two failures, or the second retry would
    /// never be scheduled.
    func testTheSameFailureAgainCounts() async throws {
        let client = RTSPClient()
        for count in 1...2 {
            client.connect(to: url)
            failSession(of: client)
            try await deliver()
            XCTAssertEqual(client.failures, count)
        }
        client.disconnect()
    }

    /// The old session's end arrives when the next one has been asked for.
    func testAReplacedSessionsFailureIsNotTheNewOnes() async throws {
        let client = RTSPClient()
        client.connect(to: url)
        failSession(of: client)
        client.connect(to: url)
        try await deliver()
        XCTAssertEqual(client.failures, 0)
        XCTAssertNil(client.error)
        client.disconnect()
    }

    func testAFailureJustBeforeADisconnectIsNone() async throws {
        let client = RTSPClient()
        client.connect(to: url)
        failSession(of: client)
        client.disconnect()
        try await deliver()
        XCTAssertEqual(client.failures, 0)
        XCTAssertNil(client.error)
    }

    func testAnInvalidAddressFails() async throws {
        let client = RTSPClient()
        client.connect(to: URL(string: "rtsps://127.0.0.1/no-port")!)
        try await deliver()
        XCTAssertEqual(client.failures, 1)
    }
}
