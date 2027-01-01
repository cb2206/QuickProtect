import SwiftUI
import AVFoundation
import AppKit

// MARK: - Stream lifecycle: primary stream, quality switching, secondary lens.

extension CameraCell {

    // MARK: - Stream lifecycle

    /// `force` skips the "already playing" shortcut — required right after a
    /// `disconnect()`, whose `hasFrame = false` lands asynchronously on the RTSP
    /// queue, so a synchronous reconnect would otherwise see a stale `true` and
    /// bail without connecting (e.g. an auto camera staying low on focus).
    /// `keepLastFrame` holds the current frame on the display layer through the
    /// reconnect (a quality switch) instead of flashing grey.
    /// `trigger` says what the attempt may cost and whom it may contradict.
    func startStream(force: Bool = false, keepLastFrame: Bool = false, trigger: StreamTrigger = .view) {
        switch rules.start(trigger, force: force, isAsking: streamRequest.isRunning) {
        case .keepPlaying:
            mode = .playing
            return
        case .alreadyAsking:
            preservingFrame = false
            return
        case .wait:
            primaryRetry.cancel()
            preservingFrame = false
            mode = isOnline ? .connecting : .failed
            return
        case .takeTurn:
            preservingFrame = false
            mode = .failed
            // Keeps a turn that is already scheduled.
            schedulePrimaryRetry(reason: "listed as offline")
            return
        case .ask(let quietly):
            primaryRetry.cancel()
            mode = quietly ? .failed : .connecting
        }

        let quality = desiredPrimaryQuality
        tiers.connect(to: quality)

        // Stagger connects by grid position so tiles light up as a calm
        // top-left → bottom-right cascade rather than a random scatter. Cap the
        // delay so large grids don't leave the last tiles waiting too long.
        // A retry has already waited for its turn, a click shouldn't.
        let stagger = trigger == .view ? UInt64(min(loadOrder, 12)) * 90_000_000 : 0

        if trigger == .retry {
            // No snapshot: with many tiles retrying it would double the requests.
            streamPlaceholderTask?.cancel()
            streamPlaceholderTask = nil
            rtspClient.placeholderImage = nil
        } else if !keepLastFrame {
            scheduleStreamPlaceholder(after: stagger)
        }

        streamRequest.start(after: .nanoseconds(stagger)) {
            await service.createRtspStreamURL(for: camera, quality: quality.apiValue)
        } report: { stream in
            guard let stream else {
                streamFailed(reason: nil)
                return
            }
            guard !service.streamHold(for: camera).isHeld else {
                service.releaseStream(for: camera.id, quality: stream.quality)
                return
            }

            // Track the quality the server actually served (a fallback may differ
            // from what we asked for) so the next switch releases the right key.
            tiers.connected(requested: quality, served: StreamQuality(rawValue: stream.quality) ?? quality)
            rtspClient.connect(to: stream.url, pinKey: service.controllerAddress(for: camera)?.pinKey, keepLastFrame: keepLastFrame)
        }
    }

    /// The rules for this tile as things stand.
    private var rules: TileStreamRules {
        TileStreamRules(isPanelOpen: service.isPopoverOpen, isHeld: service.streamHold(for: camera).isHeld,
                        isOnline: isOnline, mainLensPlays: rtspClient.hasFrame)
    }

    /// The URL request failed (`reason` nil) or the client lost its session.
    /// Shows why, gives the allocation back (it may be what is broken, and the
    /// next attempt may want another quality) and asks for a fresh URL after
    /// the backoff. Mirrors the pinned window's `streamFailed`.
    func streamFailed(reason: String?) {
        let outcome = rules.failure(isAsking: streamRequest.isRunning, isSwitching: tiers.pending != nil)
        guard outcome != .ignore else { return }
        // At most a quality switch's, which gives its allocation back
        // (`tiers.stop`).
        streamRequest.letGo()
        streamPlaceholderTask?.cancel()
        streamPlaceholderTask = nil
        downSwitchWork?.cancel()
        downSwitchWork = nil
        preservingFrame = false
        if let held = tiers.stop() {
            service.releaseStream(for: camera.id, quality: held.apiValue)
        }
        guard case .show(let retries) = outcome else { mode = .connecting; return }
        mode = .failed
        if retries { schedulePrimaryRetry(reason: reason) }
    }

    private func schedulePrimaryRetry(reason: String?) {
        let delay = primaryRetry.schedule(stagger: TileStreamRules.retryStagger(position: loadOrder)) {
            startStream(force: true, trigger: .retry)
        }
        if let delay {
            RTSPClient.log("[Grid] \(camera.name): stream failed (\(reason ?? "no stream URL")); fresh URL in \(Int(delay))s")
        }
    }

    /// The Reconnect button: a fresh stream now, whatever was scheduled.
    func reconnectStream() {
        primaryRetry.reset()
        startStream(force: true, trigger: .user)
        if secondaryRetry.isPending {
            secondaryRetry.reset()
            startSecondaryStream(force: true)
        }
    }

    /// The streams were ended from outside (see `ProtectHub.streamHold`), their
    /// allocations included. Forgets them, without calling it a failure.
    func suspendStreams() {
        primaryRetry.reset()
        // A switch's request runs on and gives its allocation back.
        if tiers.pending == nil { streamRequest.cancel() } else { streamRequest.letGo() }
        streamPlaceholderTask?.cancel()
        streamPlaceholderTask = nil
        downSwitchWork?.cancel()
        downSwitchWork = nil
        gridQualityWork?.cancel()
        gridQualityWork = nil
        preservingFrame = false
        _ = tiers.stop()
        rtspClient.placeholderImage = nil
        rtspClient.disconnect(clearingPicture: true)
        mode = .connecting

        secondaryIsPrimary = false
        stopSecondaryTasks()
        secondaryClient.placeholderImage = nil
        if camera.secondaryLens != nil { secondaryClient.disconnect(clearingPicture: true) }
    }

    func resumeStreams() {
        startStream(force: true)
        startSecondaryStream(force: true)
    }

    /// How long a connecting tile may stay dark before it asks the controller
    /// for a snapshot. Tiles whose stream starts at a keyframe paint within
    /// ~250 ms of their request and never ask; the ones that joined just past
    /// a keyframe (a whole GOP to wait) do, which keeps the extra requests out
    /// of the panel-open burst the controller's 10 req/s limiter already sees.
    static let placeholderDelayNanos: UInt64 = 400_000_000

    /// Bridge the wait for the main lens's first keyframe with a controller
    /// snapshot, if the tile is still dark `placeholderDelayNanos` after its
    /// (staggered) stream request starts. Any older still is dropped first so
    /// a reconnect never shows a stale scene.
    func scheduleStreamPlaceholder(after stagger: UInt64) {
        streamPlaceholderTask?.cancel()
        rtspClient.placeholderImage = nil
        streamPlaceholderTask = Task {
            do {
                try await Task.sleep(nanoseconds: stagger + Self.placeholderDelayNanos)
            } catch {
                return   // cancelled: the stream stopped or the tile went away
            }
            guard !rtspClient.hasFrame else { return }
            let image = await service.fetchCameraSnapshot(for: camera)
            // A cancelled task may already have been replaced by a newer one.
            guard !Task.isCancelled else { return }
            streamPlaceholderTask = nil
            guard let image, !rtspClient.hasFrame else { return }
            withAnimation(.easeOut(duration: 0.15)) { rtspClient.placeholderImage = image }
        }
    }

    /// Reconnect the primary stream when its effective quality no longer matches
    /// what's playing — an `.auto` camera entering/leaving focus, or the user
    /// changing the per-camera quality. No-op when the resolved quality is
    /// unchanged, so explicit-quality tiles don't churn on focus.
    ///
    /// Upgrades (entering focus) apply immediately so high-res arrives ASAP;
    /// downgrades (leaving focus) are delayed so a quick focus → unfocus → focus
    /// keeps the high stream rather than reconnecting twice. A frozen frame masks
    /// the reconnect either way (see `applyQualitySwitch`).
    func reconcilePrimaryQuality() {
        downSwitchWork?.cancel()
        downSwitchWork = nil
        let desired = desiredPrimaryQuality
        guard tiers.needsSwitch(to: desired) else { return }

        let isDowngrade = tiers.current.map { desired.rank < $0.rank } ?? false
        if isDowngrade {
            let work = DispatchWorkItem { applyQualitySwitch() }
            downSwitchWork = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.6, execute: work)
        } else {
            applyQualitySwitch()
        }
    }

    /// Follow a new tile size once it has settled: dragging the panel's edge
    /// passes many sizes, and each switch costs the controller two requests.
    /// Tiles usually cross a tier together, so they take turns to stay under
    /// its 10 requests a second.
    func scheduleGridQualitySwitch() {
        gridQualityWork?.cancel()
        let work = DispatchWorkItem {
            gridQualityWork = nil
            // Focus has its own quality and settles this when it ends; a
            // stopped stream picks the right tier when it starts.
            guard focusedCameraId == nil, service.isPopoverOpen, tiers.current != nil else { return }
            reconcilePrimaryQuality()
        }
        gridQualityWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.8 + 0.25 * Double(loadOrder), execute: work)
    }

    /// Switch the primary stream to the now-desired quality — seamlessly when a
    /// picture is on screen: the current session keeps painting while the new
    /// one warms up (`RTSPClient.switchStream`), and the server-side allocations
    /// are settled from the outcome — the replaced quality on success, the
    /// unused new one on abandonment. The new substream is allocated BEFORE the
    /// running one is touched, so an allocation failure just leaves the current
    /// stream playing. Without a live picture there is nothing to hand over, so
    /// it falls back to the plain release-and-reconnect path.
    func applyQualitySwitch() {
        downSwitchWork = nil
        guard rtspClient.hasFrame else {
            let previous = tiers.playing
            preservingFrame = true
            streamRequest.cancel()
            if let previous {
                service.releaseStream(for: camera.id, quality: previous.apiValue)
            }
            // Force past the hasFrame shortcut: a quality change can race the
            // first frame, and a plain startStream() would skip the reconnect.
            startStream(force: true, keepLastFrame: true)
            return
        }

        let desired = desiredPrimaryQuality
        // A switch still asking the controller runs on: cancelling the request
        // would leave open whether a stream was allocated. It notices that it
        // was superseded and gives the allocation back.
        if tiers.pending == nil { streamRequest.cancel() } else { streamRequest.letGo() }
        // Back to what is still on screen (a quick look at a camera): there is
        // nothing to request, only the warm-up to call off.
        if tiers.isPlaying(desired) {
            tiers.cancelSwitch()
            rtspClient.cancelSwitch()
            return
        }
        let id = tiers.beginSwitch(to: desired)
        // Reports even when cancelled, as the switch has to be settled.
        streamRequest.start(reportsCancelled: true) {
            await service.createRtspStreamURL(for: camera, quality: desired.apiValue)
        } report: { stream in
            guard let stream else {
                endQualitySwitch(id, adopted: nil, unused: nil, attempted: desired)
                return
            }
            let served = StreamQuality(rawValue: stream.quality) ?? desired
            guard !Task.isCancelled, !service.streamHold(for: camera).isHeld,
                  tiers.allocated(id, requested: desired, served: served) else {
                endQualitySwitch(id, adopted: nil, unused: served, attempted: desired)
                return
            }
            rtspClient.switchStream(to: stream.url) { success in
                endQualitySwitch(id, adopted: success ? served : nil, unused: success ? nil : served, attempted: desired)
            }
        }
    }

    /// Settles a switch: frees the allocation it left behind (the replaced
    /// quality, or the new one if the switch was abandoned) unless something
    /// still needs it.
    private func endQualitySwitch(_ id: Int, adopted: StreamQuality?, unused: StreamQuality?, attempted: StreamQuality) {
        let replaced = tiers.finishSwitch(id, adopted: adopted)
        if let leftover = replaced ?? unused, !tiers.uses(leftover) {
            service.releaseStream(for: camera.id, quality: leftover.apiValue)
        }
        guard service.isPopoverOpen else { return }
        if tiers.isStray(id, adopted: adopted) || (tiers.isNewest(id) && desiredPrimaryQuality != attempted) {
            reconcilePrimaryQuality()  // the wish changed meanwhile
        } else if tiers.isNewest(id), adopted == nil {
            // It failed: the old stream plays on. Try again, but not at once.
            DispatchQueue.main.asyncAfter(deadline: .now() + 15) {
                if tiers.isNewest(id), service.isPopoverOpen { reconcilePrimaryQuality() }
            }
        }
    }

    // MARK: - Secondary lens (package camera) lifecycle

    /// Start or stop the secondary stream to match `wantsSecondaryStream`.
    /// Called whenever focus changes so the grid PiP keeps streaming after the
    /// camera leaves focus (and the focus-only PiP stops).
    func reconcileSecondaryStream() {
        if wantsSecondaryStream { startSecondaryStream() } else { stopSecondaryStream() }
    }

    /// Lazily connect the secondary lens stream when a PiP that needs it is (or
    /// is about to be) visible. No-op for single-lens cameras. Without `force`
    /// a stream that failed waits for its next turn: this runs on every focus
    /// change, which must not turn into a request each.
    func startSecondaryStream(force: Bool = false, trigger: StreamTrigger = .view) {
        guard let lens = camera.secondaryLens,
              rules.startsPackageLens(force: force, isWanted: wantsSecondaryStream, hasFrame: secondaryClient.hasFrame,
                                      isAsking: secondaryRequest.isRunning, hasTurn: secondaryRetry.isPending) else { return }

        secondaryRetry.cancel()
        if trigger != .retry { startPackagePlaceholderFetch() }
        // The package lens is its own quality with no fallback, so the served
        // quality always matches lens.quality — only the URL is needed here.
        secondaryRequest.start {
            await service.createRtspStreamURL(for: camera, quality: lens.quality)
        } report: { stream in
            guard let stream else {
                secondaryStreamFailed(reason: nil)
                return
            }
            guard !service.streamHold(for: camera).isHeld else {
                service.releaseStream(for: camera.id, quality: lens.quality)
                return
            }
            secondaryClient.connect(to: stream.url, pinKey: service.controllerAddress(for: camera)?.pinKey)
        }
    }

    /// The package lens's counterpart to `streamFailed`. The PiP shows its
    /// spinner until the lens is back.
    func secondaryStreamFailed(reason: String?) {
        // A newer attempt reports for itself.
        guard let lens = camera.secondaryLens, !secondaryRequest.isRunning else { return }
        service.releaseStream(for: camera.id, quality: lens.quality)
        // The failure overlay belongs to the main lens; enlarged, this one
        // would look frozen.
        secondaryIsPrimary = false
        guard rules.retriesPackageLens(isWanted: wantsSecondaryStream) else { return }
        let delay = secondaryRetry.schedule(stagger: TileStreamRules.retryStagger(position: loadOrder, isPackageLens: true)) {
            startSecondaryStream(force: true, trigger: .retry)
        }
        if let delay {
            RTSPClient.log("[Grid] \(camera.name): \(lens.quality) stream failed (\(reason ?? "no stream URL")); "
                + "fresh URL in \(Int(delay))s")
        }
    }

    /// Ends whatever would still start or decorate the secondary stream.
    private func stopSecondaryTasks() {
        secondaryRetry.reset()
        secondaryRequest.cancel()
        packageSnapshotTask?.cancel()
        packageSnapshotTask = nil
    }

    /// Panel-close variant of `stopSecondaryStream`: with a keep-alive grace
    /// configured, leave the live stream to the deferred teardown — the client
    /// is owned by RTSPClientManager (disconnectAll) and its allocation stays
    /// in the tracking set (cleanupStreams) — so a quick reopen resumes the
    /// PiP instantly, mirroring the primary stream. Only the in-flight
    /// creation task is cancelled. Tile teardown while the panel stays open
    /// (unfocus, PiP toggled off) stops the stream as before.
    func stopSecondaryStreamUnlessKeptAlive() {
        guard !service.isPopoverOpen, AppSettings.shared.streamKeepAliveSeconds > 0 else {
            stopSecondaryStream()
            return
        }
        stopSecondaryTasks()
    }

    /// One-shot snapshot fetch that bridges the package stream's keyframe wait:
    /// the placeholder shows in the PiP (or swapped viewport) until the first
    /// decoded frame replaces it. Refreshed on every stream (re)start so a
    /// reopened panel doesn't briefly show a stale scene.
    func startPackagePlaceholderFetch() {
        guard packageSnapshotTask == nil, !secondaryClient.hasFrame else { return }
        packageSnapshotTask = Task {
            let image = await service.fetchPackageSnapshot(for: camera)
            guard !Task.isCancelled else { return }
            packageSnapshotTask = nil
            guard let image, !secondaryClient.hasFrame else { return }
            secondaryClient.placeholderImage = image
        }
    }

    /// Disconnect the secondary lens and release its server-side allocation.
    /// Safe to call for single-lens cameras (throwaway client, no allocation).
    func stopSecondaryStream() {
        stopSecondaryTasks()
        secondaryClient.disconnect()
        if let lens = camera.secondaryLens {
            service.releaseStream(for: camera.id, quality: lens.quality)
        }
        secondaryIsPrimary = false
    }

    /// Swap which lens fills the frame. Both streams stay live, so this is an
    /// instant view reassignment — no reconnect. Resets zoom/pan to the new
    /// primary's natural frame.
    func swapLenses() {
        withAnimation(.easeInOut(duration: 0.2)) { secondaryIsPrimary.toggle() }
        zoomScale = 1.0
        panOffset = .zero
        lastPanOffset = .zero
        reattachNonce &+= 1   // force both stream views to re-attach swapped layers
    }

    /// Label for whichever lens currently sits in the PiP.
    var pipLabel: String {
        secondaryIsPrimary ? camera.name : (camera.secondaryLens?.label ?? "")
    }
}
