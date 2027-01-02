# QuickProtect

A lightweight macOS status bar app for viewing live camera feeds from one or more UniFi Protect controllers.

Click the camera icon in your menu bar to instantly see all your cameras in a resizable popover — no browser or UniFi Protect app needed.

<p>
  <a href="https://apps.apple.com/app/id6776899427"><img alt="Download QuickProtect on the App Store" src="https://developer.apple.com/assets/elements/badges/download-on-the-app-store.svg" height="52"></a>
</p>

**Looking for a signed binary?** [Download QuickProtect from the App Store](https://apps.apple.com/app/id6776899427) — sandboxed, auto-updating, and notarized by Apple. The [GitHub release](https://github.com/cb2206/QuickProtect/releases) DMG is not code-signed (see [Installing the GitHub build](#installing-the-github-build)).

**On Windows or Linux?** QuickProtect ships there too — Windows via the [Microsoft Store](https://apps.microsoft.com/detail/9n7q858g3tk5) or the installer (not code-signed) on [GitHub Releases](https://github.com/cb2206/QuickProtect/releases), Linux as a tarball on the same releases. See the [.NET/Avalonia port](../dotnet/README.md).

> This page describes the development version. What isn't in the downloads yet is listed under [Coming in the next release](../README.md#coming-in-the-next-release).

![QuickProtect](../docs/screenshots/appstore-1.png)

## Features

- **Live RTSP streaming** via a custom RTSP/RTP client built on Network.framework (no AVFoundation RTSP dependency)
- **Multiple sites** — add several UniFi consoles in Settings → Connection and show cameras from all of them in one grid and one layout profile; tiles carry a small site badge once more than one site exists, and a site that fails shows as a banner while the others keep streaming
- **H.265 (HEVC) and H.264** codec support, including multi-slice encoding (e.g. G4 Doorbell Pro)
- **Automatic aspect ratio detection** — wide cameras like the G6 180 display at their native ratio
- **All cameras at once** — the grid makes every camera as large as the panel allows, without cropping or scrolling (it scrolls only when there are too many to stay recognisable). The panel takes the grid's shape so no black bars remain; turn that off in Settings → General
- **Three layouts** — *Fit All Cameras* (default), *One Large Camera* (one camera big, the others beside or below it), and *Custom Sizes* (Small / Medium / Large per camera), chosen from the header or Settings → Cameras and saved per layout profile
- **Fullscreen grid** — press **F** or the header's expand button to fill the display with all cameras; move the pointer for the header, click a camera to enlarge it, **Escape** goes back a step
- **Wall monitor** — keep the fullscreen grid on a display of its own (header layout menu, or right-click the menu-bar icon); it keeps that display awake, comes back when the display is reconnected, and resumes at the next launch. **Escape** or **F** on the grid, the menu-bar icon, the hotkey or the same menu ends it; so does opening Settings when there is only one display
- **Activity highlights** — a camera with motion, a detected person, vehicle, animal or package, or a doorbell ring gets an outline and a symbol; turn that off in Settings → General
- **Detection alerts** — off until you turn them on per camera in Settings → Alerts, each with its own detection types; a notification with a still image opens that camera, and its button opens the recording in Protect. A camera whose tile is already in plain sight is only highlighted. Choose **Live video** instead of a notification and the camera opens in a small live window in a screen corner of your choice; it closes shortly after the detection ends. **Pause Alerts** is also in the menu-bar icon's right-click menu
- **Single-click focus** — click any camera to view it fullscreen within the popover
- **Display fullscreen** — press **F** or the expand button to fill your entire screen with a camera feed; press **F** or **Escape** to return
- **PTZ camera control** — pan and tilt PTZ cameras (e.g. G6 PTZ) with the arrow keys or the on-screen pad, and zoom with **I** / **O**; hold to move continuously, release to stop
- **Streams recover on their own** — a camera whose stream drops or goes silent is asked for again after a few seconds, and after sleep the cameras come back shortly after the network does
- **Pinned windows** — float any camera in a compact always-on-top window that keeps streaming while the popover is closed and reconnects on its own if its stream drops
- **Keep the panel open** — Settings → General → Camera panel: clicking elsewhere or switching apps no longer closes the popover; it floats above other windows (pinned cameras stay above it) unless you turn off *Always on top*, moves by its title bar, reopens where you left it, and closes with its close button, the menu-bar icon or the hotkey. Settings opens above it. Its cameras keep streaming while it's open
- **Quick start** — a tile still waiting for its stream's first keyframe shows a fresh snapshot from the console (dimmed, with a small spinner) until live video arrives; reopening the panel keeps the grid and streams instead of reloading them
- **Snapshots** — press **S** on a focused feed to copy a still to the clipboard or save it to a folder
- **Audio** — hear the focused camera (muted by default, **M** toggles)
- **Package camera** — doorbells with a second lens show it picture-in-picture; **C** swaps the two
- **Layout profiles** — save and switch between camera arrangements from the header
- **Zoom and pan** — pinch-to-zoom and two-finger pan on trackpad, scroll wheel zoom on mouse; pan is clamped to video edges
- **Fit or fill** — toggle a focused feed between fitting the whole image and filling the frame (crop to edges); the choice is remembered per camera
- **Double-click to open in Protect** — double-click any feed to open that camera's timeline in the UniFi Protect web UI (live picture, recordings and detections), at the console's local address or, if you prefer, at unifi.ui.com
- **Resizable camera feeds** — in the Custom Sizes layout, right-click any camera to set Small / Medium / Large sizing
- **Drag-and-drop reordering** — arrange cameras however you want
- **Hide cameras** — hide feeds you don't need via right-click or Settings
- **Resizable popover** — drag to resize; size is saved per display
- **Per-display layouts** — different camera arrangements and popover sizes on your laptop vs. external monitor
- **Global keyboard shortcut** — toggle the popover from anywhere, configurable in Settings
- **Light & dark themes** — follow the system appearance or pin Light/Dark, plus a choice of accent colors
- **Multilingual** — fully localized in English, German, French, Spanish, Dutch, Italian, and Brazilian Portuguese; follows your macOS language automatically
- **First-run onboarding** — a short guided setup walks you through connecting on first launch
- **Update notifications** — checks for updates on launch and daily, then points you to the latest GitHub release to download (it never auto-installs)
- **Launch at login** — optional, with a first-run prompt; toggle in Settings
- **Self-signed TLS support** — connects to controllers using self-signed certificates without system-wide trust changes; the controller's key is pinned on first use, and if it later changes the app stops, shows both keys, and lets you trust the new one after comparing
- **Credentials in the Keychain** — each site's API key and PTZ admin login are stored in the macOS Keychain, not in plaintext preferences
- **Remembers focused camera** — reopen the popover and it picks up where you left off
- **Closes on outside click** — click anywhere outside the popover to dismiss it

## Requirements

- macOS 13.0 or later (universal: Apple Silicon and Intel)
- One or more UniFi Protect controllers with the [Integration API](https://developers.ui.com/protect-api/) enabled
- An API key for each controller, created on that console (see [Setup](#setup))
- *(Optional, for PTZ)* A local admin account on each controller

## Install

Download the latest DMG from [GitHub Releases](https://github.com/cb2206/QuickProtect/releases), open it, and drag QuickProtect to Applications.

## Setup

1. Click the camera icon in the menu bar
2. Click the gear icon to open **Settings**
3. Enter your controller's **IP address** and **API key**
4. Click **Test Connection** to verify
5. Close settings — your cameras will appear in the popover

**Creating the API key.** Create it on the console itself, not at unifi.ui.com: open **UniFi Network → Integrations → Create New API Key** (on Network 9: Settings → Control Plane → Integrations) and copy the key right away — it's shown once. Keys from the unifi.ui.com cloud portal are rejected by the console with "API key rejected". The **?** next to the field in Settings shows the same path.

### More than one site

Settings → **Connection** lists your sites. Click **Add Site**, give it a name (shown on its tiles, e.g. "Cabin"), and enter that console's address and its own API key — every console issues its own keys, so one console's key doesn't work on another. The fields below the list (and the **PTZ** tab) edit the selected site.

- Cameras from all sites share the grid, the layout profiles, pinned windows and per-camera settings.
- A newly added site's cameras appear in the profile you're in when they first load; your other profiles get them hidden, so curated layouts don't grow. Add them there from a tile's right-click **Add Camera** menu.
- If one site is unreachable, a banner above the grid names it while the other sites keep streaming.
- **Remove Site…** deletes that site's API key and login from the Keychain.

### PTZ Setup (optional)

To control PTZ cameras (e.g. G6 PTZ) with arrow keys:

1. Create a local account on the console: in UniFi OS open **Admins & Users → Create New**, tick **Restrict to Local Access Only**, and give it a Protect role that can control cameras
2. Open **Settings** → **PTZ** (with several sites, pick the site first)
3. Enter that account's **username** and **password**
4. PTZ-capable cameras will show a directional icon (↔) on their name badge

> **Why separate credentials?** The Integration API (API key) handles streaming but does not support PTZ control. PTZ requires the classic Protect API which uses session-based authentication with a local admin account.

## Keyboard Shortcuts

| Key | Context | Action |
|-----|---------|--------|
| **F** / **Space** | Grid or focused camera | Toggle display fullscreen |
| **Escape** | Display fullscreen | Go back a step (enlarged camera → grid → popover) |
| **Escape** | Popover focus | Return to grid view |
| **S** | Focused camera | Snapshot (clipboard or folder, per Settings) |
| **M** | Focused camera with audio | Mute / unmute |
| **C** | Focused doorbell with PiP | Swap the main and package lens |
| **Arrow keys** | Focused PTZ camera | Pan and tilt (hold to move continuously) |
| **I** / **O** | Focused PTZ camera with zoom | Zoom in / out |
| Custom shortcut | Anywhere | Toggle popover (configurable in Settings) |

## Building from Source

The project uses [XcodeGen](https://github.com/yonaskolb/xcodegen) to generate the Xcode project. The quickest path is the repo script, which generates, builds, and launches in one go:

```bash
../scripts/macos/run.sh   # or scripts/macos/run.sh from the repo root
```

Or manually (run from this `macos/` directory):

```bash
# Install XcodeGen (if needed)
brew install xcodegen

# Generate the Xcode project
xcodegen generate

# Open in Xcode
open QuickProtect.xcodeproj
```

Alternatively, compile directly with `swiftc`:

```bash
swiftc \
  -sdk $(xcrun --show-sdk-path) \
  -target arm64-apple-macos13.0 \
  -framework AppKit -framework SwiftUI -framework AVFoundation \
  -framework CoreMedia -framework Network -framework Security \
  -framework Combine -framework Carbon -framework ServiceManagement \
  -o QuickProtect \
  QuickProtect/*.swift \
  QuickProtect/**/*.swift
```

> The `swiftc` path compiles code only and won't process the String Catalog, so a `swiftc` build runs in English. Use the Xcode/XcodeGen build for a localized app.

**Keychain prompts during development.** The Debug configuration signs ad-hoc, and every ad-hoc build has a new code hash, so macOS asks for access to the stored API key and credentials on each launch. `scripts/macos/build.sh` (and `run.sh`) avoid this by signing with an Apple Development certificate when the login keychain has one; click *Always Allow* once after switching and the prompts stop. Xcode does the same if you set the Debug signing identity to your development certificate locally (don't commit that).

## Localization

QuickProtect ships in English, German, French, Spanish, Dutch, Italian, and Brazilian Portuguese, and follows the system language automatically (set a per-app language in **System Settings → General → Language & Region**).

All UI strings live in a single String Catalog at `QuickProtect/Localizable.xcstrings`. The catalog is generated from `tools/gen_localizations.py`, which holds one dictionary per language plus plural rules and a parity check that every language covers the full key set — never edit the catalog by hand, the next run overwrites it. The connection-error messages (`_errors` block) share their English keys and translations with the .NET port:

```bash
python3 tools/gen_localizations.py   # regenerates QuickProtect/Localizable.xcstrings
```

To add or edit a translation, update the relevant dictionary in that script and re-run it (XcodeGen picks up new languages into `knownRegions` automatically; also add the language code to `CFBundleLocalizations` in `project.yml`). Localized App Store metadata for every language is kept in [`APP_STORE_LISTINGS.md`](../docs/APP_STORE_LISTINGS.md).

## Running Tests

```bash
xcodegen generate   # once per checkout (the .xcodeproj is not committed)
xcodebuild test -scheme QuickProtect -destination 'platform=macOS'
swiftlint lint --strict
```

The XCTest target covers RTP/RTSP parsing, H.264/H.265 NAL handling, AVCC conversion, SDP parsing, Camera model decoding (including PTZ feature flags), certificate pinning (policy state machine, SPKI fingerprints against openssl vectors, legacy-pin migration), controller address normalisation, `ProtectService` against a stubbed controller (camera list, 429 retry, quality ladder, stream release, connection changes, API-key whitespace), `ProtectHub` over two stubbed consoles (merging, per-site failures, routing, site removal), the site list and its migration from the single-controller settings, links into the Protect web UI (local and unifi.ui.com), connection-error messages and their translations, the stream-allocation ledger, stream recovery (watchdog, backoff, retries, sleep and wake), audio timing, `AppSettings` persistence and migrations, version comparison, grid layout and stream tiers, camera activity events, pinned-window geometry, the pinned window itself (restored frame, which clicks reach its buttons and which drag it, resizing, sleep and wake), hotkey management, and Aurora accent-color parsing and appearance settings. `RTSPClientIntegrationTests` plays a real RTSPS stream from a local mediamtx + ffmpeg (`brew install mediamtx ffmpeg`), including a server that closes or goes silent, and is skipped when those tools are missing.

## Diagnostics

- `defaults write com.cb.quickprotect QPDebugLogging -bool YES` turns on the
  RTSP/API debug log (`quickprotect_debug.log` in the app's temp directory;
  stream URLs are redacted to host:port). For a sandboxed build, whose
  container preferences and temp directory a shell can't reach, launch the
  binary with `QUICKPROTECT_DEBUG_LOG=1` instead — every line is then also
  written to stderr:
  `QUICKPROTECT_DEBUG_LOG=1 build/Debug/QuickProtect.app/Contents/MacOS/QuickProtect --open-panel 2> qp.log`
- `--open-panel` opens the camera panel right after launch (scripted runs;
  parity with the .NET port's flag).
- `--simulate-certificate-change` (Debug builds only) pins a key the
  controller can't present, so the next connection is rejected and the
  "Controller certificate changed" card and review dialog can be exercised.
  Trusting the "new" (real) key from the dialog restores a working pin.
- With the debug log on, the classic-API enrichment logs every camera's
  channel table (codec, resolution, enabled/RTSP flags). Adding
  `QUICKPROTECT_PROBE_CLASSIC=1` additionally logs each camera's full record
  (credential-like fields stripped) and DESCRIBEs its classic RTSPS alias
  stream for a few seconds, so a camera whose on-demand stream has no video
  can be compared against the controller's other path. Aliases and stream
  tokens are never written to the log.
- A tile that shows "Stream unavailable" prints the client's own reason under
  the Reconnect button — e.g. the controller answering DESCRIBE with audio
  tracks only, which means the controller itself is not receiving video from
  that camera.

## Installing the GitHub build

The GitHub build is not code-signed with an Apple Developer certificate (the App Store build is). When you first open it, macOS will block it with a message like *"QuickProtect can't be opened because Apple cannot check it for malicious software."* The release page carries a `SHA256SUMS` file to verify the download against.

To allow it:

1. Open **System Settings** → **Privacy & Security**
2. Scroll down to the **Security** section
3. You'll see *"QuickProtect" was blocked to protect your Mac* with an **Open Anyway** button
4. Click **Open Anyway** and confirm

You only need to do this once. After that, QuickProtect will open normally.

## Remote Access

UniFi Protect does not expose public cloud APIs for video streaming. The official remote method (WebRTC via protect.ui.com) has no public API for third-party apps. This means QuickProtect requires network access to your controller's local IP.

To use QuickProtect when you're away from home, connect to your home network first using a VPN:

### Option 1: Tailscale (Recommended)

[Tailscale](https://tailscale.com/) is a zero-config WireGuard VPN that creates a private network between your devices.

1. Install Tailscale on your Mac and on a device on your home network (e.g., your UniFi gateway, a Raspberry Pi, or any always-on machine)
2. Enable [subnet routing](https://tailscale.com/kb/1019/subnets) to expose your home LAN (e.g., `10.0.1.0/24`)
3. Connect to Tailscale on your Mac — your controller's local IP is now reachable
4. QuickProtect works as if you were at home

### Option 2: UniFi Teleport

If you have a UniFi Gateway, [Teleport](https://help.ui.com/hc/en-us/articles/5246403561495-UniFi-Gateway-Teleport-VPN) is a built-in WireGuard VPN:

1. In the UniFi console, go to **Settings** → **Teleport & VPN** → **Teleport**
2. Generate an invitation link and open it on your Mac (via the [WiFiman](https://apps.apple.com/app/wifiman/id1385561119) app)
3. Once connected, your controller's local IP is reachable
4. QuickProtect works as if you were at home

### Other VPNs

Any VPN solution that gives you access to your home LAN will work — WireGuard, OpenVPN, ZeroTier, etc. Just ensure the controller's IP is routable through the VPN tunnel.

## How It Works

QuickProtect connects to each configured UniFi Protect controller using the Integration API (`/proxy/protect/integration/v1/`), with one `ProtectService` per site; `ProtectHub` merges their camera lists and routes each stream, PTZ move and snapshot to the camera's own console. It authenticates with an API key and creates on-demand RTSP sessions for each camera. For PTZ control, it additionally authenticates with the classic Protect API using local admin credentials and sends continuous-velocity move commands via the `/cameras/{id}/move` endpoint (all zeros stops). The API key and PTZ admin credentials are stored in the macOS Keychain (an existing plaintext copy from an older version is migrated automatically on first launch).

Since macOS 13+ dropped AVFoundation support for RTSP URLs, QuickProtect includes a custom RTSP/RTP client that:

1. Opens a TLS connection via `NWConnection` and verifies the controller's certificate the same way the API does: system trust first, otherwise the key pinned on first use
2. Runs the RTSP state machine (OPTIONS → DESCRIBE → SETUP → PLAY)
3. Parses RTP interleaved framing and reassembles H.264/H.265 NAL units
4. Groups NAL units into access units using the RTP marker bit (required for multi-slice cameras like the G4 Doorbell Pro)
5. Feeds AVCC-formatted data into `AVSampleBufferDisplayLayer` for hardware-accelerated decoding
6. All RTP processing runs on a dedicated serial queue (~18% CPU for 6 simultaneous streams, 0% when popover is closed)

## License

Released under the [MIT License](../LICENSE) — Copyright (c) 2026 Christian Bartels.
