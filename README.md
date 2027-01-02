# QuickProtect

If you find QuickProtect useful, consider donating: [![Donate](https://img.shields.io/badge/Donate-PayPal-blue.svg)](https://paypal.me/cb2206)

A lightweight tray/menu-bar app for viewing live camera feeds from one or more UniFi Protect controllers — no browser or UniFi Protect app needed.

<p>
  <a href="https://apps.apple.com/app/id6776899427"><img alt="Download QuickProtect on the App Store" src="https://developer.apple.com/assets/elements/badges/download-on-the-app-store.svg" height="52"></a>
  <a href="https://apps.microsoft.com/detail/9n7q858g3tk5"><img alt="Get QuickProtect from the Microsoft Store" src="https://get.microsoft.com/images/en-us%20dark.svg" height="52"></a>
</p>

**Get QuickProtect**

- **macOS** — [Mac App Store](https://apps.apple.com/app/id6776899427) (signed, sandboxed, auto-updating) or the free DMG on [GitHub Releases](https://github.com/cb2206/QuickProtect/releases) (not code-signed)
- **Windows** — [Microsoft Store](https://apps.microsoft.com/detail/9n7q858g3tk5) (signed, auto-updating) or the free installer on [GitHub Releases](https://github.com/cb2206/QuickProtect/releases) (not code-signed)
- **Linux** — free self-contained x64 and arm64 tarballs on [GitHub Releases](https://github.com/cb2206/QuickProtect/releases) (AUR package `quickprotect-bin` coming)

<details name="screenshot" open>
<summary><strong>🖥 macOS</strong></summary>

![QuickProtect on macOS](docs/screenshots/appstore-1.png)

</details>

<details name="screenshot">
<summary><strong>🪟 Windows</strong></summary>

![QuickProtect on Windows](docs/screenshots/windows-store-en.png)

</details>

## Features

- **Live camera grid** — every camera on your controller in a resizable panel, streamed over RTSP/RTSPS (H.264 and H.265)
- **Multiple sites** — add several UniFi consoles (e.g. home and a second house) and mix their cameras in one grid and one layout profile; each tile shows a small site badge, and a site that's offline shows as a notice while the others keep streaming
- **Quick start** — while a live stream waits for its first keyframe, its tile shows a fresh snapshot instead of staying dark, and reopening the panel keeps the grid on screen
- **Focus view** — click a camera for a single-feed view with fullscreen, fit/fill, mute, and snapshots
- **PTZ control** — pan, tilt, and zoom PTZ cameras with the keyboard or on-screen controls
- **Pinned windows** — float individual cameras in always-on-top windows
- **Keep the panel open** — optionally the camera panel stays up as a movable window on top of the others, until you close it, instead of closing when you click elsewhere
- **Layout profiles** — per-profile camera visibility, size, and order (per-display on macOS)
- **Global hotkey** — open the camera panel from anywhere
- **Secondary-lens picture-in-picture** — e.g. the package camera on doorbells
- **Self-signed TLS support** — trust-on-first-use certificate pinning, no system-wide trust changes; if the controller's certificate changes, the app says so and lets you compare both keys before trusting the new one; credentials live in the OS keychain/secure store
- **Multilingual** — English, German, French, Spanish, Dutch, Italian, and Brazilian Portuguese
- **Quality of life** — first-run onboarding, launch at login, notify-only update checks, light/dark theming and accent colors, and a floating overlay mode on Hyprland (Linux)

The two implementations track each other feature-for-feature; the remaining platform differences are listed in [docs/PARITY.md](docs/PARITY.md).

## Coming in the next release

Already in the development version, not in the downloads yet:

- **Fit all cameras** — every camera visible at once, as large as the panel allows, in a window or fullscreen, or kept on a separate display as a wall monitor
- **Activity highlights** — cameras with motion, a detection or a doorbell ring stand out in the grid
- **Detection alerts** *(macOS)* — a notification with a still image when a camera you choose sees a person, vehicle, animal or package, notices motion, hears something, or its doorbell rings; click it to open that camera. Or let a small live window open in a screen corner instead, which closes by itself
- **Always on top** *(macOS)* — turn it off and a kept-open panel behaves like an ordinary window that others can cover
- **Full domain names** *(macOS)* — connect to a controller by a name like `nvr.example.com`, also with its self-signed certificate
- **Camera links to unifi.ui.com** (macOS) — “Open in Protect” can open the UniFi cloud portal instead of the console's local address, with a link for each site, and now lands on the camera's timeline: live picture, recordings and detections on one page
- **Streams that recover** *(macOS; Windows and Linux already retry)* — a camera whose stream drops or freezes reconnects by itself, and after sleep the cameras come back shortly after the network does; on macOS also when the app starts before the network is up
- **Fix** — no more PTZ controls on third-party cameras that can't move
- **Fix** *(macOS)* — pinned windows keep their size and place, also after unpinning, and their buttons react to the first click

## Repository layout

This repo hosts two independent implementations that share behavior, not code:

| Folder | What it is |
|---|---|
| [`macos/`](macos/) | The original macOS menu-bar app — Swift/SwiftUI/AppKit with a custom RTSP/RTP client. Ships on the [App Store](https://apps.apple.com/app/id6776899427) and as a DMG (not code-signed) on [GitHub Releases](https://github.com/cb2206/QuickProtect/releases). |
| [`dotnet/`](dotnet/) | The Windows & Linux port — one .NET 10 + Avalonia codebase for both platforms, with a custom FFmpeg video engine. Ships on the Microsoft Store, as an installer (not code-signed) on [GitHub Releases](https://github.com/cb2206/QuickProtect/releases), and (since 1.3.1) as Linux tarballs — x64, plus arm64 since 1.4 — on the same releases. |
| [`docs/`](docs/) | Cross-platform docs: [feature parity](docs/PARITY.md) between the two implementations, [privacy policy](docs/PRIVACY.md), App Store listings, screenshots. |
| [`scripts/`](scripts/) | Per-platform build & run entry points (see below). |

Each implementation has its own README with features, setup, and architecture details: [macOS](macos/README.md) · [Windows/Linux](dotnet/README.md).

## Build & run

Each platform has a `build` script (compile only) and a `run` script (compile, replace any running instance, launch):

```bash
# macOS (requires Xcode + XcodeGen)
scripts/macos/build.sh
scripts/macos/run.sh

# Linux (requires .NET 10 SDK; FFmpeg natives via dotnet/scripts/get-ffmpeg.sh)
scripts/linux/build.sh
scripts/linux/run.sh
```

```powershell
# Windows (requires .NET 10 SDK)
scripts\windows\build.ps1
scripts\windows\run.ps1
```

## Contributing

Bug reports, ideas and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) explains how: branch from `dev`, and keep each pull request to one topic.

## License

Released under the [MIT License](LICENSE) — Copyright (c) 2026 Christian Bartels.
