# Windows/Linux port — current state

Cross-platform .NET 10 + Avalonia reimplementation of the macOS QuickProtect
app, living in `dotnet/`. Work goes into `dev`, features and larger fixes by
pull request (see `CONTRIBUTING.md`); releases are tagged from `main`.

## Status

Shipping on all three channels:

- **Windows** since 1.3 (2026-08): Microsoft Store (paid MSIX, Store-signed
  and auto-updated) and the Inno Setup installer on GitHub releases (not
  code-signed, notify-only update check).
- **Linux** since 1.3.1 (2026-08): self-contained tarballs on GitHub
  releases (x64; arm64 from 1.4), with an AUR package (`quickprotect-bin`, `dotnet/installer/aur/`)
  prepared but not yet published to the AUR.

Feature parity with the macOS app is complete; the intentional differences and
the per-platform caveats (GNOME tray click behaviour, Wayland window placement,
portal-owned global hotkeys, the Hyprland overlay mode) are in `PARITY.md`.
1.5 adds multiple sites (several consoles in one grid) and snapshot
placeholders for tiles waiting on their first keyframe. 1.6 adds "Keep the
panel open" (issue #1), the header's bitrate readout and a retry for PTZ
commands that fail, on both apps.

## Architecture: the video engine (don't regress these)

Video is the macOS-style custom pipeline on top of FFmpeg 9.0:

- `App/Video/FfmpegEngine.cs` — loads the FFmpeg natives (bundled per RID by
  `scripts/get-ffmpeg.*`, pinned to a fixed BtbN build with SHA-256 checks;
  system libraries on Linux when the folder is absent). Logs FFmpeg
  warnings/errors to `video.log` in the config directory.
- `App/Video/VideoStreamClient.cs` — one thread per stream session:
  avformat/avcodec demux + decode → BGRA latest-frame buffer. First frame
  displays immediately; the last frame survives reconnects and URL switches;
  broken streams retry with backoff; quality switches hand over seamlessly to
  a second session. `Stop()` only signals — it never blocks the UI thread.
- `App/Video/VideoSurface.cs` — composited Avalonia control (WriteableBitmap):
  fit/fill + digital zoom applied via source rect at draw time. Video is
  ordinary Avalonia content, so it is clickable, gesture-capable, overlayable.
- `App/Video/VideoStreamCoordinator.cs` — one shared client per camera lens
  (macOS `RTSPClientManager` analog): desires per consumer, highest quality
  wins, upgrades immediate / downgrades 0.6 s delayed, new allocation created
  before the old is released, failed allocations retried with backoff, desires
  that change mid-switch re-resolved when the switch settles.
- **RTSPS**: `Core/Services/RtspTlsTunnel.cs` carries TLS + the certificate
  policy (FFmpeg plays plain `rtsp://127.0.0.1`). It pins under the configured
  controller identity (`ControllerAddress.PinKey`), the same pin the HTTPS API
  uses. Keep it — it IS the cert policy.

Audio: the engine decodes the stream's audio track (Opus/AAC) and renders it
through a platform sink — WASAPI shared mode via NAudio on Windows, ALSA via
libasound P/Invoke on Linux (video-only with a logged notice when
`libasound.so.2` is missing). Same rules as the Swift app: only the focused
stream and pinned windows are audio-active, muted by default, Mute (M) only
shown when the stream actually has audio.

## Certificate trust

System trust first (a publicly valid certificate for the host is accepted
without pinning), then trust-on-first-use pinning of the controller's
SubjectPublicKeyInfo SHA-256, keyed by `ControllerAddress.PinKey`. A changed
key is rejected and becomes a pending change (`ProtectService.CertificateChange`,
derived from the pin store): the panel shows a "Controller certificate changed"
card, pinned windows an overlay, and Settings → Connection lists it with both
fingerprints; each opens the review dialog, and "Trust new certificate" re-pins
and restarts the failed streams. Settings refreshes on every pin-store change.
The same policy, hash, key layout and flow are used by the macOS app.

## Connection changes and errors

Changing the controller address or API key calls
`ProtectService.RefetchForNewConnectionAsync`: it clears the old error, cancels
a fetch still talking to the old controller (a Test Connection fetch for the
new one is joined), drops a camera list that came from another connection and
fetches again. Failures are shown through `ControllerErrors` — catalog
messages (host not found, refused, unreachable, timed out, TLS, API key
rejected, busy, server error, unexpected/unreadable response) whose English
text is also the macOS catalog key, so both apps share the translations.
Unrecognised failures fall back to the exception text.

## Dev environment

- `dotnet build` + run has video natively on x64 and ARM64 (win-arm64 and
  linux-arm64 natives are fetched too).
- Run once per checkout: `powershell -File dotnet/scripts/get-ffmpeg.ps1`
  (Windows) or `dotnet/scripts/get-ffmpeg.sh` (Linux/macOS) — downloads the
  pinned BtbN LGPL-shared natives into gitignored `dotnet/native/` after
  verifying their checksums.
- Test flags: `--open-panel`, `--open-settings`, `--no-dismiss` (disables the
  popover's click-outside dismiss; REQUIRED for UI automation).
- Logs: `crash.log`, `video.log` in `%APPDATA%\QuickProtect`
  (`~/.config/QuickProtect` on Linux). Native crashes bypass crash.log — on
  Windows check the event log (`.NET Runtime` 1026). Stream URLs are never
  logged in full (the path is a bearer token).
- With `ShowInTaskbar=False`, `MainWindowHandle` is 0 — find the panel HWND by
  EnumWindows and raise with `SetWindowPos HWND_TOPMOST` (foreground lock
  blocks `SetForegroundWindow`).

## Build / test / package

```
cd dotnet
powershell -File scripts/get-ffmpeg.ps1        # once per checkout (Windows)
dotnet restore QuickProtect.sln --locked-mode  # what CI runs
dotnet format QuickProtect.sln --verify-no-changes
dotnet test QuickProtect.sln                   # warnings are errors, analyzers on
powershell -File scripts/package-windows.ps1   # → dist/QuickProtect-Setup-<v>-win-x64.exe
scripts/package-linux.sh [--rid <rid>]         # → dist/QuickProtect-<v>-<linux-x64|linux-arm64>.tar.gz
```

Every published build carries `LICENSE` and `THIRD-PARTY-NOTICES.txt` (FFmpeg
LGPL-2.1, FFmpeg.AutoGen LGPL-3.0, Avalonia/SkiaSharp/HarfBuzzSharp/NAudio/
Toolkit/Tmds.DBus MIT, Inter OFL, Skia and ANGLE BSD-3-Clause, HarfBuzz "Old
MIT"). The file lists versions: compare it with
`src/QuickProtect.App/packages.lock.json` after any package bump.
Bumping FFmpeg means updating the pinned tag + checksums in both
`get-ffmpeg.*` scripts, the FFmpeg.AutoGen package, and the notices file.

## Open follow-ups

- The FFmpeg pin is a BtbN end-of-month snapshot of the n9.0 branch
  (`autobuild-2026-10-31-12-59`, libavcodec 63) with FFmpeg.AutoGen 9.0.1.1.
  Bump both together every few months (tag + four checksums in
  `scripts/get-ffmpeg.*`, the package versions, THIRD-PARTY-NOTICES.txt) and
  run `dotnet test tests/QuickProtect.App.Tests` with an `ffmpeg` binary on
  PATH — it decodes a live RTSP test pattern through the engine.
- Test coverage: `tests/QuickProtect.App.Tests` covers the stream coordinator
  and client (with live-decode smoke tests), tile stop, the focus header
  layout, Settings' certificate section, catalog coverage and the Linux
  platform glue; `ConnectionChangeTests` drives `ProtectService` against a
  local fake controller, and `ClassicApiTests` drives its classic-API paths
  (login/session, PTZ moves, enrichment and its throttle, HTTP errors)
  against a scripted one (`ScriptedController`/`FakeProtectConsole`, linked
  into the App tests too). `MainViewModelTests` and `SettingsViewModelTests`
  (Settings, Layout, Onboarding) run the view models against a real
  `ProtectHub` on that console; their tile stream start/stop assertions only
  bite where the FFmpeg natives are loaded (without them a tile never
  starts, so the main `test` CI job checks the no-video path). Still
  untested: the bitrate readout's timer
  (no platform dispatcher headless; its samples are), pinned windows'
  view-model paths, and the views themselves.
- PTZ (both apps): moves are serialized and deduplicated against what the
  camera last accepted; a 401 re-logs in and resends once, a failed stop is
  retried once. Still open: logins aren't coalesced (enrichment, package
  snapshots and PTZ can each log in, and a failing one clears a session
  another just made), a failed login isn't backed off (every press tries
  again), and the macOS PTZ path has no tests (the .NET ones are in
  `ClassicApiTests`).
- Held-back dependencies (see the ignore list in `.github/dependabot.yml`):
  **NAudio 3** obsoletes `WasapiOut`, so `Video/AudioSink.cs` needs a port
  to `WasapiPlayerBuilder`, verified by listening on a Windows machine (2.4
  already made `BufferDuration` constructor-only; `AudioSink` passes it
  there). **Tmds.DBus.Protocol** stays at the version Avalonia.FreeDesktop
  asks for (0.94.1 as of Avalonia 12.2.2): the explicit reference overrides
  Avalonia's own D-Bus use (tray, portals) too.
- Dependabot NuGet PRs can fail CI with NU1004 when they touch a `src/`
  project: regenerate every lock file on the PR branch with
  `dotnet restore QuickProtect.sln --force-evaluate` (no `-r`) and commit.
- Avalonia 12.2.2 changed windowing and rendering code no test covers.
  Windows was checked on 2027-01-01 (ARM64 VM, one display) with simulated
  input and measurements against 12.1.6: no regression, and
  `MainWindow.OpenedAsWindow` still needs its reset. Nobody watched it: how
  smooth the wall monitor looks and flicker while resizing were only
  measured. Linux/Hyprland is still to be checked by hand before the next
  release: tooltips and menus, moving and resizing the panel, saved positions
  of pinned windows, the tray icon.
- Native Wayland (issue #4): branch `spike/avalonia-wayland` adds
  `Avalonia.Wayland` behind `QUICKPROTECT_WAYLAND=1` with
  `UseWaylandWithFallback()`. Untested on Linux; the checklist in the issue
  (tray, pinned-window placement, portal hotkey, fractional scaling, video
  throughput) decides whether it moves to `dev`. Hyprland's overlay mode is
  X11-specific and would need its own Wayland path.
- 1.6's "What's New" text is in `docs/APP_STORE_LISTINGS.md` (all seven
  languages, both stores) and in `macos/fastlane/metadata/`. Before 1.6 the
  tray icon (Avalonia 12.1.6 needs it attached to the application) was checked
  by hand on Windows and on Omarchy (Hyprland).
- AUR: `quickprotect-bin` is prepared (`installer/aur/`, at 1.6) but not yet
  pushed to the AUR; that needs the maintainer's AUR account and SSH key.
- `ubuntu-latest` is moving to a newer Ubuntu image; afterwards re-measure
  the Linux payload's glibc floor (Platform notes in PARITY.md say 2.27).
