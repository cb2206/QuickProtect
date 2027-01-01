import SwiftUI

// MARK: - Camera links: on the console itself or at unifi.ui.com, per site.

/// Where "Open in Protect" leads, with one console-link field per site while
/// unifi.ui.com is chosen.
struct CameraLinksSection: View {
    @ObservedObject var settings: AppSettings

    @Environment(\.colorScheme) private var colorScheme
    private var palette: AuroraTokens.Palette { AuroraTokens.palette(for: colorScheme) }

    var body: some View {
        let usesPortal = settings.browserTarget == .unifiPortal
        AuroraSettingsSection(String(localized: "Camera links")) {
            AuroraSettingsRow(
                String(localized: "Open camera links in"),
                hint: String(localized: "Used by “Open in Protect” and when you double-click a camera."),
                isLast: !usesPortal,
                labelExpands: true
            ) {
                AuroraSegmented(
                    options: [
                        (String(localized: "Local address"), AppSettings.BrowserTarget.local),
                        (UnifiPortal.host, AppSettings.BrowserTarget.unifiPortal)
                    ],
                    selection: $settings.browserTarget
                )
            }
            if usesPortal {
                AuroraSettingsRow {
                    Text("Open your console at unifi.ui.com, copy the address from the browser and paste it here. Without a link, a site opens at its local address.")
                        .font(.system(size: 11))
                        .foregroundColor(palette.subtext)
                        .fixedSize(horizontal: false, vertical: true)
                }
                ForEach(settings.sites) { site in
                    ConsoleLinkRow(site: site, showsSiteName: settings.hasMultipleSites,
                                   isLast: site.id == settings.sites.last?.id)
                }
            }
        }
    }
}

private struct ConsoleLinkRow: View {
    @ObservedObject var site: ControllerSite
    let showsSiteName: Bool
    let isLast: Bool

    var body: some View {
        AuroraSettingsRow(showsSiteName ? site.displayName : String(localized: "Console link"), isLast: isLast) {
            VStack(alignment: .leading, spacing: 4) {
                PastableTextField(text: $site.consoleLink, placeholder: "https://\(UnifiPortal.host)/consoles/…")
                    .frame(width: 260)
                if site.hasUnusableConsoleLink {
                    Text("No console ID found in this link. It should look like unifi.ui.com/consoles/…")
                        .font(.system(size: 11))
                        .foregroundColor(.red)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
    }
}
