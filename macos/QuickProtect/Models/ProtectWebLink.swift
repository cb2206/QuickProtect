import Foundation

// MARK: - Links into the Protect web UI, on the console itself or at unifi.ui.com.

/// A page of the Protect web UI. The one place that knows their paths: they
/// aren't documented by Ubiquiti, and the same path is used below the console's
/// own address and below `unifi.ui.com/consoles/<id>/`.
enum ProtectWebPage {
    case dashboard
    /// This camera's recording timeline. It opens on the live picture, with
    /// the detections below it, so it is the page for "this camera" too.
    /// `start` asks for a moment in the past; the page ignoring it would show
    /// the live picture.
    case timeline(cameraID: String, start: Date? = nil)

    @MainActor
    var path: String {
        switch self {
        case .dashboard: return "protect"
        case .timeline(let id, let start):
            let query = start.map { "?start=\(Int($0.timeIntervalSince1970 * 1000))" } ?? ""
            return "protect/timelapse/\(ProtectService.pathSegment(id))\(query)"
        }
    }
}

/// Ubiquiti's cloud portal, which reaches a console by its console ID.
enum UnifiPortal {
    static let host = "unifi.ui.com"

    /// The console ID in what the user pasted: a portal link with anything
    /// after the ID, or the bare ID. The ID can carry a `:<number>` suffix,
    /// which belongs to it. Nil for anything else, such as the portal's start
    /// page, a local address or another website.
    static func consoleID(from raw: String) -> String? {
        let text = raw.trimmingCharacters(in: .whitespacesAndNewlines).prefix { $0 != "?" && $0 != "#" }
        let afterScheme = text.range(of: "://").map { text[$0.upperBound...] }
        let parts = (afterScheme ?? text).split(separator: "/")

        if let first = parts.first, first.lowercased() == host {
            guard let consoles = parts.firstIndex(where: { $0.lowercased() == "consoles" }),
                  consoles + 1 < parts.endIndex else { return nil }
            return validID(parts[consoles + 1])
        }
        guard afterScheme == nil, parts.count == 1, let id = validID(parts[0]),
              looksLikeBareID(id) else { return nil }
        return id
    }

    /// The portal link to a console.
    static func link(consoleID: String) -> String { "https://\(host)/consoles/\(consoleID)" }

    /// Nothing around a bare ID says what it is, so a host name, an IPv6
    /// address or a half-typed link must not pass for one: that would open a
    /// dead portal page instead of the local address. Assumes that IDs are long,
    /// contain digits and have at most one `:<number>` suffix; an ID this
    /// turns away still works as a full link.
    private static func looksLikeBareID(_ id: String) -> Bool {
        id.count >= 16 && id.contains(where: \.isNumber) && id.filter { $0 == ":" }.count <= 1
    }

    /// The ID goes into a URL path as it is, so only characters that need no
    /// escaping there are accepted.
    private static func validID(_ segment: Substring) -> String? {
        guard let id = String(segment).removingPercentEncoding,
              id.contains(where: { $0.isLetter || $0.isNumber }),
              id.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || ":-_".contains($0)) }) else { return nil }
        return id
    }
}

extension AppSettings {

    /// Where links into the Protect web UI lead.
    enum BrowserTarget: String, CaseIterable {
        case local
        case unifiPortal
    }

    /// The browser link to `page` on `site`, following `browserTarget`. A site
    /// without a console link uses its local address; nil if it has none.
    func protectURL(_ page: ProtectWebPage, on site: ControllerSite) -> URL? {
        if browserTarget == .unifiPortal, let console = site.consoleID {
            return URL(string: "\(UnifiPortal.link(consoleID: console))/\(page.path)")
        }
        guard let address = ControllerAddress.parse(site.ipAddress) else { return nil }
        return URL(string: "\(address.httpsBase)/\(page.path)")
    }

    /// The dashboard of the first site that has one to open, for when there is
    /// no camera to pick a console from.
    var protectDashboardURL: URL? {
        sites.lazy.compactMap { self.protectURL(.dashboard, on: $0) }.first
    }
}
