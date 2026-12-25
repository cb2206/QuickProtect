import SwiftUI

// MARK: - Top floating bar

struct AuroraFocusTopBar: View {
    let cameraName: String
    let isPtz: Bool
    @Binding var fillMode: Bool
    let now: Date
    /// Whether this stream carries an audio track (gates the speaker button).
    var hasAudio: Bool = false
    var isMuted: Bool = true
    let onBack: () -> Void
    let onToggleFullscreen: () -> Void
    var onToggleMute: () -> Void = {}

    private static let timestampFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "yyyy·MM·dd  HH:mm:ss"
        return f
    }()

    /// Width a truncating camera name is planned with before the labels drop to icons.
    private static let nameMinWidth: CGFloat = 90

    /// Long translations ("PTZ · TECLAS DE FLECHA") or a long camera name must
    /// not wrap the bar onto two lines or push the buttons out of the panel.
    /// The first layout that fits wins, shedding in this order: the clock
    /// (the video carries its own timestamp), then the camera name's full
    /// width (it truncates, down to `nameMinWidth`, full name in its tooltip),
    /// and only then the "Grid" and PTZ labels, which drop to their icons.
    /// The name goes before the labels because it is the one part whose length
    /// is unbounded; the labels are short, fixed affordances.
    var body: some View {
        ViewThatFits(in: .horizontal) {
            bar(showsClock: true, truncatesName: false, compactLabels: false)
            bar(showsClock: false, truncatesName: false, compactLabels: false)
            bar(showsClock: false, truncatesName: true, compactLabels: false)
            bar(showsClock: false, truncatesName: true, compactLabels: true)
        }
        .padding(.horizontal, 12).padding(.vertical, 7)
        // Plain fill, deliberately not a blur: a withinWindow blur whose
        // backdrop is live video forces a re-blur on every frame.
        .background(Color(red: 20/255, green: 20/255, blue: 22/255).opacity(0.9))
        .overlay(
            RoundedRectangle(cornerRadius: 8)
                .stroke(Color.white.opacity(0.12), lineWidth: 0.5)
        )
        .clipShape(RoundedRectangle(cornerRadius: 8))
    }

    private func bar(showsClock: Bool, truncatesName: Bool, compactLabels: Bool) -> some View {
        HStack(spacing: 10) {
            Button(action: onBack) {
                HStack(spacing: 5) {
                    if compactLabels {
                        Image(systemName: "chevron.left")
                            .font(.system(size: 10, weight: .semibold))
                    }
                    AuroraEscKey()
                    if !compactLabels {
                        Text("Grid")
                            .font(.system(size: 12, weight: .medium))
                            .lineLimit(1)
                    }
                }
                .foregroundStyle(.white)
            }
            .buttonStyle(.plain)
            .fixedSize()
            .help("Back to grid (Esc)")
            .accessibilityLabel(Text("Back to grid (Esc)"))

            AuroraFocusBarDivider()

            AuroraRecDot(size: 6)

            Text(cameraName)
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(.white)
                .tracking(-0.1)
                .lineLimit(1)
                .truncationMode(.tail)
                // Measured at this width when choosing a layout, so a layout
                // that truncates still leaves the name readable; laid out, a
                // short name keeps its natural width.
                .frame(idealWidth: truncatesName ? Self.nameMinWidth : nil, alignment: .leading)
                .help(cameraName)

            if isPtz {
                HStack(spacing: 3) {
                    Image(systemName: "arrow.up.and.down.and.arrow.left.and.right")
                        .font(.system(size: 9, weight: .semibold))
                    if !compactLabels {
                        Text("PTZ · ARROW KEYS")
                            .font(.system(size: 9.5, weight: .semibold))
                            .tracking(0.4)
                            .lineLimit(1)
                    }
                }
                .foregroundStyle(.white.opacity(0.85))
                .padding(.horizontal, 6).padding(.vertical, 2)
                .background(Capsule().fill(Color.white.opacity(0.10)))
                .fixedSize()
                .help(String(localized: "PTZ · ARROW KEYS"))
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(Text("PTZ · ARROW KEYS"))
            }

            Spacer(minLength: 6)

            if showsClock {
                Text(Self.timestampFormatter.string(from: now))
                    .font(.system(size: 11))
                    .monospacedDigit()
                    .foregroundStyle(.white.opacity(0.55))
                    .lineLimit(1)
                    .fixedSize()
            }

            if hasAudio {
                AuroraFocusIconButton(systemName: isMuted ? "speaker.slash.fill" : "speaker.wave.2.fill",
                                       help: isMuted ? String(localized: "Unmute (M)") : String(localized: "Mute (M)"),
                                       action: onToggleMute)
            }

            AuroraFocusIconButton(systemName: fillMode ? "rectangle.inset.filled" : "rectangle",
                                   help: fillMode ? String(localized: "Fit to frame") : String(localized: "Fill frame")) {
                fillMode.toggle()
            }
            AuroraFocusIconButton(systemName: "arrow.up.left.and.arrow.down.right",
                                   help: String(localized: "Fullscreen (F)"),
                                   action: onToggleFullscreen)
        }
    }
}

private struct AuroraFocusBarDivider: View {
    var body: some View {
        Rectangle()
            .fill(Color.white.opacity(0.15))
            .frame(width: 0.5, height: 14)
    }
}

/// Small keyboard-style "esc" cap used on the focus top bar's back button.
private struct AuroraEscKey: View {
    var body: some View {
        Text("esc")
            .font(.system(size: 9.5, weight: .medium, design: .monospaced))
            .foregroundStyle(.white)
            .padding(.horizontal, 5).padding(.vertical, 1.5)
            .background(
                RoundedRectangle(cornerRadius: 4)
                    .fill(Color.white.opacity(0.12))
                    .overlay(
                        RoundedRectangle(cornerRadius: 4)
                            .stroke(Color.white.opacity(0.18), lineWidth: 0.5)
                    )
            )
    }
}

struct AuroraFocusIconButton: View {
    let systemName: String
    let help: String
    let action: () -> Void
    @State private var hover = false

    var body: some View {
        Button(action: action) {
            Image(systemName: systemName)
                .font(.system(size: 12, weight: .regular))
                .frame(width: 24, height: 24)
                .foregroundStyle(.white.opacity(hover ? 1.0 : 0.75))
                .background(
                    RoundedRectangle(cornerRadius: 5)
                        .fill(hover ? Color.white.opacity(0.08) : .clear)
                )
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .fixedSize()
        .onHover { hover = $0 }
        .help(help)
        // .help is only the tooltip (AXHelp); without a label VoiceOver
        // announces the symbol's name.
        .accessibilityLabel(Text(help))
    }
}

// MARK: - PTZ d-pad

struct AuroraPtzDpad: View {
    let onPress: (Direction) -> Void
    let onRelease: () -> Void
    /// Direction currently driven by the keyboard, so the matching arrow lights up.
    var activeDirection: Direction? = nil

    enum Direction { case up, down, left, right }

    var body: some View {
        ZStack {
            // Partially transparent backing so the pad stays legible over any
            // camera image, while still letting the scene show through.
            Circle()
                .fill(Color(red: 18/255, green: 18/255, blue: 20/255).opacity(0.7))
                .overlay(
                    Circle().stroke(Color.white.opacity(0.14), lineWidth: 0.5)
                )

            // Center dot
            Circle()
                .fill(Color.white.opacity(0.4))
                .frame(width: 5, height: 5)

            // Grid of 3x3 positions; corners stay blank
            VStack(spacing: 0) {
                HStack(spacing: 0) {
                    Color.clear
                    DpadButton(systemName: "chevron.up", help: String(localized: "Tilt up"),
                               isActive: activeDirection == .up,
                               onPress: { onPress(.up) }, onRelease: onRelease)
                    Color.clear
                }
                HStack(spacing: 0) {
                    DpadButton(systemName: "chevron.left", help: String(localized: "Pan left"),
                               isActive: activeDirection == .left,
                               onPress: { onPress(.left) }, onRelease: onRelease)
                    Color.clear
                    DpadButton(systemName: "chevron.right", help: String(localized: "Pan right"),
                               isActive: activeDirection == .right,
                               onPress: { onPress(.right) }, onRelease: onRelease)
                }
                HStack(spacing: 0) {
                    Color.clear
                    DpadButton(systemName: "chevron.down", help: String(localized: "Tilt down"),
                               isActive: activeDirection == .down,
                               onPress: { onPress(.down) }, onRelease: onRelease)
                    Color.clear
                }
            }
            .padding(6)
        }
        .frame(width: AuroraPtzControlMetrics.height, height: AuroraPtzControlMetrics.height)
    }
}

/// Shared sizing for the PTZ d-pad and the zoom pill so they stay height-aligned.
enum AuroraPtzControlMetrics {
    static let height: CGFloat = 82
}

// MARK: - PTZ zoom control

/// Vertical +/− pill that drives the optical zoom, styled to match the d-pad.
struct AuroraPtzZoomControl: View {
    let onPress: (Direction) -> Void
    let onRelease: () -> Void
    /// Direction currently driven by the keyboard, so the matching button lights up.
    var activeDirection: Direction? = nil

    enum Direction { case zoomIn, zoomOut }

    var body: some View {
        VStack(spacing: 0) {
            DpadButton(systemName: "plus", help: String(localized: "Zoom in (I)"),
                       isActive: activeDirection == .zoomIn,
                       onPress: { onPress(.zoomIn) }, onRelease: onRelease)
            Rectangle()
                .fill(Color.white.opacity(0.15))
                .frame(width: 11, height: 0.5)
            DpadButton(systemName: "minus", help: String(localized: "Zoom out (O)"),
                       isActive: activeDirection == .zoomOut,
                       onPress: { onPress(.zoomOut) }, onRelease: onRelease)
        }
        .padding(.vertical, 4)
        .background(
            // Same partially transparent backing as the d-pad, capsule-shaped.
            Capsule()
                .fill(Color(red: 18/255, green: 18/255, blue: 20/255).opacity(0.7))
                .overlay(
                    Capsule().stroke(Color.white.opacity(0.14), lineWidth: 0.5)
                )
        )
        .frame(width: 27, height: AuroraPtzControlMetrics.height)
    }
}

private struct DpadButton: View {
    let systemName: String
    let help: String
    let isActive: Bool
    let onPress: () -> Void
    let onRelease: () -> Void
    @State private var isPressed = false

    private var lit: Bool { isPressed || isActive }

    var body: some View {
        Image(systemName: systemName)
            .font(.system(size: 10, weight: .semibold))
            .foregroundStyle(Color.white.opacity(lit ? 1.0 : 0.85))
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(
                Circle()
                    .fill(Color.white.opacity(lit ? 0.18 : 0))
                    .padding(2)
            )
            .contentShape(Rectangle())
            .help(help)
            .gesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { _ in
                        if !isPressed {
                            isPressed = true
                            onPress()
                        }
                    }
                    .onEnded { _ in
                        if isPressed {
                            isPressed = false
                            onRelease()
                        }
                    }
            )
    }
}

// MARK: - True-fullscreen HUD

struct AuroraFullscreenHUD: View {
    let cameraName: String
    let isPtz: Bool
    let now: Date
    let visible: Bool
    var canZoom: Bool = false
    var hasAudio: Bool = false
    var isMuted: Bool = true
    /// Esc leads to the fullscreen grid the camera was opened from.
    var returnsToGrid = false

    private static let clockFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        return f
    }()

    var body: some View {
        ZStack(alignment: .topLeading) {
            livePill
                .padding(24)
            VStack {
                Spacer()
                bottomPill
                    .padding(.bottom, 24)
            }
            .frame(maxWidth: .infinity)
        }
        .opacity(visible ? 1 : 0)
        .animation(.easeInOut(duration: 0.25), value: visible)
    }

    private var livePill: some View {
        HStack(spacing: 7) {
            AuroraRecDot(size: 6)
            Text("LIVE")
                .font(.system(size: 11, weight: .medium))
                .tracking(0.3)
                .foregroundStyle(.white)
            Text(Self.clockFormatter.string(from: now))
                .font(.system(size: 11))
                .monospacedDigit()
                .foregroundStyle(.white.opacity(0.55))
        }
        .padding(.horizontal, 10).padding(.vertical, 5)
        .background(Color(red: 18/255, green: 18/255, blue: 20/255).opacity(0.8))
        .overlay(Capsule().stroke(Color.white.opacity(0.08), lineWidth: 0.5))
        .clipShape(Capsule())
    }

    private var bottomPill: some View {
        HStack(spacing: 10) {
            AuroraRecDot(size: 6)
            Text(cameraName)
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(.white)
            if isPtz {
                HStack(spacing: 4) {
                    Image(systemName: "arrow.up.and.down.and.arrow.left.and.right")
                        .font(.system(size: 9, weight: .semibold))
                    Text("PTZ")
                        .font(.system(size: 10, weight: .bold))
                        .tracking(0.4)
                }
                .foregroundStyle(Color(red: 96/255, green: 165/255, blue: 250/255))
                .padding(.horizontal, 7).padding(.vertical, 2)
                .background(Capsule().fill(Color(red: 10/255, green: 132/255, blue: 255/255).opacity(0.22)))
            }
            Rectangle().fill(Color.white.opacity(0.15)).frame(width: 0.5, height: 14)
            if isPtz {
                KbdKey("←"); KbdKey("→"); KbdKey("↑"); KbdKey("↓")
                Text("pan / tilt").font(.system(size: 11)).foregroundStyle(Color.white.opacity(0.7))
                Rectangle().fill(Color.white.opacity(0.15)).frame(width: 0.5, height: 14)
            }
            if canZoom {
                KbdKey("I"); KbdKey("O")
                Text("zoom").font(.system(size: 11)).foregroundStyle(Color.white.opacity(0.7))
                Rectangle().fill(Color.white.opacity(0.15)).frame(width: 0.5, height: 14)
            }
            if hasAudio {
                Image(systemName: isMuted ? "speaker.slash.fill" : "speaker.wave.2.fill")
                    .font(.system(size: 11))
                    .foregroundStyle(.white.opacity(0.85))
                KbdKey("M")
                Text(isMuted ? "unmute" : "mute").font(.system(size: 11)).foregroundStyle(Color.white.opacity(0.7))
                Rectangle().fill(Color.white.opacity(0.15)).frame(width: 0.5, height: 14)
            }
            KbdKey("S"); Text("snapshot").font(.system(size: 11)).foregroundStyle(Color.white.opacity(0.7))
            Rectangle().fill(Color.white.opacity(0.15)).frame(width: 0.5, height: 14)
            KbdKey("F"); Text("exit fullscreen").font(.system(size: 11)).foregroundStyle(Color.white.opacity(0.7))
            KbdKey("esc"); Text(returnsToGrid ? "back to grid" : "back to popover").font(.system(size: 11)).foregroundStyle(Color.white.opacity(0.7))
        }
        .padding(.horizontal, 14).padding(.vertical, 8)
        .background(Color(red: 18/255, green: 18/255, blue: 20/255).opacity(0.85))
        .overlay(Capsule().stroke(Color.white.opacity(0.08), lineWidth: 0.5))
        .clipShape(Capsule())
    }

    private struct KbdKey: View {
        let label: String
        init(_ label: String) { self.label = label }
        var body: some View {
            Text(label)
                .font(.system(size: 10.5, design: .monospaced))
                .foregroundStyle(.white)
                .frame(minWidth: 14)
                .padding(.horizontal, 6).padding(.vertical, 1)
                .background(
                    RoundedRectangle(cornerRadius: 4)
                        .fill(Color.white.opacity(0.10))
                        .overlay(
                            RoundedRectangle(cornerRadius: 4)
                                .stroke(Color.white.opacity(0.18), lineWidth: 0.5)
                        )
                )
        }
    }
}

// MARK: - Shortcut hints

struct AuroraFocusHints: View {
    let showPtzHint: Bool
    var showZoomHint: Bool = false
    var showAudioHint: Bool = false

    var body: some View {
        HStack(spacing: 14) {
            Hint(keys: ["F"], label: String(localized: "Fullscreen"))
            Hint(keys: ["esc"], label: String(localized: "Back"))
            Hint(keys: ["S"], label: String(localized: "Snapshot"))
            if showAudioHint {
                Hint(keys: ["M"], label: String(localized: "Mute"))
            }
            if showPtzHint {
                Hint(keys: ["←", "→", "↑", "↓"], label: String(localized: "Pan / tilt"))
            }
            if showZoomHint {
                Hint(keys: ["I", "O"], label: String(localized: "Zoom"))
            }
        }
        .font(.system(size: 10.5))
        .foregroundStyle(Color.white.opacity(0.8))
        .padding(.horizontal, 10).padding(.vertical, 6)
        // Partially transparent backing so the labels stay readable over any scene.
        .background(Color(red: 20/255, green: 20/255, blue: 22/255).opacity(0.7))
        .overlay(
            RoundedRectangle(cornerRadius: 8)
                .stroke(Color.white.opacity(0.10), lineWidth: 0.5)
        )
        .clipShape(RoundedRectangle(cornerRadius: 8))
    }

    private struct Hint: View {
        let keys: [String]
        let label: String
        var body: some View {
            HStack(spacing: 5) {
                HStack(spacing: 2) {
                    ForEach(keys, id: \.self) { k in
                        Text(k)
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(.white)
                            .frame(minWidth: 14)
                            .padding(.horizontal, 5).padding(.vertical, 1)
                            .background(
                                RoundedRectangle(cornerRadius: 3)
                                    .fill(Color.white.opacity(0.12))
                                    .overlay(
                                        RoundedRectangle(cornerRadius: 3)
                                            .stroke(Color.white.opacity(0.18), lineWidth: 0.5)
                                    )
                            )
                    }
                }
                Text(label)
            }
        }
    }
}
