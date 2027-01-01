import XCTest

/// Links into the Protect web UI: reading the console ID out of what the user
/// pasted, the links per site for both targets, and how the ID is stored.
@MainActor
final class ProtectWebLinkTests: XCTestCase {

    private final class InMemorySecretStore: SecretStoring {
        var values: [String: String] = [:]
        func get(_ account: String) -> String? { values[account] }
        func set(_ value: String, account: String) -> Bool { values[account] = value; return true }
        func remove(_ account: String) -> Bool { values.removeValue(forKey: account) != nil }
    }

    private var suiteName: String!
    private var defaults: UserDefaults!
    private var secrets: InMemorySecretStore!

    override func setUp() async throws {
        try await MainActor.run {
            suiteName = "com.cb.quickprotect.linktests.\(UUID().uuidString)"
            defaults = try XCTUnwrap(UserDefaults(suiteName: suiteName))
            secrets = InMemorySecretStore()
        }
    }

    override func tearDown() async throws {
        await MainActor.run { defaults.removePersistentDomain(forName: suiteName) }
    }

    private func makeSettings() -> AppSettings { AppSettings(defaults: defaults, secrets: secrets) }

    /// Two sites: Home at 10.0.0.1 and Cabin at 10.0.0.2, without console links.
    private func makeTwoSites() -> (settings: AppSettings, home: ControllerSite, cabin: ControllerSite) {
        let settings = makeSettings()
        let home = settings.sites[0]
        home.name = "Home"
        home.ipAddress = "10.0.0.1"
        let cabin = settings.addSite(name: "Cabin")
        cabin.ipAddress = "10.0.0.2"
        return (settings, home, cabin)
    }

    private var storedList: [[String: String]]? {
        defaults.array(forKey: AppSettings.Keys.sites) as? [[String: String]]
    }

    // MARK: - Parsing

    func testConsoleIDFromPortalLinks() {
        let links = [
            "https://unifi.ui.com/consoles/ABC123:98765",
            "https://unifi.ui.com/consoles/ABC123:98765/",
            "https://unifi.ui.com/consoles/ABC123:98765/protect/dashboard/all/sidepanel/device/cam1",
            "https://unifi.ui.com/consoles/ABC123:98765/network/default/dashboard?tab=1#top",
            "https://unifi.ui.com/consoles/ABC123:98765?from=consoles/other",
            "https://unifi.ui.com/consoles/ABC123%3A98765/protect",
            "  HTTPS://UniFi.UI.com/Consoles/ABC123:98765/protect \n",
            "unifi.ui.com/consoles/ABC123:98765/protect/has space",
        ]
        for link in links {
            XCTAssertEqual(UnifiPortal.consoleID(from: link), "ABC123:98765", link)
        }
    }

    func testBareConsoleID() {
        XCTAssertEqual(UnifiPortal.consoleID(from: " ABCDEF0123456789:98765\n"), "ABCDEF0123456789:98765")
        XCTAssertEqual(UnifiPortal.consoleID(from: "ABCDEF0123456789/"), "ABCDEF0123456789")
        XCTAssertEqual(UnifiPortal.consoleID(from: "00000000-1111-2222-3333-444444444444"),
                       "00000000-1111-2222-3333-444444444444")
    }

    func testAnythingElseHoldsNoConsoleID() {
        let inputs = [
            "", "   ", "/", ":", "--", "?x", "https://",
            "https://unifi.ui.com", "https://unifi.ui.com/", "unifi.ui.com",
            "https://unifi.ui.com/consoles", "https://unifi.ui.com/consoles/",
            "https://unifi.ui.com/consoles//", "https://unifi.ui.com/consoles/?a=b",
            "https://unifi.ui.com/settings/ABC123",
            "https://unifi.ui.com/consoles/ABC%2F..%2F123/protect",
            "https://unifi.ui.com/consoles/ABC 123/protect",
            "https://unifi.ui.com/consoles/ABC%/protect",
            // Another website's ID would mean nothing at unifi.ui.com.
            "https://example.com/consoles/ABC123",
            "https://unifi.ui.com.example.com/consoles/ABC123",
            "https://10.0.0.1/protect/dashboard", "10.0.0.1", "console.local",
            "two words", "ABCDEF0123456789/protect", "Künsole-0123456789",
            // Host names, IPv6 addresses and links still being typed.
            "localhost", "unifi", "udm:8443", "h", "https:", "dream-machine-at-home",
            "fd00::1", "2001:db8:1234:5678:9abc:def0:1234:5678",
        ]
        for input in inputs {
            XCTAssertNil(UnifiPortal.consoleID(from: input), input)
        }
    }

    // MARK: - Links

    func testLocalLinksAreTheDefault() {
        let (settings, home, _) = makeTwoSites()
        home.consoleLink = "https://unifi.ui.com/consoles/HOME1:1"
        XCTAssertEqual(settings.browserTarget, .local)
        XCTAssertEqual(settings.protectURL(.dashboard, on: home)?.absoluteString, "https://10.0.0.1/protect")
        XCTAssertEqual(settings.protectURL(.timeline(cameraID: "cam1"), on: home)?.absoluteString,
                       "https://10.0.0.1/protect/timelapse/cam1")
    }

    func testEachSiteOpensOnItsOwnConsole() {
        let (settings, home, cabin) = makeTwoSites()
        settings.browserTarget = .unifiPortal
        home.consoleLink = "https://unifi.ui.com/consoles/HOME1:1/protect/dashboard"
        cabin.consoleLink = "ABCDEF0123456789:2"
        XCTAssertEqual(settings.protectURL(.dashboard, on: home)?.absoluteString,
                       "https://unifi.ui.com/consoles/HOME1:1/protect")
        XCTAssertEqual(settings.protectURL(.timeline(cameraID: "cam1"), on: home)?.absoluteString,
                       "https://unifi.ui.com/consoles/HOME1:1/protect/timelapse/cam1")
        XCTAssertEqual(settings.protectURL(.timeline(cameraID: "cam2"), on: cabin)?.absoluteString,
                       "https://unifi.ui.com/consoles/ABCDEF0123456789:2/protect/timelapse/cam2")
    }

    /// An alert's recording button.
    func testATimelineLinkCanCarryAStartTime() {
        let (settings, home, _) = makeTwoSites()
        home.consoleLink = "https://unifi.ui.com/consoles/HOME1:1"
        let page = ProtectWebPage.timeline(cameraID: "cam1", start: Date(timeIntervalSince1970: 1_700_000_000.25))
        XCTAssertEqual(settings.protectURL(page, on: home)?.absoluteString,
                       "https://10.0.0.1/protect/timelapse/cam1?start=1700000000250")
        settings.browserTarget = .unifiPortal
        XCTAssertEqual(settings.protectURL(page, on: home)?.absoluteString,
                       "https://unifi.ui.com/consoles/HOME1:1/protect/timelapse/cam1?start=1700000000250")
    }

    func testASiteWithoutAUsableConsoleLinkOpensLocally() {
        let (settings, home, cabin) = makeTwoSites()
        settings.browserTarget = .unifiPortal
        home.consoleLink = "https://unifi.ui.com/consoles/HOME1:1"
        for link in ["", "  ", "https://unifi.ui.com", "cabin-console", "https://example.com/consoles/ABC123"] {
            cabin.consoleLink = link
            XCTAssertEqual(settings.protectURL(.timeline(cameraID: "cam2"), on: cabin)?.absoluteString,
                           "https://10.0.0.2/protect/timelapse/cam2", link)
        }
        XCTAssertTrue(cabin.hasUnusableConsoleLink)
        cabin.consoleLink = " "
        XCTAssertFalse(cabin.hasUnusableConsoleLink, "an empty field is not a mistake")
    }

    func testLocalLinksNormaliseTheAddress() {
        let (settings, home, _) = makeTwoSites()
        for (address, url) in [(" https://10.0.0.1:8443/protect/ ", "https://10.0.0.1:8443/protect"),
                               ("[fd00::1]", "https://[fd00::1]/protect")] {
            home.ipAddress = address
            XCTAssertEqual(settings.protectURL(.dashboard, on: home)?.absoluteString, url)
        }
        home.ipAddress = ""
        XCTAssertNil(settings.protectURL(.dashboard, on: home))
    }

    func testCameraIDsStayOnePathSegment() {
        let (settings, home, _) = makeTwoSites()
        XCTAssertEqual(settings.protectURL(.timeline(cameraID: "a/b?c#d e"), on: home)?.absoluteString,
                       "https://10.0.0.1/protect/timelapse/a%2Fb%3Fc%23d%20e")
    }

    func testDashboardLinkUsesTheFirstSiteThatHasOne() {
        let (settings, home, cabin) = makeTwoSites()
        cabin.consoleLink = "https://unifi.ui.com/consoles/CABIN2:2"
        settings.browserTarget = .unifiPortal
        XCTAssertEqual(settings.protectDashboardURL?.absoluteString, "https://10.0.0.1/protect",
                       "the first site's own address, not the second site's console")
        home.ipAddress = ""
        XCTAssertEqual(settings.protectDashboardURL?.absoluteString, "https://unifi.ui.com/consoles/CABIN2:2/protect")
        settings.removeSite(id: cabin.id)
        XCTAssertNil(settings.protectDashboardURL)
    }

    // MARK: - Storage

    func testTargetAndConsoleIDsSurviveARestart() throws {
        let (settings, home, cabin) = makeTwoSites()
        settings.browserTarget = .unifiPortal
        home.consoleLink = "https://unifi.ui.com/consoles/HOME1:1/protect/dashboard?x=1"
        cabin.consoleLink = "ABCDEF0123456789:2"

        let reloaded = makeSettings()
        XCTAssertEqual(reloaded.browserTarget, .unifiPortal)
        XCTAssertEqual(reloaded.sites.map(\.consoleID), ["HOME1:1", "ABCDEF0123456789:2"])
        XCTAssertEqual(storedList?.map { $0["consoleID"] }, ["HOME1:1", "ABCDEF0123456789:2"], "only the ID is stored")
        XCTAssertEqual(reloaded.sites[0].consoleLink, "https://unifi.ui.com/consoles/HOME1:1")
        XCTAssertFalse(secrets.values.values.contains { $0.contains("HOME1") }, "not a secret")

        reloaded.sites[0].consoleLink = ""
        XCTAssertEqual(makeSettings().sites.map(\.consoleID), [nil, "ABCDEF0123456789:2"])
    }

    func testUnknownStoredTargetFallsBackToLocal() {
        defaults.set("somethingNewer", forKey: AppSettings.Keys.browserTarget)
        XCTAssertEqual(makeSettings().browserTarget, .local)
    }

    /// A version without console links reads the list as `[[String: String]]`
    /// with id, name and address, and writes back only those.
    func testStoredSiteListSurvivesADowngradeAndBack() throws {
        // `settings` has to stay alive: it is what saves the list.
        let (settings, home, cabin) = makeTwoSites()
        home.consoleLink = "https://unifi.ui.com/consoles/HOME1:1"
        cabin.consoleLink = "not a console"
        XCTAssertEqual(settings.sites.count, 2)

        let stored = try XCTUnwrap(storedList, "the older version's cast must keep working")
        XCTAssertEqual(stored, [
            ["id": ControllerSite.legacyID, "name": "Home", "address": "10.0.0.1", "consoleID": "HOME1:1"],
            // Without a console ID the entry is exactly what older versions write.
            ["id": cabin.id, "name": "Cabin", "address": "10.0.0.2"],
        ])
        XCTAssertEqual(defaults.string(forKey: AppSettings.Keys.ipAddress), "10.0.0.1")

        defaults.set(stored.map { $0.filter { ["id", "name", "address"].contains($0.key) } },
                     forKey: AppSettings.Keys.sites)
        let upgradedAgain = makeSettings()
        XCTAssertEqual(upgradedAgain.sites.map(\.displayName), ["Home", "Cabin"])
        XCTAssertEqual(upgradedAgain.sites.map(\.consoleID), [nil, nil])
    }
}
