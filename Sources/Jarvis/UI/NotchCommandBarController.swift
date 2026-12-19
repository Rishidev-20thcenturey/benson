import AppKit
import Combine
import SwiftUI

/// Borderless key-capable NSPanel that ignores AppKit's menu-bar frame clamping so it sits
/// pixel-flush against the MacBook notch at the very top center of the screen.
private final class KeyableNotchPanel: NSPanel {
    var onEscapePressed: (() -> Void)?

    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }

    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        frameRect
    }

    override func cancelOperation(_ sender: Any?) {
        onEscapePressed?()
    }
}

/// Geometry of the Notch Command Bar. The visible bar keeps its original size and position; the
/// panel around it is larger, with transparent margins on the left, right and bottom, so the
/// drop shadow can be drawn in SwiftUI around the rounded shape (an AppKit window shadow is
/// rectangular and showed square corners outside the rounded bottom).
enum NotchBarLayout {
    static let barWidth: CGFloat = 456
    static let cornerRadius: CGFloat = 20
    /// Transparent margin on each side of the bar, wide enough for the full 3-sigma SwiftUI shadow blur.
    static let sidePadding: CGFloat = 46
    /// Transparent margin below the bar (full 3-sigma shadow blur plus its downward offset).
    static let bottomPadding: CGFloat = 54
    /// How far the bar extends past the top of the screen so no gap shows against the bezel.
    static let topBleed: CGFloat = 1
    /// Height at the top of the outline where no stroke is drawn, so the bar meets the bezel
    /// with pure black instead of a pale hairline.
    static let openTopInset: CGFloat = 3

    static func barHeight(notchTop: CGFloat) -> CGFloat {
        notchTop > 0 ? notchTop + 56 : 58
    }

    /// The bar's visible rect in AppKit screen coordinates (bottom-left origin).
    static func barFrame(screenFrame: NSRect, notchTop: CGFloat) -> NSRect {
        let height = barHeight(notchTop: notchTop)
        return NSRect(
            x: screenFrame.midX - barWidth / 2.0,
            y: screenFrame.maxY - height,
            width: barWidth,
            height: height
        )
    }

    /// The panel frame: the bar, its shadow margins, and `topBleed` above the screen edge.
    static func panelFrame(screenFrame: NSRect, notchTop: CGFloat, topBleed: CGFloat) -> NSRect {
        let bar = barFrame(screenFrame: screenFrame, notchTop: notchTop)
        return NSRect(
            x: bar.minX - sidePadding,
            y: bar.minY - bottomPadding,
            width: bar.width + sidePadding * 2.0,
            height: bar.height + bottomPadding + topBleed
        )
    }

    /// The bar's rect inside the panel's content view (top-left origin, as SwiftUI lays it out).
    static func barRectInPanel(notchTop: CGFloat, topBleed: CGFloat) -> CGRect {
        CGRect(
            x: sidePadding,
            y: 0,
            width: barWidth,
            height: barHeight(notchTop: notchTop) + topBleed
        )
    }

    /// Bleeding past the top edge is only safe when no other display sits directly above;
    /// otherwise a 1 pt black line would show along the bottom of that display.
    static func resolvedTopBleed(screenFrame: NSRect, otherScreenFrames: [NSRect]) -> CGFloat {
        let probe = NSPoint(x: screenFrame.midX, y: screenFrame.maxY + topBleed)
        let hasDisplayAbove = otherScreenFrames.contains { $0 != screenFrame && $0.insetBy(dx: 0, dy: -0.5).contains(probe) }
        return hasDisplayAbove ? 0 : topBleed
    }
}

/// Pure-black Dynamic Island Notch Command Bar (`Option + Space`):
/// - Solid black on every macOS version (no Liquid Glass) so it blends into the notch
/// - Drops seamlessly from the MacBook webcam notch for silent public typing (0 extra RAM, 100% accuracy)
/// - Saves and restores the previously focused app on submit so Jarvis ALWAYS observes your real target window
/// - Also includes a 1-click mic button to jump straight into hands-free voice mode
@MainActor
public final class NotchCommandBarController: NSObject, NSWindowDelegate {
    public static let shared = NotchCommandBarController()

    /// Strictly above `StatusPillController` (`statusBar + 1`) so the Notch Command Bar is never occluded.
    public nonisolated static var panelWindowLevel: NSWindow.Level {
        NSWindow.Level(rawValue: NSWindow.Level.statusBar.rawValue + 2)
    }

    private var panel: KeyableNotchPanel?
    private var previousApp: NSRunningApplication?
    private let viewModel = NotchBarViewModel()
    private var commandHistory: [String] = []
    private var historyIndex: Int?
    private var draftBeforeHistory: String = ""
    private var toggleToken: UInt64 = 0
    private var isTargetVisible: Bool = false
    private var presentTask: Task<Void, Never>?
    private var hideTask: Task<Void, Never>?
    private var placeholderIndex: Int = 0
    private static let maxHistoryCount = 30

    private override init() {
        super.init()
    }

    public var isVisible: Bool {
        isTargetVisible && (panel?.isVisible ?? false)
    }

    /// C16b: Persist the last 30 commands across both voice and typed turns in memory for `↑`/`↓` recall.
    public func recordCommandHistory(_ raw: String) {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        // Every user-initiated command passes through here, so this is where the pill learns which
        // known app or site the command names ("Opening YouTube").
        AppState.shared.notePillTargetCandidate(fromCommand: trimmed)
        if commandHistory.last != trimmed {
            commandHistory.append(trimmed)
            if commandHistory.count > Self.maxHistoryCount {
                commandHistory.removeFirst(commandHistory.count - Self.maxHistoryCount)
            }
        }
    }

    public func navigateHistoryUp() {
        guard !commandHistory.isEmpty else { return }
        if let idx = historyIndex {
            let nextIdx = max(0, idx - 1)
            historyIndex = nextIdx
            viewModel.inputText = commandHistory[nextIdx]
        } else {
            draftBeforeHistory = viewModel.inputText
            let lastIdx = commandHistory.count - 1
            historyIndex = lastIdx
            viewModel.inputText = commandHistory[lastIdx]
        }
    }

    public func navigateHistoryDown() {
        guard let idx = historyIndex else { return }
        if idx + 1 < commandHistory.count {
            let nextIdx = idx + 1
            historyIndex = nextIdx
            viewModel.inputText = commandHistory[nextIdx]
        } else {
            historyIndex = nil
            viewModel.inputText = draftBeforeHistory
        }
    }

    public func toggle() {
        if isVisible {
            hide(restoreFocus: true)
        } else {
            show()
        }
    }

    public func show(preferredPreviousApp: NSRunningApplication? = nil) {
        // The resting "Type to Benson" bar (when that setting is on) hands over to the full bar.
        defer { RestingTypeBarController.shared.commandBarVisibilityChanged() }
        // Remember whatever app the user was working in BEFORE stealing focus to type.
        if let preferredPreviousApp {
            previousApp = preferredPreviousApp
        } else if let front = NSWorkspace.shared.frontmostApplication,
                  front.bundleIdentifier != Bundle.main.bundleIdentifier {
            previousApp = front
        }

        let mouseLoc = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { $0.frame.contains(mouseLoc) })
            ?? NSScreen.main
            ?? NSScreen.screens.first
        guard let screen else { return }

        let notchTop = screen.safeAreaInsets.top
        let topBleed = NotchBarLayout.resolvedTopBleed(
            screenFrame: screen.frame,
            otherScreenFrames: NSScreen.screens.map(\.frame)
        )
        let frame = NotchBarLayout.panelFrame(screenFrame: screen.frame, notchTop: notchTop, topBleed: topBleed)

        let p: KeyableNotchPanel
        if let existing = panel {
            p = existing
            p.setFrame(frame, display: true)
        } else {
            p = KeyableNotchPanel(
                contentRect: frame,
                styleMask: [.borderless, .nonactivatingPanel],
                backing: .buffered,
                defer: false
            )
            p.level = Self.panelWindowLevel
            p.appearance = NSAppearance(named: .darkAqua)
            p.sharingType = .none // Keep silent public Notch Bar hidden from Zoom/Meet/Discord screen shares!
            p.backgroundColor = .clear
            p.isOpaque = false
            // The shadow is drawn in SwiftUI around the rounded bar (see `NotchBarLayout`); a window
            // shadow here would outline the rectangular panel instead.
            p.hasShadow = false
            p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient, .ignoresCycle]
            p.isReleasedWhenClosed = false
            p.delegate = self
            p.onEscapePressed = { [weak self] in
                self?.hide(restoreFocus: true)
            }

            let view = NotchCommandBarView(
                viewModel: viewModel,
                onSubmit: { [weak self] cmd in
                    self?.submitCommand(cmd)
                },
                onVoiceTap: { [weak self] in
                    self?.switchToVoice()
                },
                onDismiss: { [weak self] in
                    self?.hide(restoreFocus: true)
                },
                onHistoryUp: { [weak self] in
                    self?.navigateHistoryUp()
                },
                onHistoryDown: { [weak self] in
                    self?.navigateHistoryDown()
                }
            )
            let host = NSHostingView(rootView: view)
            host.frame = NSRect(origin: .zero, size: frame.size)
            host.autoresizingMask = [.width, .height]
            host.wantsLayer = true
            host.layer?.backgroundColor = .clear
            p.contentView = host
            self.panel = p
        }

        toggleToken &+= 1
        let token = toggleToken
        hideTask?.cancel()
        hideTask = nil
        presentTask?.cancel()
        presentTask = nil
        isTargetVisible = true

        let wasAlreadyVisible = p.isVisible
        p.ignoresMouseEvents = false
        viewModel.notchHeight = notchTop
        viewModel.topBleed = topBleed
        viewModel.isSteeringMode = JarvisOrchestrator.shared.hasRunningTask
        // A different example each time the bar opens, so people discover what they can ask.
        viewModel.placeholder = ThingsToTry.placeholder(forIndex: placeholderIndex)
        placeholderIndex += 1
        viewModel.inputText = ""
        historyIndex = nil
        draftBeforeHistory = ""
        viewModel.focusTrigger += 1

        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        if reduceMotion || wasAlreadyVisible {
            viewModel.isExpanded = true
            NSApp.activate(ignoringOtherApps: true)
            p.makeKeyAndOrderFront(nil)
        } else {
            var snap = Transaction(animation: nil)
            snap.disablesAnimations = true
            withTransaction(snap) {
                viewModel.isExpanded = false
            }
            NSApp.activate(ignoringOtherApps: true)
            p.makeKeyAndOrderFront(nil)
            presentTask = Task { @MainActor [weak self] in
                try? await Task.sleep(nanoseconds: 16_000_000)
                guard !Task.isCancelled, let self, self.toggleToken == token, self.isTargetVisible else { return }
                self.presentTask = nil
                self.viewModel.isExpanded = true
            }
        }
    }

    private func restoreFocus(to app: NSRunningApplication?) {
        guard let app, !app.isTerminated else { return }
        NSApp.yieldActivation(to: app)
        _ = app.activate(options: [])
    }

    public func hide(restoreFocus: Bool = false) {
        // After submit, Esc or losing focus the bar returns to its resting state when that setting is on.
        defer { RestingTypeBarController.shared.commandBarVisibilityChanged() }
        let wasTargetVisible = isTargetVisible
        if !wasTargetVisible && hideTask != nil {
            if restoreFocus {
                self.restoreFocus(to: previousApp)
            }
            return
        }
        isTargetVisible = false
        toggleToken &+= 1
        let token = toggleToken
        presentTask?.cancel()
        presentTask = nil
        hideTask?.cancel()
        hideTask = nil

        guard let p = panel, p.isVisible else {
            viewModel.isExpanded = false
            if restoreFocus {
                self.restoreFocus(to: previousApp)
            }
            return
        }

        if restoreFocus {
            self.restoreFocus(to: previousApp)
        }

        if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion || !wasTargetVisible {
            viewModel.isExpanded = false
            p.ignoresMouseEvents = false
            p.orderOut(nil)
            return
        }

        p.ignoresMouseEvents = true
        viewModel.isExpanded = false
        hideTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 140_000_000)
            guard !Task.isCancelled, let self, self.toggleToken == token else { return }
            self.hideTask = nil
            p.orderOut(nil)
            p.ignoresMouseEvents = false
        }
    }

    public func windowDidResignKey(_ notification: Notification) {
        guard isTargetVisible else { return }
        hide(restoreFocus: false)
    }

    private func submitCommand(_ raw: String) {
        let cmd = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        let prev = previousApp
        let wasSteering = JarvisOrchestrator.shared.hasRunningTask
        hide(restoreFocus: false)
        guard !cmd.isEmpty else {
            restoreFocus(to: prev)
            return
        }

        recordCommandHistory(cmd)
        // Restore the user's real frontmost app BEFORE running/steering Jarvis so AX & window capture hit the right target.
        restoreFocus(to: prev)
        if wasSteering {
            JarvisOrchestrator.shared.injectSteeringNote(cmd)
        } else {
            // Typed turns are timed from the moment Return was pressed.
            StageTimingRecorder.shared.beginTurn(
                source: "typed",
                wordCount: cmd.split(whereSeparator: { $0.isWhitespace }).count
            )
            StageTimingRecorder.shared.mark(.dispatch)
            Task { @MainActor in
                try? await Task.sleep(nanoseconds: 90_000_000)
                JarvisOrchestrator.shared.handleUserCommand(cmd)
            }
        }
    }

    private func switchToVoice() {
        let prev = previousApp
        hide(restoreFocus: false)
        restoreFocus(to: prev)
        WakeAndSTTManager.shared.triggerManualListen()
    }
}

@MainActor
private final class NotchBarViewModel: ObservableObject {
    @Published var inputText: String = ""
    @Published var placeholder: String = "Ask Benson anything…"
    @Published var notchHeight: CGFloat = 0
    @Published var topBleed: CGFloat = 0
    @Published var focusTrigger: Int = 0
    @Published var isSteeringMode: Bool = false
    @Published var isExpanded: Bool = false
}

private struct NotchCommandBarView: View {
    @ObservedObject var viewModel: NotchBarViewModel
    let onSubmit: (String) -> Void
    let onVoiceTap: () -> Void
    let onDismiss: () -> Void
    let onHistoryUp: () -> Void
    let onHistoryDown: () -> Void

    @FocusState private var isFieldFocused: Bool

    private var barShape: UnevenRoundedRectangle {
        UnevenRoundedRectangle(
            topLeadingRadius: 0,
            bottomLeadingRadius: NotchBarLayout.cornerRadius,
            bottomTrailingRadius: NotchBarLayout.cornerRadius,
            topTrailingRadius: 0,
            style: .continuous
        )
    }

    var body: some View {
        VStack(spacing: 0) {
            if viewModel.notchHeight > 0 {
                Color.clear.frame(height: viewModel.notchHeight + 2 + viewModel.topBleed)
            } else {
                Color.clear.frame(height: 6 + viewModel.topBleed)
            }

            HStack(spacing: 10) {
                Image(systemName: viewModel.isSteeringMode ? "arrow.triangle.turn.up.right.diamond.fill" : "waveform")
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(
                        viewModel.isSteeringMode
                            ? Color(red: 0.36, green: 0.88, blue: 0.54)
                            : Color(red: 0.35, green: 0.78, blue: 1.0)
                    )

                TextField(viewModel.isSteeringMode ? "Steer Benson…" : viewModel.placeholder, text: $viewModel.inputText)
                    .accessibilityLabel(viewModel.isSteeringMode ? "Steer Benson" : "Command for Benson")
                    .textFieldStyle(.plain)
                    .font(.system(size: 14, weight: .medium))
                    .foregroundStyle(Color.white)
                    .focused($isFieldFocused)
                    .onSubmit {
                        onSubmit(viewModel.inputText)
                    }
                    .onKeyPress(.upArrow) {
                        onHistoryUp()
                        return .handled
                    }
                    .onKeyPress(.downArrow) {
                        onHistoryDown()
                        return .handled
                    }

                Button(action: onVoiceTap) {
                    Image(systemName: "mic.fill")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(Color.white.opacity(0.68))
                        .frame(width: 28, height: 28)
                        .background(Color.white.opacity(0.08), in: Circle())
                }
                .buttonStyle(.plain)
                .help("Switch to voice listening")
                .accessibilityLabel("Switch to voice")

                Button {
                    onSubmit(viewModel.inputText)
                } label: {
                    Image(systemName: "arrow.up")
                        .font(.system(size: 12, weight: .bold))
                        .foregroundStyle(.black)
                        .frame(width: 28, height: 28)
                        .background(
                            viewModel.inputText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                                ? Color.white.opacity(0.32)
                                : Color.white,
                            in: Circle()
                        )
                }
                .buttonStyle(.plain)
                .disabled(viewModel.inputText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                .accessibilityLabel("Send command")
            }
            .padding(.horizontal, 16)
            .padding(.bottom, 12)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        // Solid black on every macOS version, so the bar reads as part of the notch. Liquid Glass
        // is deliberately not used here: its rim drew a pale line along the top edge.
        .background(Color.black)
        .overlay {
            // Hairline on the left, bottom and right only. The top is left unstroked so the bar
            // sits flush against the bezel with no pale line.
            barShape
                .strokeBorder(Color.white.opacity(0.11), lineWidth: 0.75)
                .mask {
                    Rectangle().padding(.top, NotchBarLayout.openTopInset)
                }
                .allowsHitTesting(false)
        }
        .clipShape(barShape)
        .contentShape(barShape)
        // Clicks on the bar's own empty area stay with the bar (and focus the field) instead of
        // falling through to the dismiss handler behind it.
        .onTapGesture { isFieldFocused = true }
        .shadow(color: Color.black.opacity(0.32), radius: 12, y: 5)
        .padding(.horizontal, NotchBarLayout.sidePadding)
        .padding(.bottom, NotchBarLayout.bottomPadding)
        .background {
            // The transparent shadow margins belong to the panel, so a click there never reaches
            // the app underneath. Treat it like any other click outside the bar and dismiss.
            Color.clear
                .contentShape(Rectangle())
                .onTapGesture { onDismiss() }
        }
        .task(id: viewModel.focusTrigger) {
            try? await Task.sleep(nanoseconds: 35_000_000)
            isFieldFocused = true
        }
        .scaleEffect(
            x: viewModel.isExpanded ? 1.0 : 0.90,
            y: viewModel.isExpanded ? 1.0 : 0.72,
            anchor: .top
        )
        .opacity(viewModel.isExpanded ? 1.0 : 0.0)
        .offset(y: viewModel.isExpanded ? 0 : -10)
        .animation(
            NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
                ? nil
                : (viewModel.isExpanded
                   ? .spring(response: 0.26, dampingFraction: 0.84)
                   : .easeOut(duration: 0.14)),
            value: viewModel.isExpanded
        )
        .onExitCommand {
            onDismiss()
        }
        .environment(\.colorScheme, .dark)
    }
}
