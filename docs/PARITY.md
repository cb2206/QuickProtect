# Feature parity roadmap

Tracks the macOS QuickProtect feature set (`macos/`) against the .NET/Avalonia
port (`dotnet/`).

## ✅ Done

- **Tray agent shell** — `TrayIcon` + menu (Open / Settings / Quit), no startup window.
  `App.axaml.cs` is the analog of `AppDelegate`.
- **Camera panel as tray popover** — chromeless window anchored to the tray corner,
  click-outside dismiss (our own popups/windows don't count as outside; a tray click
  right after an auto-hide toggles closed), Esc dismisses, header doubles as the
  drag handle, per-profile size persistence.
- **Live video via the custom FFmpeg engine** — the macOS-style pipeline:
  libavformat/libavcodec demux + decode per stream (`Video/VideoStreamClient`),
  hardware-accelerated where the platform offers it (D3D11VA on Windows, VAAPI
  on Linux — the VideoToolbox analog; falls back to software per stream via
  `get_format` negotiation), frames composited by `Video/VideoSurface` as
  ordinary Avalonia content, copied once from the decode buffer straight into
  the locked bitmap (video is clickable, gesture-capable, overlayable — no
  native child windows).
  `Video/VideoStreamCoordinator` shares one client per camera lens across
  grid/focus/pinned views: focus adopts the running grid stream instantly and
  upgrades quality seamlessly — the old session keeps painting while the new
  one warms up, taking over at its first decoded frame (both sides: .NET
  `VideoStreamClient` generations, macOS `RTSPClient.switchStream` handover
  child); panel open connects in a 90 ms cascade. Native binaries per RID incl. **win-arm64**
  (`scripts/get-ffmpeg.ps1`); RTSPS rides `RtspTlsTunnel` (Core) — a 127.0.0.1
  listener piping bytes over TLS with the same TOFU pinning as the API (FFmpeg
  gets plain rtsp; keep the tunnel, it carries the certificate policy).
- **UniFi Protect API** (`ProtectService`) — Integration API (list cameras,
  create/delete `rtsps-stream`, quality fallback ladder) and classic cookie API
  (login, PTZ continuous moves, PTZ/zoom capability enrichment).
- **TOFU certificate pinning** (`CertificateTrust`) end-to-end: HTTPS via
  `HttpClientHandler`, video via the tunnel's `SslStream` callback, with the
  "trust new certificate" Settings flow. A changed certificate is a state
  derived from the pin store (`ProtectService.CertificateChange`), shown as a
  "Controller certificate changed" card in the panel and an overlay on pinned
  windows, each opening the review dialog (both keys, Cancel is the default);
  trusting restarts failed streams at once. Settings' certificate section
  refreshes on every pin-store change, so a trust or rejection elsewhere shows
  up there while it is open; fingerprints wrap at 16 bytes per line.
- **Controller change** — editing the controller address or API key refetches
  on its own (macOS debounces the typing): the old error clears, a fetch still
  talking to the old controller is cancelled (a Test Connection fetch for the
  new one is joined), a camera list from another connection is dropped rather
  than left on screen, and pinned windows reconnect against the new
  controller. A focused camera that leaves the list ends focus and fullscreen.
- **Connection errors** — a failed fetch maps to a catalog message
  (`ControllerErrors` on both sides, same English keys and translations): host
  not found, refused, unreachable, timed out, TLS failure, invalid address,
  API key rejected (401/403), busy (429), server error (5xx), unexpected or
  unreadable response. Anything else falls back to the error's own text.
- **Settings window** — sidebar-sectioned like the macOS `SettingsView`
  (General / Connection / PTZ / Cameras / Shortcuts / Updates) with the Aurora
  card look (caption + label/control rows + hairlines) and a live
  Connected/Disconnected header badge (classic-API-aware on the PTZ section).
  General: launch-at-login, language picker, appearance (auto/light/dark),
  accent color (7 presets, applied live), default quality, focus-controls
  toggle, snapshot destination (clipboard/folder + picker). Connection: IP +
  API key (reveal toggle), test with inline result, trust-new-certificate flow.
  PTZ: classic credentials (reveal toggle) + its own login test. Shortcuts:
  hotkey recorder + read-only in-app shortcut reference. Updates: version,
  check button, release banner, About card (license/GitHub). Everything
  auto-applies — no Save button (credentials commit on focus loss).
- **Persistence** — `JsonFilePreferences` (≈ UserDefaults) + `ISecretStore`
  (DPAPI on Windows; libsecret via `secret-tool` on Linux, 0600-file fallback).
- **Layout profiles** — create/rename/delete, per-camera show/hide, size,
  reorder (Settings list **and** in-grid drag-to-reorder with persistence).
- **Focus view** — instant entry (adopts the grid stream, quality upgrades
  seamlessly), fit/fill, snapshot (S), fullscreen (F), click to return,
  double-click opens in Protect (both also beside a letterboxed picture and for
  a camera without one), overlay chrome/PTZ pad/hints/PiP like
  AuroraFocusOverlay.
- **Digital zoom + pan** — 1–8× (`DigitalZoom` in Core, unit-tested):
  Ctrl+scroll or `+`/`−` zoom, `0` resets, scroll or drag pans (arrows on
  non-PTZ cameras, Shift+arrows on PTZ), zoom badge in the top bar.
- **Grid tile context menu** — View fullscreen, Open in Protect, Pin/Unpin,
  Size (S/M/L + reset), Stream quality (default + tiers), Add Camera (hidden
  cameras), Hide this camera.
- **Header toolbar** — status pill, profile switcher + Save Current View as
  New Profile (name prompt), search, refresh, settings gear, quit.
- **Fullscreen HUD** — chrome auto-hides after 3s idle in fullscreen, wakes on
  input (pointer wake-up via a global cursor poll on Windows; keys wake it
  everywhere).
- **PTZ control** — d-pad + zoom pill (pointer hold), keyboard (arrows, I/O),
  continuous-velocity moves with the macOS quick-tap **minimum burst** (0.25s,
  `PtzBurstTimer` in Core, unit-tested).
- **Pinned always-on-top windows** — borderless, top-most, draggable, aspect-locked
  resize, frame persistence, restore-on-launch, independent pinned allocation.
  A camera pinned again reopens where its window was last
  (`unifi.pinnedLastFrames`, as on macOS), pulled back onto a display if it
  would hang over an edge or its display is gone
  (`PinnedWindowManager`).
  The controller shares one allocation per camera + quality between the panel
  and a pin, so both apps release through a ledger (`StreamAllocationLedger`,
  unit-tested on both sides): no DELETE while the other owner holds the key or
  a creation for it is in flight; a release racing a creation is sent only if
  that creation fails.
- **Snapshots** — clipboard (Win32 CF_DIB+PNG / wl-copy / xclip / osascript) or
  folder, honoring the destination setting; captures the latest decoded frame
  straight from the video engine.
- **Secondary-lens PiP** — package-camera side panel in focus with a **swap**
  button that exchanges playback between the lenses in place (no re-allocation);
  optional per-camera PiP on the grid tile too (default off — an extra server
  stream per tile), both behind per-doorbell toggles in Settings → Cameras,
  matching the macOS `secondaryLensRow`.
  A classic-API `package-snapshot` JPEG bridges the stream's keyframe wait (the
  2 fps package lens joins mid-GOP, so the first paintable IDR can be many
  seconds out) — shown until the first decoded frame, like macOS.
- **Audio playback** — the engine decodes the stream's audio track (Opus/AAC)
  and renders it through a platform sink: WASAPI shared mode via NAudio on
  Windows, ALSA via libasound P/Invoke on Linux (video-only with a logged
  notice when `libasound.so.2` is missing). macOS parity: only the focused stream and pinned windows
  are audio-active (the grid never plays), output is muted by default behind
  the global speaker preference, pinned windows start muted with a
  window-local toggle, and the Mute (M) control appears only when the stream
  actually has audio. Mute flushes queued PCM so it takes effect immediately.
- **Onboarding** — 3-step wizard (Connect → PTZ → All set).
- **Global hotkey** — native `RegisterHotKey` on Windows; XDG Desktop Portal
  `GlobalShortcuts` on Linux (see the platform note below for the
  compositor-owned-binding caveats).
- **Update checker** — notify-only GitHub releases poll + Settings banner.
  Both platforms only announce a release that carries an asset for the running
  OS (`.dmg` / `-win` / `-linux` in the asset name — the naming convention is a
  de facto API; see `UpdateAssets.swift` and `UpdateChecker.HasAsset`). The
  .NET side detects externally-updated installs (`AppDistribution`: MSIX
  package identity, `FLATPAK_ID`, `SNAP`) and keeps the updater idle there,
  mirroring the macOS `_MASReceipt` guard.
- **Theming** — light/auto/dark via Avalonia theme variants with the full Aurora
  token palette (23 semantic Qp* tokens per variant); video surfaces (grid tiles,
  focus, pinned windows) stay pinned dark exactly like macOS; accent-derived
  brushes update live.
- **Localization** — 7 languages (en/de/fr/es/nl/it/pt-BR) from the macOS String
  Catalog; `Loc` helper + `{loc:Loc}` markup extension; OS culture detection +
  Settings language picker.
- **Graceful degradation** — if the FFmpeg natives can't load (and no matching
  system FFmpeg exists), the app runs without video and tiles show a notice
  instead of crashing.
- **Diagnostics** — `crash.log` (fatal), `video.log` (FFmpeg warnings/errors,
  truncated per session); `--open-panel` / `--no-dismiss` flags for testing.
- **Windows installer** — Inno Setup (`installer/QuickProtect.iss`) via
  `scripts/package-windows.ps1`, 7 wizard languages. An update and an uninstall
  both close the running app first, through Windows' Restart Manager; the
  uninstaller removes nothing before the app has ended. CI installs, updates
  (also from the released 1.6) and uninstalls it for real
  (`scripts/test-installer.ps1`).
- **Stream keep-alive on panel close** — hiding the panel defers stream
  teardown by a configurable grace (Settings → Connection: Off/5/10/30/60 s,
  default 10 s) so a quick reopen re-attaches to the still-connected streams
  instantly; covers the secondary (package-lens) PiP stream too.
  `App.PanelClosed` / `PanelOpened` / `TeardownStreamsNow` mirror the macOS
  `scheduleStreamTeardown` / `teardownStreamsNow`; the grace is flushed
  immediately on quit and on IP/API-key changes (see Controller change).
- **Decode pause during the grace** — kept-alive streams stop feeding packets
  to the FFmpeg decoder while hidden and buffer the compressed GOP since the
  latest keyframe (`PausedGopBuffer` in Core, unit-tested, 8 MB/camera cap);
  reopen burst-decodes it to land on the live picture, or holds the last frame
  until the stream's next keyframe when nothing replayable was buffered.
  Configurable via the "Pause decoding while closed" switch, shown only when
  the grace is > 0 (default on).
- **Controller rate-limit hardening** — the pure rules live in
  `ControllerRequestPolicy` (Core, unit-tested like macOS): camera-list fetch
  coalescing + 3 s throttle (user-initiated refreshes bypass it),
  PTZ-enrichment throttle (5 min, credential changes re-enrich), quality-ladder
  abort on 429/5xx, one silent camera-list retry after a 429, and a stream
  POST that completes after the panel closed releases its allocation instead
  of leaking it server-side.
- **Stream startup** — the controller often starts a fresh RTSP session just
  after a keyframe, so a tile waits up to a whole GOP before it can paint
  (~1 s at 30 fps, ~2 s on a 15 fps G6 180). A tile still dark 400 ms after
  its stream request fetches an Integration API snapshot
  (`ProtectService.FetchCameraSnapshotAsync`, one attempt, no retry so the
  open burst keeps its limiter budget) and shows it dimmed with a corner
  spinner until the first decoded frame; fast tiles never ask. The snapshot
  also replaces a stale last frame on a reopen after the keep-alive expired.
  A refresh in flight never tears down tiles already on screen: .NET always
  diffed them in place (`MainViewModel.RebuildTiles`, header progress bar
  only); macOS gained it in 1.5, where every panel open used to swap in the
  loading card and restart every stream. Each client logs
  `first frame — playing` per camera for startup timing.

- **Multiple sites** — `ControllerSite` (Core) per console with per-site
  secret-store accounts (the first site keeps the legacy `unifi.apiKey` …
  names and mirrors its address to `unifi.ipAddress`, so a downgrade still
  finds it); one `ProtectService` per site, merged by `ProtectHub`
  (`IStreamAllocator` too, so the stream coordinator routes by camera).
  Camera ids stay the layout key. A new site's first cameras are hidden in
  every profile but the active one; a failing site is a line in the panel's
  error banner (with the site name) while the others stream, and the
  certificate card only blocks when no site delivers cameras. Site badge on
  tiles and "Name · Site" in the focus header / pinned windows when 2+ sites
  exist; Add Camera menu grouped by site; search matches site names; the
  RTSPS tunnel pins each stream under its own site's identity. Settings:
  site list with Add/Remove (confirmation), per-site name/address/key and
  PTZ login, credential "?" help (flyout on click, tooltip on hover), and a
  duplicate-console check on Test Connection.

- **Keep the panel open** (issue #1) — Settings → General → Camera panel,
  `keepPanelOpen` / `KeepPanelOpen` (same `unifi.keepPanelOpen` key). The
  popover dismissals stop (macOS: the global click monitor and the app-switch
  observer; here: `Deactivated` and the Windows foreground hook, checked per
  event so the switch applies to an open panel). Closing and moving: macOS
  already has a title bar with the close button; here the header shows the ✕
  (as in the Hyprland overlay) and is the drag handle as always. The panel
  reopens where it was left, pulled back onto a screen that still exists
  (`PanelPlacement.restoredOrigin` / `MainWindow.RestorablePosition`, here
  within the screen's working area); the spot is saved as it changes, not
  only on close (the Hyprland overlay keeps its own save-on-hide and
  restores against the full screen bounds). Hyprland's overlay mode
  already behaves this way, so the row is hidden there. Streams keep running
  for as long as the panel is open, which the setting's hint says.

- **Always on top** — a switch for the kept-open panel, shown while "Keep the
  panel open" is on; on by default, `unifi.panelAlwaysOnTop`. On: macOS lowers
  the level from `.popUpMenu` to `.floating` (a long-lived window shouldn't
  cover other apps' menus), pinned windows stay above it (`.popUpMenu + 1`),
  and Settings opens at the panel's level instead of closing it; here the panel
  is `Topmost` like the pinned windows, so whichever was clicked last is in
  front, and Settings is `Topmost` with it. Off: an ordinary window others can
  cover, and the tray icon or hotkey brings a covered one forward instead of
  closing it (`MainWindow.OnTop.cs`; how each system tells that it is covered
  is in the platform notes). While "Keep the panel open" is on, a wall monitor
  stays on top either way. Hidden in Hyprland's overlay mode, like the row above
  it.

- **Camera links at unifi.ui.com** — Settings → Connection → Camera links:
  `unifi.browserTarget` (local address by default) and, while unifi.ui.com is
  chosen, one console link per site, stored as `consoleID` in the site-list
  entry. A full link or the bare ID works; a site without one uses its local
  address. All links come from `AppSettings` with the page paths and the parsing
  in `ProtectWebLink` (Swift and Core).

- **"Open in Protect" opens the camera's timeline** — `protect/timelapse/<camera>`
  (live picture, recordings and detections on one page) at either address, from
  the menu and on double-click. `ProtectWebPage.Timeline` also takes a moment
  (`?start=`, for alerts); whether Protect jumps to it is not yet confirmed.

- **Camera overview** (built and tried on Linux, and on Windows with one display;
  see Pending for the rest):
  - *Grid layouts* per profile — Fit All Cameras (default), One Large Camera,
    Custom Sizes. `GridLayout` (Core) is the port of `GridLayout.swift` with its
    tests; the view model places tiles on a canvas (`MainViewModel.LayoutTiles`).
    Profiles that mix sizes stay on Custom Sizes; the mode is settled once every
    site has delivered its cameras.
  - *Panel shape* — `PanelShape` (Core) and `MainWindow.Shape.cs`. The size the
    user gave the panel is kept apart from the size it has, and only the former
    is saved, so the panel doesn't shrink a little with every change.
  - *Fullscreen grid* — F, Space or the header button; header and pointer hide
    when idle; Esc goes back one step (`MainWindow.Fullscreen.cs`).
  - *Auto quality by tile size* — `GridQuality` (Core). Switches wait 800 ms and
    then take turns 250 ms apart. Where macOS has `StreamTiers`, the existing
    `VideoStreamCoordinator` does the work: a quality the camera lacks is asked
    for once, a superseded request releases the allocation it got, and a failed
    switch is retried.
  - *Motion* — the macOS curves and durations (`Motion`). Tiles glide to another
    arrangement but follow a resize at once (`CameraCanvas`); a camera grows out
    of its tile and shrinks back into it (`MainWindow.Motion.cs`, a third video
    surface between the grid and the focus view, which are one view on macOS);
    the panel eases into the grid's shape; header, HUD and the first picture
    fade (`Fade`). Dragging a camera rearranges the grid live. Different on
    purpose: the way into and out of fullscreen is the window manager's to
    animate; and off Hyprland a panel that has to move while it changes shape
    (a popover in its corner) jumps, because size and position don't reach the
    screen together there.
  - *One Large Camera* keeps the large tile the largest whatever the pictures'
    shapes; macOS only prefers such an arrangement.
  - *Wall monitor* — `WallMonitorController` and `MainWindow.WallMonitor.cs`.
  - *Activity highlights* — `CameraActivity`/`ActivityFeed` (Core), one
    `subscribe/events` socket per site through the same HTTP client, and with it
    the same certificate pinning, as the API calls. Open only while a grid shows.

- **Detection alerts** — per camera Off, Notification or Live video plus its own
  detection types; one alert per event, none for a camera whose highlighted tile
  is in plain sight; Pause Alerts in Settings and the tray menu.
  - *Rules and feed* (Core) — `AlertCoordinator`, `LiveAlertRules`,
    `AppSettings.Alerts` and what `ActivityFeed`/`ActivityTracker` gained for it
    on macOS, with the macOS tests. The feed runs with the panel closed for the
    sites with an alerting camera (`ProtectHub.WatchForAlerts`).
  - *Notifications* — `IAlertNotifier`; no new dependency, still plain `net10.0`.
    Windows: toasts through the WinRT API called directly (`WindowsToasts`),
    under an identity registered per user (installer build; the uninstaller
    removes it) or the package's own (MSIX). A click opens a link of the app's
    own scheme, so it also works when the app isn't running; a second copy hands
    it over (`AlertLinkChannel`). Linux, tarball and AUR alike:
    `org.freedesktop.Notifications` over the session bus; clicks only work
    while the app runs.
  - *Live video* — `LiveAlertManager`; the window is a `PinnedCameraWindow` in
    an alert role (`LiveAlertWindow`): at most four, stacked in the chosen corner,
    closing by themselves, never saved as pinned. It opens without taking the
    keyboard focus.

## Pending

Nothing is missing on Linux, though the camera overview has only been run
on Hyprland; its GNOME and KDE paths (a window-manager resize, placing the wall
monitor by position) are untried. There nothing tells the app when a window-manager
resize ends, so the panel may take the grid's shape during a pause of more than
0.7 s in the drag. Alerts are untried there as well: the live windows, the
check which workspace is shown (`X11Desktop`) and whether a click on a
notification brings the panel in front. Windows still needs:

- **Wall monitor with a second display** — verified on Windows with one display
  only (2026-12-26). Untried: filling a second display, also at another scale;
  suspending when it is unplugged and coming back with it; two equal monitors
  side by side (told apart by device path, covered by tests only).
- **Activity highlights on Windows** — not yet seen on real motion there.
- **Pinned windows at another scaling and the fullscreen grid with "Always on
  top" off** — not yet tried by hand there.
- **Detection alerts on a Windows desktop** — CI shows a real toast to the system
  and finds it in the notification centre; that it pops up with its picture, the
  click on it, the Store package, and that a live window leaves the focus alone
  have to be seen on a real desktop.

## Intentional differences from macOS

| Topic | macOS | This port | Why |
|---|---|---|---|
| Profile rename/delete in header menu | header profile menu | Settings → Cameras | header has switcher + save-as-new; full management lives in Settings |
| About tab | separate sidebar tab | About card on the Updates section | six sections fit the window; split it out if it grows |
| Panel anchor | popover under the menu-bar item (top) | popover at the tray corner (bottom-right) | Windows/Linux tray convention |
| Lost stream (connection closed or failed, RTSP 404 because another client deleted the allocation, no video for 15 s, failed POST) | grid tiles, the package lens and pinned windows release the allocation, show the failure (the package lens its spinner) and POST a fresh URL after 5 s doubling to 60 s. Tiles start over at 5 s only after 30 s of picture, pinned windows once a frame paints. Tiles take turns (0.15 s apart) and retry only while the panel is open, a camera listed as offline included, since the list may be old; Reconnect asks at once | the client first retries its URL, after 0.5 s doubling to 5 s. After 3 attempts in a row without any video (not opened, or silent for 15 s) the coordinator POSTs the same quality again, without a DELETE, then after 5 s doubling to 60 s. Both start over only after 30 s of picture, for tiles and pinned windows alike. What the coordinator asks for by itself takes turns (0.15 s apart). The last picture is dimmed until there is a new one, with the reason on it if there is one | the FFmpeg client retries its URL on its own, so it needs the re-POST to escape a deleted URL; a DELETE would end the stream of everybody else on that URL. macOS `RTSPClient` never retries a URL, so the first error is the failure signal. Only video counts against the 15 s: a controller that lost a camera's video may go on sending its audio |
| Sleep and wake | streams and event feeds end before sleep; they start again when a display is on (not in a dark wake). The open panel keeps its tiles and asks each console for its camera list (1 s doubling to 10 s) until it answers, then starts that site's streams | the same, on the notices of logind (Linux) and `PowerRegisterSuspendResumeNotification` (Windows), see `IPowerSignal`; without them the retries above apply. Pinned windows and the live window of an alert get their console asked with the panel closed too. Streams start again on waking, whether or not a display is on | macOS wakes by itself many times a night, with the display off |
| Console can't be reached (app started before the network was up, console away) | asked again by itself while the panel is open, 1 s doubling to 30 s; with the panel closed only for a pinned window that can't be restored yet or a camera with alerts that no site has listed, to 60 s. The error stays on screen meanwhile. A rejected key or changed certificate waits for the user | the same, except that the wait grows to 10 s only while the panel is open | an address is only used once its field loses focus, so there is no half-typed one to spare. Whoever has the panel open waits for the picture, and one small request every 10 s costs a console nothing |
| Header status pill | counts the online cameras, always green | a camera whose stream is lost doesn't count until its picture is back, and the pill is orange meanwhile, or while a console can't be reached | "5 streams · 0 kbps" in green during an outage says the opposite of what the tiles say |
| Per-display panel size | per-profile **and** per-display | per-profile | multi-monitor display identity is less stable off macOS; revisit if needed |
| Cameras tab with several sites | one section per site | one list, each row labelled with its site | the list's ▲/▼ reorder works on the whole profile order; sections would split it |
| Site connection change | refetch after typing settles (800 ms debounce) | refetch when the field loses focus | fields commit on focus loss here, as for every other setting |
| Fullscreen grid with "Always on top" off | stays in front | other windows can cover it, like any fullscreen window | the same rule as for the panel; the tray icon or hotkey brings it back |
| A notification's sound | the system's alert sound, under its notification settings | Windows: the same. Linux: the notification service's sound, or a chime of the app's own where the service plays none | a Linux app can't tell whether "Do not disturb" is on, so that chime can still be heard then |
| Notifications switched off in the system | said in Settings, with a button to the system's setting | the same on Windows; on Linux only a missing notification service can be told | the Linux notification service doesn't say |
| Display for the live windows of alerts | the one with the keyboard focus | Hyprland: the focused one; elsewhere the primary one | where Windows shows its own notifications |
| Live windows under a Wayland desktop | — | the app runs through XWayland, where it may place windows: Hyprland keeps the corner and shows them on every workspace. A desktop that decides itself where windows go shows them there instead; they still close by themselves | a native Wayland app couldn't choose a position at all |
| Keeping the streams of floating windows apart | each window makes its own requests, counted in the ledger | a camera's floating windows share one claim in `VideoStreamCoordinator`, which also sees the request of a closed window through | the coordinator was there already |
| Wall monitor's display | matched by its display UUID | matched by its connector on Linux, by its monitor device path on Windows | the one name X11 and Hyprland share; Windows' own names are the same for equal monitors, or missing |

## Platform notes (Linux)

- Video needs the FFmpeg 9.0 natives (`scripts/get-ffmpeg.sh`, fetched into
  gitignored `native/`) or a matching system FFmpeg (9.x / `libavcodec.so.63`).
- **glibc 2.27+** (Ubuntu 18.04 / Debian 10 / RHEL 8 and newer), measured on
  the published payload. Two things land on exactly 2.27: SkiaSharp 3's
  `libSkiaSharp.so` (Avalonia 12 raised it from 2.17) and .NET 10's
  `libcoreclr.so`. Everything that drops off is already EOL, and the FFmpeg 9
  requirement above is the stricter constraint in practice.
  `libfontconfig.so.1` is still the only linked system dependency beyond libc.
- The rtsps TLS tunnel works unchanged on Linux (pure .NET sockets).
- Tray icons need StatusNotifierItem/appindicator support (GNOME may need an
  extension) — without a tray, add a `--open-panel` desktop entry as fallback.
- **Tray left-click opens the menu on GNOME, not the panel** (verified on
  Ubuntu 26.04, 2026-08-10): our SNI item is correct (`ItemIsMenu=false`,
  `Activate` exported and working — verified via a direct DBus call), but
  GNOME's `ubuntu-appindicators` extension by design opens the menu on single
  left-click for any icon that has a menu; **double left-click** calls
  `Activate` (opens the panel), middle-click sends `SecondaryActivate`.
  Not fixable app-side: an icon with no menu gets *no* single-click action at
  all under that extension, so keep the menu (first item "Open QuickProtect"
  is the mitigation). KDE Plasma follows the SNI spec — left-click activates
  there, matching Windows.
- A double-click on the tray icon or the app's icon opens the panel like a single
  one: clicks within the system's double-click time after it appears are dropped
  (`MainWindow.DropSecondClick`). Otherwise the second one enlarged the camera under
  the pointer, which Hyprland moves into the middle of a newly focused window.
  Nor does it close the panel through the tray icon, except on Windows without
  "Keep the panel open": there the taskbar click dismisses it first.
- Wayland ignores absolute window positioning: the popover anchor and pinned
  window restore degrade to compositor placement; X11 behaves. Pinned windows
  reopen in their place on Hyprland, which opens them on the focused display
  first (`PinnedWindowManager.SettleOnHyprland`; tried on 0.57 with two virtual
  displays, also at 100 % beside 200 %). Not if two pinned cameras have the same
  name: Hyprland tells our windows apart by title only, so they stay on the
  focused display. sway keeps only the size.
- **"Always on top" switched off: the focus decides whether the panel is
  covered.** Through XWayland the app doesn't see the Wayland windows in front of
  it. So the tray icon closes the panel while it has the focus, or lost it less
  than 2 s ago (opening the tray menu takes the focus too), and otherwise brings
  it forward, also if it was in plain sight. A second click then closes it.
  A panel on top that stayed on another GNOME or KDE workspace is closed by the
  first click and opens with the second. Tried on sway; GNOME and KDE are untried.
- **Hyprland / Omarchy: overlay mode** (`Platform/Hyprland.cs`, verified on
  Hyprland 0.56 / Omarchy 2026-09-26). With `follow_mouse = 1` the pointer
  crossing a tiled window on its way from the bar focuses that window, so the
  focus-loss dismissal hid the panel before it could be clicked — and neither
  the app nor Hyprland's event socket can tell hover focus from a click. When
  `HYPRLAND_INSTANCE_SIGNATURE` is set, the panel is instead an overlay, the
  way Omarchy presents 1Password:
  - floats (X11 utility window type — no user window rule needed), centered on
    the focused monitor below the bar, and takes keyboard focus via IPC
    (Hyprland ignores X11 activation requests);
  - no focus-loss dismissal; closes via tray icon, hotkey, Escape, a header ✕
    shown only in this mode, SUPER+W, or switching workspace (`workspacev2`);
  - Settings floats centered too; pinned camera windows float and are pinned
    to all workspaces (macOS `canJoinAllSpaces` parity), titled with the camera
    name so they can be told apart from the panel.
  - popups (menus, dropdowns) render inside their window
    (`X11PlatformOptions.OverlayPopups`): a separate popup window reaching
    past the panel lost focus to the window beneath once the pointer crossed
    onto it, which dismissed the menu and ended with Hyprland closing the panel.
  - position: the panel opens on the display that has the focus, the one the
    user is at, and where it was last left *there*; centered on a display it
    was never arranged on. One display can be out of sight (a virtual one for
    remote access), so a place on another one doesn't count. Places are kept
    per display name and from that display's own corner, because its origin
    shifts as others come and go (`AppSettings.PanelPositionOn`). If the focus
    moves on before the window is mapped, it is moved over IPC
    (`MainWindow.BringToDisplay`). A place is saved on hide only once the user
    has moved or resized the panel; one pulled back from an edge keeps the spot
    it was left at.
  - open on another display than the focused one: the tray icon, the hotkey and
    starting the app again bring the panel over instead of closing it unseen,
    and so does opening a camera from an alert; the next click on the icon
    closes the panel. Fullscreen
    and the wall monitor aren't brought over: a click on the icon closes them, as
    before, and an alert's camera is shown where they are.
  - live windows of alerts: one moved to a display at another scaling can change
    its own size. Where scalings differ, only dragging the window's edges sets
    the width of later ones, not resizing with Hyprland's keys.
  - drawing scale: each display's own, as Hyprland has it, in every window
    (`LinuxDisplayScaling`). `GDK_SCALE` is one whole number for all displays
    (Omarchy sets 2), so the panel used to be far too large on a display at
    125 % beside one at 200 %, and a bit too large on a single one at 160 %.
    Avalonia reads the scales once, at launch: on a display that is connected or
    rescaled later, text and buttons have the right size after a restart. A
    scale set for the app itself (`AVALONIA_GLOBAL_SCALE_FACTOR` and the like)
    still counts for all displays.
    Without `GDK_SCALE` the app is still drawn at 100 % everywhere. Pinned
    windows save their size in the app's units: where the two scales differed,
    they are smaller once after the update.
    Avalonia goes by the display X11 has at a window's top left corner, so the
    panel can't stay past the left edge where X11 has a display of another scale
    there (it comes back to the edge), and Settings is placed before it opens.
    Known limit: exactly on the edge the corner counts for both displays, and
    Avalonia takes the smaller scale. The panel, Settings and pinned windows
    keep a pixel clear of it, but fullscreen and the wall monitor can't: on a display that follows
    one of a smaller scale in Hyprland's list, their labels have that smaller size.
  - size: equally large on every display, in Hyprland's logical pixels. Up to
    1.6 the size was saved in the app's own units: on a display where the two
    scales differed, the panel has another size once after the update. It is
    never larger than the free area of the display
    it is on, or the rest would show on the next one. The size the user chose
    is kept and comes back on a display with room for it, unless they resize
    the panel in between. Which display that is, Hyprland says (`MainWindow.CurrentScreen`).
  - resizing: Hyprland ignores an XWayland client's `_NET_WM_MOVERESIZE`, so
    the edge grips run the drag themselves — pointer from Hyprland's
    `cursorpos`, frame applied as ordinary size/position requests (which it
    honors for floating windows). SUPER + right-drag works too.
  - camera overview (verified on Hyprland 0.57 with two virtual displays of
    different scale, 2026-12-25):
    - Hyprland doesn't keep the position of a *new* X11 window that is on
      another display than the focused one, and leaving fullscreen can put the
      window back elsewhere, so the panel asks for its position once more
      (`MainWindow.ExpectPosition`). Avalonia's `Position` still returns the old
      place until X11 has answered a move, so it can't tell what was asked for.
    - It converts later moves with the scale and origin of the display the
      window is *on*, so an X11 client can't move itself to a display of
      another scale. The wall monitor is moved over IPC
      (`Hyprland.MoveToMonitor`), and Hyprland's own client list decides
      whether it got there: a fullscreen request made before the window is
      mapped is dropped without the window ever learning of it.
    - A workspace switch closes the panel, but neither the fullscreen grid nor
      the wall monitor: they keep their workspace and are there again when the
      user comes back.
    - Omarchy closes every window right before logout or shutdown. A wall
      monitor closed by the window manager is therefore remembered for 20 s
      before the mode ends, so it resumes at the next login while SUPER+W still
      ends it.
    - A wall monitor the user picks gets the keyboard, and its display the focus
      before the window opens: a panel that had been shown before, mapped on the
      focused display and then moved, was seen to get no keys, Escape included
      (Hyprland 0.57.2 doesn't always renew X11's input focus). One that resumes at
      launch or comes back with its display doesn't take it from the window in
      use; it gets it once the pointer has been on it.
  - global hotkey: Hyprland registers portal shortcuts but never assigns keys,
    so the app writes the bind itself (`Platform/HyprlandShortcutConfig.cs`):
    it owns `~/.config/hypr/quickprotect.lua` (`quickprotect.conf` for a
    hyprlang config), rewritten on every hotkey change and binding the
    recorded combo to `quickprotect:toggle-panel`; the user's `hyprland.lua`
    gets one `pcall(dofile, …)` line (`source = …` in `hyprland.conf`), added
    once. Hyprland reloads only when the file's content changed.
  Omarchy's bar tucks new tray items behind its drawer chevron; pin the
  `QuickProtect` item (tray settings, or `"pinned": ["QuickProtect"]` on the
  `omarchy.tray` entry in `~/.config/omarchy/shell.json`) to keep it visible.
- **Wall monitor, keeping the display awake**: `org.freedesktop.ScreenSaver.Inhibit`,
  which GNOME, KDE, hypridle and Omarchy's shell provide. Without such a
  service the log says so and the display may go to sleep.
- Global hotkey (implemented 2026-08-10, verified on Ubuntu 26.04 GNOME
  Wayland): `PortalGlobalHotkey` binds through the XDG Desktop Portal
  `org.freedesktop.portal.GlobalShortcuts` interface (GNOME 45+ and KDE
  Plasma 5.27+, Wayland and X11 alike). Caveats, all inherent to the portal
  model where the **compositor owns the binding**:
  - The first BindShortcuts per app shows a system consent dialog; on GNOME
    the user picks the actual combo *in that dialog* — the in-app recorded
    combo is only a `preferred_trigger` hint, so the effective binding can
    differ from what the app's Shortcuts settings display (the granted
    trigger is logged: `[Hotkey] bound via portal: …`). KDE honors the hint
    without a dialog.
  - GNOME remembers the grant: relaunching rebinds silently (verified).
  - Environments without the portal (bare X11 window managers) log
    `[Hotkey] portal GlobalShortcuts unavailable` and stay a no-op; an
    `XGrabKey` fallback remains possible if anyone asks for it.
- Snapshot-to-clipboard shells out to `wl-copy` or `xclip` (best-effort).
- Audio needs `libasound.so.2` (ALSA); when missing (or PipeWire/Pulse lacks the
  ALSA compat layer) streams play video-only with a logged notice.

## Platform notes (Windows)

Verified on Windows 11 with one display, 2026-12-26:

- **Wall monitor, keeping the display awake**: `SetThreadExecutionState(ES_CONTINUOUS
  | ES_DISPLAY_REQUIRED)` on a thread that lives as long as the request
  (`WindowsDisplayRequest`). Checked by the system-wide
  execution state while it is up, after it ends and after the app is killed;
  `powercfg /requests` needs an elevated prompt and wasn't run.
- **Display identity**: `Screen.DisplayName` can be empty, and doesn't
  tell equal monitors apart. The setting stores the monitor's device path from
  `QueryDisplayConfig` (`WindowsDisplays`), which names the model and the
  connector; it stays the same through a change of resolution and a restart.
  The menus still show the name.
- **Panel out of sight**: with "Always on top" switched off, `WindowsCover` goes
  through the windows in front of the panel and checks whether they hide all of
  it; while any strip shows, the tray icon closes the panel, as on macOS
  (`occlusionState`). Always-on-top, click-through, minimized and cloaked windows
  don't count, and a strip behind the taskbar isn't in sight. With the switch on
  or off, a minimized panel comes back too, and for one left behind on another
  virtual desktop Windows switches to that desktop; on macOS the panel is on
  every desktop. Tried on Windows 11 on 2027-01-01, except for the other desktop
  with the switch on.
- **Resizing**: Windows runs the drag and reports its start and end
  (`WM_ENTERSIZEMOVE`, `WM_EXITSIZEMOVE`; `WindowsSizeMove`). The panel is shaped
  and saved only afterwards.
- **Hidden while fullscreen**: such a window reports fullscreen again when it is
  next shown, although it has its normal size (Avalonia 12.1.6, and still
  12.2.2, checked 2027-01-01 with the reset disabled). The panel resets that
  (`MainWindow.OpenedAsWindow`).

## Distribution

- **Windows** (shipped with 1.3, 2026-08): paid = Microsoft Store as MSIX under
  a company account (the Store signs and auto-updates it) — the listing is live
  at <https://apps.microsoft.com/detail/9n7q858g3tk5>; free = the Inno Setup
  installer from `scripts/package-windows.ps1` on GitHub releases
  (not code-signed, like the macOS DMG, so SmartScreen warns on first run). No
  winget listing — the Store is the auto-updating channel. One release tag per
  version carries all OS assets:
  `QuickProtect-<ver>.dmg` / `QuickProtect-Setup-<ver>-win-x64.exe` /
  `QuickProtect-<ver>-linux-x64.tar.gz` / `QuickProtect-<ver>-linux-arm64.tar.gz`.
  MSIX packaging: `scripts/package-msix.ps1` +
  `installer/msix/AppxManifest.xml` (committed tile assets); the Partner Center
  identity/publisher values are supplied at package time. Two container
  behaviours are handled in code: `%APPDATA%` writes are redirected by Windows
  (no change needed), and launch-at-login moves from the `Run` key — virtualised
  away in a package — to the manifest's `windows.startupTask`, which the
  Settings UI surfaces as a pointer to Windows' own switch.
- **Linux** (decided 2026-08, ships with 1.3.1): GitHub-release tarballs
  (`scripts/package-linux.sh --rid linux-x64|linux-arm64`, self-contained with
  the FFmpeg 9.0 natives bundled, plus a .desktop template + icon) with the in-app
  notify-only update check, and an AUR package (`quickprotect-bin`,
  `installer/aur/PKGBUILD`, consumes the tarball). Linux is free-only — there
  is no viable paid Linux store, and unlike winget on Windows the frictionless
  free channel cannibalizes nothing here. **Flathub is out**: its 2026-05-29
  policy rejects new submissions with AI-generated/AI-assisted code (a
  discretionary carve-out for "mature, well-maintained projects" exists — ask
  Flathub first if this is ever revisited; a rejected submission risks a ban).
  Snap and AppImage were skipped deliberately (confinement pain / no audience
  gain over the tarball); revisit only if users ask.
- **Release artifacts** are built by `.github/workflows/release.yml` on a
  `v<version>` tag push: after both test suites pass, DMG (ad-hoc signed,
  universal, macos-15 with Xcode 16.4) + Inno Setup exe (windows-latest) +
  Linux x64 and arm64 tarballs (ubuntu-latest) plus a `SHA256SUMS` file, attached to a
  **draft** release after checking the tag matches both version sources.
  Publishing the draft is manual — that's the moment existing installs get
  update-notified. `workflow_dispatch` builds the same artifacts from any
  branch without releasing. The FFmpeg natives come from a pinned BtbN build
  with SHA-256 checks (`dotnet/scripts/get-ffmpeg.*`); every build ships
  `THIRD-PARTY-NOTICES.txt`. Store submissions stay manual (fastlane on a
  Mac / Partner Center).
