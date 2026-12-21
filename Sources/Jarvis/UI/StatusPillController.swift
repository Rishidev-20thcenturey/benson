import AppKit
import AVFoundation
import Combine
import QuartzCore
import SwiftUI

/// Display state of Benson's single unified top floating bar.
public enum UnifiedBarDisplayMode: Equatable, Sendable {
    case hidden
    case ready(isOpenMic: Bool)
    case typing(isSteering: Bool)
    case undoChip
    case working
}

/// Floating panel that stays non-activating and non-key while resting, listening, or working,
/// and dynamically accepts keyboard focus ONLY while inline typing mode is open.
private final class StatusPillPanel: NSPanel {
    var allowsKeyFocus: Bool = false
    var onEscapePressed: (() -> Void)?

    override var canBecomeKey: Bool { allowsKeyFocus }
    override var canBecomeMain: Bool { false }

    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        frameRect
    }

    override func cancelOperation(_ sender: Any?) {
        onEscapePressed?()
    }
}

/// Ensures first-click responsiveness on the non-activating bar (mic button, type box, Stop, Resume, Confirm)
/// even while another application is frontmost.
private final class UnifiedBarHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

/// Observable presentation, geometry, and inline command-input state for the unified top bar.
@MainActor
private final class UnifiedBarState: ObservableObject {
    @Published var isVisible: Bool = false
    @Published var isPresented: Bool = false
    @Published var isTyping: Bool = false
    @Published var isSteeringMode: Bool = false
    @Published var inputText: String = ""
    @Published var placeholder: String = "Ask Benson anything…"
    @Published var focusTrigger: Int = 0
    @Published var hotkeyHint: String = "⌥ Space"
    @Published var hotkeySpokenName: String? = "Option + Space"
    @Published var alwaysShowCommandBar: Bool = RestingTypeBarSettings.isEnabled()
    @Published var isNotchDocked: Bool = false
    @Published var notchHeight: CGFloat = 0
    @Published var notchWidth: CGFloat = 0
    @Published var topBleed: CGFloat = 0
    /// How big the bar is drawn: tucked into the notch, a small pill, or the full bar.
    @Published var form: TopBarForm = .full
    /// Distance from the top of the window to the top of the bar (or, when `opensAbove`, from the
    /// bottom of the window to the bottom of the bar).
    @Published var barEdgeInset: CGFloat = 6
    /// The bar sits in the lower half of its display: cards open above it, and it grows upward.
    @Published var opensAbove: Bool = false
    /// Distance from the bar's resting center to the left and right limits of its display, so
    /// wider content (typing, a confirmation) shifts inward instead of running off screen.
    @Published var leftRoom: CGFloat = 100_000
    @Published var rightRoom: CGFloat = 100_000
    @Published var isAtTopCenter: Bool = true

    /// Horizontal shift that keeps something `width` wide, centered on the bar, on screen.
    func offset(forWidth width: CGFloat) -> CGFloat {
        TopBarGeometry.centeringOffset(width: width, leftRoom: leftRoom, rightRoom: rightRoom)
    }
}

/// Unified pure-black top morphing command & status bar:
/// - Ready / Open-Mic: compact always-available input prompt ("Ask Benson…") + live voice indicator
///   inside the bar (calm when asleep, sky-blue & voice-reactive bars when open-mic is active)
/// - Typing / Steering: expands smoothly in place to accept typed commands or live mid-task steering
/// - Working: morphs in place into Benson's inline luminous 5-petal blue orb + fixed-vocabulary status
///   verb ("Listening", "Thinking", "Opening YouTube", "Clicking", "Paused") + Stop / Resume / Dismiss
/// - Guide Mode, Undo chip, SafetyGate Confirm popover, and Background Browser Mini-PiP all share the same surface
/// - Live Stealth on Screen Share (`sharingType = .none` while typing or when Stealth is enabled)
@MainActor
public final class StatusPillController: NSObject, NSWindowDelegate {
    public static let shared = StatusPillController()

    private static let syntheticEventTag: Int64 = 0x4A52_5653_0001
    private static let maxHistoryCount = 30
    /// Width of the bar while resting or working (wider only for a notch over 220 pt). The reply card
    /// uses the same width, so a reply reads as part of the bar.
    public nonisolated static let compactBarWidth: CGFloat = 264
    private static let compactPanelWidth: CGFloat = 420
    private static let confirmPanelWidth: CGFloat = 468
    private static let typingPanelWidth: CGFloat = NotchBarLayout.barWidth + NotchBarLayout.sidePadding * 2.0
    private static let compactRowHeight: CGFloat = 36
    private static let floatingCompactRowHeight: CGFloat = 38
    private static let typingRowHeight: CGFloat = 48
    /// Transparent space between the bar and the window edge it hangs from, for the appear animation.
    private static let barEdgePadding: CGFloat = 6
    /// Transparent space on the far side of the bar. Nothing is drawn there: the bar has no shadow.
    private static let barFarPadding: CGFloat = 8
    /// Space the confirmation card and the background tab preview need next to the bar.
    private static let confirmCardExtent: CGFloat = 310
    private static let backgroundTabCardExtent: CGFloat = 166
    /// Widths of what can sit next to the bar, so it can be kept on screen.
    nonisolated static let confirmCardWidth: CGFloat = 336
    nonisolated static let backgroundTabCardWidth: CGFloat = 192
    nonisolated static let pausedRowWidth: CGFloat = 344
    nonisolated static let undoRowMaxWidth: CGFloat = 296
    /// How long the pointer rests on the small bar before it opens up.
    private static let hoverDwellNanos: UInt64 = 150_000_000
    /// How long the full bar stays open after the pointer leaves or Benson finishes.
    private static let collapseDelayNanos: UInt64 = 700_000_000
    /// Long enough for the bar's spring to settle before its window shrinks to fit.
    private static let panelShrinkDelay: TimeInterval = 0.36

    /// Where everything in the bar's window went on the last sync, in AppKit screen coordinates.
    private struct BarLayout {
        let screen: TopBarScreen
        /// The full bar at rest, where the user placed it.
        let restFrame: CGRect
        let panelFrame: CGRect
        /// The bar as currently drawn (its size depends on the form and the state).
        let barRect: CGRect
        /// The confirmation card or background tab preview next to the bar, if one is showing.
        let cardRect: CGRect?
        let opensAbove: Bool
        let form: TopBarForm
        /// Where the pointer counts as being on the bar (it keeps the full bar open).
        let hoverZone: CGRect
    }

    /// One press on the bar, from mouse down to mouse up.
    private struct PointerSession {
        let startMouse: CGPoint
        let startBarFrame: CGRect
        let isSynthetic: Bool
        var isMoving = false
        var isReleased = false
        var barFrame: CGRect?
        var screenFrame: CGRect?
    }

    private var panel: StatusPillPanel?
    private let barState = UnifiedBarState()
    private var cancellables: Set<AnyCancellable> = []
    private var observers: [(center: NotificationCenter, token: NSObjectProtocol)] = []
    private var hideDebounceTask: Task<Void, Never>?
    private var presentTask: Task<Void, Never>?
    private var panelShrinkTask: Task<Void, Never>?
    private var panelShrinkAllowedAt: Date?
    private var syntheticBackoffTask: Task<Void, Never>?
    private var hoverDwellTask: Task<Void, Never>?
    private var hoverPollTask: Task<Void, Never>?
    private var collapseHoldTask: Task<Void, Never>?
    private var isPointerOverBar = false
    private var wasActiveExpanded = false
    private var isPopoverOpen = false
    private weak var popoverWindow: NSWindow?
    /// Lets the snapshot tests place the bar on a made-up display, and show it as if hovered.
    var snapshotScreenOverride: (screen: TopBarScreen, notchWidth: CGFloat)?
    var snapshotForcesPointerOver = false
    private var visibilityToken: UInt64 = 0
    private var isTemporarilyDodged: Bool = false
    private var isSyntheticBackedOff: Bool = false
    private var pinnedScreenFrame: NSRect?
    private var pointer: PointerSession?
    private var mouseUpMonitor: Any?
    private var layout: BarLayout?
    private var lastAnnouncedRestFrame: CGRect?
    private var previousApp: NSRunningApplication?
    private var commandHistory: [String] = []
    private var historyIndex: Int?
    private var draftBeforeHistory: String = ""
    private var placeholderIndex: Int = 0
    private var lastKnownAlwaysShow: Bool = RestingTypeBarSettings.isEnabled()

    /// Fixed, transcription-free set of 1-word action labels permitted in the floating status bar during `.acting`.
    public nonisolated static let allowedActingLabels: Set<String> = [
        "Opening", "Clicking", "Typing", "Scrolling", "Searching", "Reading", "Waiting", "Working", "Noted",
        PausePolicy.pausedStatusLabel
    ]

    /// Resolves the floating status title to a strict fixed-word vocabulary so spoken user transcripts
    /// or arbitrary target strings never flash inside the bar.
    public nonisolated static func resolvedStatusTitle(
        phase: JarvisPhase,
        liveStatusText: String,
        isScreenRecording: Bool,
        recordingCountdown: Int?,
        isGuideActive: Bool,
        guideProgressLabel: String,
        liveStatusTarget: String = "",
        errorLabel: String? = nil
    ) -> String {
        if let cd = recordingCountdown, cd > 0 {
            return "Recording in \(cd)…"
        }
        if isScreenRecording && phase == .sleeping {
            return "Recording"
        }
        // A recent failure owns the bar until it is dismissed or something new starts.
        if let errorLabel, phase == .error || phase == .sleeping {
            let clean = errorLabel.trimmingCharacters(in: .whitespacesAndNewlines)
            return clean.isEmpty ? "Error" : String(clean.prefix(24))
        }
        switch phase {
        case .listening:
            return "Listening"
        case .thinking:
            return "Thinking"
        case .acting:
            let live = liveStatusText.trimmingCharacters(in: .whitespacesAndNewlines)
            guard allowedActingLabels.contains(live) else { return "Working" }
            // Verb plus a known app or site ("Opening YouTube"). The target only ever comes from
            // Benson's own table of apps and sites, never from the transcript or the screen.
            if live == "Opening", let target = sanitizedPillTarget(liveStatusTarget) {
                return "Opening \(target)"
            }
            return live
        case .confirming:
            return "Confirm action"
        case .error:
            return "Error"
        case .sleeping:
            if isGuideActive {
                return "Guide \(guideProgressLabel)"
            }
            return "Working"
        }
    }

    /// Accepts only short, plain names for the bar ("YouTube", "Google Chrome", "poki.com").
    public nonisolated static func sanitizedPillTarget(_ raw: String) -> String? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard (2...24).contains(trimmed.count),
              trimmed.allSatisfy({ $0.isLetter || $0.isNumber || $0 == " " || $0 == "." || $0 == "-" }) else {
            return nil
        }
        return trimmed
    }

    /// The known app or site a command names, resolved through the same fixed table the instant
    /// "open X" commands use. Returns nil for anything that is not in that table.
    public nonisolated static func knownTarget(inCommand command: String) -> String? {
        let edgeTrim = CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: ".!?,;:"))
        var low = command.lowercased().trimmingCharacters(in: edgeTrim)
        guard !low.isEmpty, !WakeAndSTTManager.looksLikeThirdPersonOrHypothetical(low) else { return nil }
        for polite in ["please ", "can you ", "could you ", "would you "] where low.hasPrefix(polite) {
            low = String(low.dropFirst(polite.count))
            break
        }
        func label(_ target: SpeculativeTarget?) -> String? {
            switch target {
            case .app(let name): return sanitizedPillTarget(name)
            case .url(_, let name): return sanitizedPillTarget(name)
            case .none: return nil
            }
        }
        if let lead = label(WakeAndSTTManager.extractSpeculativeTarget(from: low)) {
            return lead
        }
        for prefix in VoiceLexicon.active.lexicon.endpoint.instantNavigationPrefixes where low.hasPrefix(prefix) {
            var rest = String(low.dropFirst(prefix.count)).trimmingCharacters(in: edgeTrim)
            for article in ["the ", "my "] where rest.hasPrefix(article) {
                rest = String(rest.dropFirst(article.count))
            }
            if rest.split(separator: " ").count <= 2, let direct = label(WakeAndSTTManager.resolveSiteOrAppTarget(for: rest)) {
                return direct
            }
        }
        return nil
    }

    /// True when the compact undo chip should own the bar instead of the full working row.
    /// An active error, user pause, confirmation, recording or guide always takes priority.
    public nonisolated static func showsUndoChipOnly(
        phase: JarvisPhase,
        canUndoLastTask: Bool,
        hasPendingConfirmation: Bool,
        isScreenRecording: Bool,
        recordingCountdown: Int?,
        isGuideActive: Bool,
        errorPillLabel: String?,
        pausedByUserTakeover: Bool
    ) -> Bool {
        canUndoLastTask
            && phase == .sleeping
            && !hasPendingConfirmation
            && !isScreenRecording
            && (recordingCountdown ?? 0) == 0
            && !isGuideActive
            && errorPillLabel == nil
            && !pausedByUserTakeover
    }

    /// True when any higher-priority bar content (active phase, error, user pause, confirm, undo,
    /// recording or guide) should take the bar instead of the ready/open-mic state.
    public nonisolated static func hasBlockingPillContent(
        phase: JarvisPhase,
        hasPendingConfirmation: Bool,
        isScreenRecording: Bool,
        recordingCountdown: Int?,
        canUndoLastTask: Bool,
        errorPillLabel: String?,
        pausedByUserTakeover: Bool,
        isGuideActive: Bool
    ) -> Bool {
        phase == .listening
            || phase == .thinking
            || phase == .acting
            || phase == .confirming
            || phase == .error
            || hasPendingConfirmation
            || isScreenRecording
            || (recordingCountdown ?? 0) > 0
            || canUndoLastTask
            || errorPillLabel != nil
            || pausedByUserTakeover
            || isGuideActive
    }

    /// True when open-mic follow-up listening is active and no higher-priority content owns the bar.
    public nonisolated static func showsOpenMicIndicator(
        phase: JarvisPhase,
        isSessionAwake: Bool,
        isListeningEnabled: Bool,
        isPausedForLock: Bool,
        hasOtherPillContent: Bool
    ) -> Bool {
        phase == .sleeping && isSessionAwake && isListeningEnabled && !isPausedForLock && !hasOtherPillContent
    }

    /// Pure display-mode resolver for the unified top bar.
    public nonisolated static func resolvedUnifiedBarMode(
        isTyping: Bool,
        isSteeringTyping: Bool,
        alwaysShowCommandBar: Bool,
        phase: JarvisPhase,
        isSessionAwake: Bool,
        isListeningEnabled: Bool,
        isPausedForLock: Bool,
        hasPendingConfirmation: Bool,
        isScreenRecording: Bool,
        recordingCountdown: Int?,
        canUndoLastTask: Bool,
        errorPillLabel: String?,
        pausedByUserTakeover: Bool,
        isGuideActive: Bool
    ) -> UnifiedBarDisplayMode {
        if isTyping {
            return .typing(isSteering: isSteeringTyping)
        }
        if showsUndoChipOnly(
            phase: phase,
            canUndoLastTask: canUndoLastTask,
            hasPendingConfirmation: hasPendingConfirmation,
            isScreenRecording: isScreenRecording,
            recordingCountdown: recordingCountdown,
            isGuideActive: isGuideActive,
            errorPillLabel: errorPillLabel,
            pausedByUserTakeover: pausedByUserTakeover
        ) {
            return .undoChip
        }
        if hasBlockingPillContent(
            phase: phase,
            hasPendingConfirmation: hasPendingConfirmation,
            isScreenRecording: isScreenRecording,
            recordingCountdown: recordingCountdown,
            canUndoLastTask: canUndoLastTask,
            errorPillLabel: errorPillLabel,
            pausedByUserTakeover: pausedByUserTakeover,
            isGuideActive: isGuideActive
        ) {
            return .working
        }
        let openMic = showsOpenMicIndicator(
            phase: phase,
            isSessionAwake: isSessionAwake,
            isListeningEnabled: isListeningEnabled,
            isPausedForLock: isPausedForLock,
            hasOtherPillContent: false
        )
        if openMic {
            return .ready(isOpenMic: true)
        }
        return alwaysShowCommandBar ? .ready(isOpenMic: false) : .hidden
    }

    /// Left edge of the panel for a placement on a given screen.
    public nonisolated static func panelOriginX(
        placement: StatusPillPlacement,
        screenFrame: NSRect,
        panelWidth: CGFloat,
        margin: CGFloat = 8
    ) -> CGFloat {
        switch placement {
        case .topLeft:
            return screenFrame.minX + margin
        case .topCenter:
            return screenFrame.midX - panelWidth / 2.0
        case .topRight:
            return screenFrame.maxX - panelWidth - margin
        }
    }

    /// Width of the full bar at rest: the compact bar width, or wider for a notch over 220 pt.
    public nonisolated static func restingBarWidth(notchWidth: CGFloat) -> CGFloat {
        max(compactBarWidth, notchWidth + 44)
    }

    /// Width of the full bar in a state, for keeping it on screen. Rows that size themselves
    /// (undo, guide) use their widest.
    nonisolated static func fullBarWidth(mode: UnifiedBarDisplayMode, notchWidth: CGFloat, isPaused: Bool) -> CGFloat {
        let resting = restingBarWidth(notchWidth: notchWidth)
        switch mode {
        case .typing: return NotchBarLayout.barWidth
        case .undoChip: return max(undoRowMaxWidth, notchWidth + 28)
        case .working: return isPaused ? pausedRowWidth : resting
        case .ready, .hidden: return resting
        }
    }

    /// The screen the user is working on: the one under the mouse, else the main one.
    public nonisolated static func screenFrameInUse(mouseLocation: NSPoint, screenFrames: [NSRect]) -> NSRect? {
        screenFrames.first(where: { $0.contains(mouseLocation) }) ?? screenFrames.first
    }

    private override init() {
        super.init()
    }

    /// True while inline typing / steering mode is active inside the unified bar.
    public var isCommandBarVisible: Bool {
        barState.isTyping && (panel?.isVisible ?? false)
    }

    public func start(appState: AppState) {
        cancellables.removeAll()
        for entry in observers { entry.center.removeObserver(entry.token) }
        observers.removeAll()

        lastKnownAlwaysShow = RestingTypeBarSettings.isEnabled()
        barState.alwaysShowCommandBar = lastKnownAlwaysShow

        appState.$phase
            .combineLatest(appState.$pendingConfirmation, appState.$canUndoLastTask, appState.$backgroundPiPThumbnail)
            .combineLatest(appState.$isScreenRecording, appState.$screenRecordingCountdown)
            .combineLatest(GuideModeController.shared.$activeSteps)
            .receive(on: RunLoop.main)
            .sink { [weak self] _, _ in
                self?.sync(appState: appState)
            }
            .store(in: &cancellables)

        appState.$isSessionAwake
            .combineLatest(appState.$errorPillLabel, appState.$topBarPositions, appState.$isWakeListeningEnabled)
            .combineLatest(appState.$isListeningPausedForLock, appState.$pausedByUserTakeover, appState.$replyText.map { $0 != nil }.removeDuplicates())
            .receive(on: RunLoop.main)
            .sink { [weak self] _, _, _, _ in
                self?.sync(appState: appState)
            }
            .store(in: &cancellables)

        appState.$notchBarHotkey
            .combineLatest(appState.$failedNotchBarHotkey)
            .receive(on: RunLoop.main)
            .sink { [weak self] _, _ in
                self?.refreshHotkeyLabels(appState: appState)
            }
            .store(in: &cancellables)

        // C17a: Live Stealth on Screen Share sharingType toggle (typing always stays .none).
        appState.$stealthOnScreenShare
            .receive(on: RunLoop.main)
            .sink { [weak self] stealth in
                guard let self else { return }
                let hideFromCapture = stealth || self.barState.isTyping
                self.panel?.sharingType = hideFromCapture ? .none : .readOnly
            }
            .store(in: &cancellables)

        observe(NotificationCenter.default, UserDefaults.didChangeNotification) { controller in
            let enabled = RestingTypeBarSettings.isEnabled()
            guard enabled != controller.lastKnownAlwaysShow else { return }
            controller.lastKnownAlwaysShow = enabled
            controller.barState.alwaysShowCommandBar = enabled
            controller.sync(appState: appState)
        }

        observe(NSWorkspace.shared.notificationCenter, NSWorkspace.activeSpaceDidChangeNotification) { controller in
            if !controller.barState.isTyping && !controller.hasPillContent(appState: appState) {
                controller.pinnedScreenFrame = nil
            }
            controller.sync(appState: appState)
            if let panel = controller.panel, controller.isActiveState(appState: appState), !controller.isTemporarilyDodged, !controller.isSyntheticBackedOff {
                panel.orderFrontRegardless()
            }
        }

        observe(NSWorkspace.shared.notificationCenter, NSWorkspace.didActivateApplicationNotification) { controller in
            // While idle on the ready bar, follow the user smoothly when they switch displays.
            if !controller.barState.isTyping && !controller.hasPillContent(appState: appState) {
                controller.pinnedScreenFrame = nil
                controller.sync(appState: appState)
            }
        }

        observe(NotificationCenter.default, NSApplication.didChangeScreenParametersNotification) { controller in
            controller.pinnedScreenFrame = nil
            controller.sync(appState: appState)
        }

        // The menu bar panel drops from Benson's icon on the right of the menu bar. While it is
        // open the bar stays out of its way.
        observe(NotificationCenter.default, NSPopover.willShowNotification) { controller in
            controller.isPopoverOpen = true
            controller.sync(appState: appState)
        }
        let shown = NotificationCenter.default.addObserver(forName: NSPopover.didShowNotification, object: nil, queue: .main) { [weak self] note in
            // Delivered on the main queue.
            nonisolated(unsafe) let object = note.object
            MainActor.assumeIsolated {
                guard let self else { return }
                self.isPopoverOpen = true
                self.popoverWindow = (object as? NSPopover)?.contentViewController?.view.window
                self.sync(appState: appState)
            }
        }
        observers.append((center: NotificationCenter.default, token: shown))
        observe(NotificationCenter.default, NSPopover.didCloseNotification) { controller in
            controller.isPopoverOpen = false
            controller.popoverWindow = nil
            controller.sync(appState: appState)
        }

        refreshHotkeyLabels(appState: appState)
        ensurePanelCreated(appState: appState)
        sync(appState: appState)
    }

    private func observe(
        _ center: NotificationCenter,
        _ name: Notification.Name,
        _ handler: @escaping @MainActor @Sendable (StatusPillController) -> Void
    ) {
        let token = center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in
                guard let self else { return }
                handler(self)
            }
        }
        observers.append((center: center, token: token))
    }

    private func refreshHotkeyLabels(appState: AppState) {
        let name = appState.commandShortcut.name
        let hint = name.map { RestingTypeBarLayout.keycapHint(forHotkeyName: $0) } ?? "Type"
        if barState.hotkeySpokenName != name { barState.hotkeySpokenName = name }
        if barState.hotkeyHint != hint { barState.hotkeyHint = hint }
    }

    /// Synchronously show/update the unified bar on the current MainActor turn.
    public func syncNow(appState: AppState = .shared) {
        sync(appState: appState)
    }

    // MARK: - Inline Command & Steering Bar API

    public func recordCommandHistory(_ raw: String) {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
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
            barState.inputText = commandHistory[nextIdx]
        } else {
            draftBeforeHistory = barState.inputText
            let lastIdx = commandHistory.count - 1
            historyIndex = lastIdx
            barState.inputText = commandHistory[lastIdx]
        }
    }

    public func navigateHistoryDown() {
        guard let idx = historyIndex else { return }
        if idx + 1 < commandHistory.count {
            let nextIdx = idx + 1
            historyIndex = nextIdx
            barState.inputText = commandHistory[nextIdx]
        } else {
            historyIndex = nil
            barState.inputText = draftBeforeHistory
        }
    }

    public func toggleCommandBar() {
        if isCommandBarVisible {
            hideCommandBar(restoreFocus: true)
        } else {
            showCommandBar()
        }
    }

    public func showCommandBar(preferredPreviousApp: NSRunningApplication? = nil) {
        let appState = AppState.shared
        LocalClickServer.prewarmIfEnabled()
        // Remember whatever app the user was working in BEFORE taking keyboard focus to type.
        if let preferredPreviousApp {
            previousApp = preferredPreviousApp
        } else if let front = NSWorkspace.shared.frontmostApplication,
                  front.bundleIdentifier != Bundle.main.bundleIdentifier {
            previousApp = front
        }

        // Pin to the display under the pointer when entering typing mode.
        pinnedScreenFrame = Self.screenFrameInUse(
            mouseLocation: NSEvent.mouseLocation,
            screenFrames: NSScreen.screens.map(\.frame)
        )
        syntheticBackoffTask?.cancel()
        syntheticBackoffTask = nil
        isSyntheticBackedOff = false
        cancelPointerSession()

        barState.isSteeringMode = JarvisOrchestrator.shared.hasRunningTask
        barState.placeholder = ThingsToTry.placeholder(forIndex: placeholderIndex)
        placeholderIndex += 1
        barState.inputText = ""
        historyIndex = nil
        draftBeforeHistory = ""
        barState.isTyping = true
        barState.focusTrigger += 1

        sync(appState: appState)
        guard let panel, !isRenderingSnapshot else { return }
        panel.allowsKeyFocus = true
        panel.level = NotchCommandBarController.panelWindowLevel
        panel.sharingType = .none
        // `ignoresMouseEvents` is never set on this window, so clicks on its transparent parts
        // pass through to whatever is underneath.
        NSApp.activate(ignoringOtherApps: true)
        panel.makeKeyAndOrderFront(nil)
    }

    /// Set by the snapshot tests: typing opens without taking keyboard focus.
    var isRenderingSnapshot = false

    public func hideCommandBar(restoreFocus: Bool = false) {
        let appState = AppState.shared
        let wasTyping = barState.isTyping
        barState.isTyping = false
        barState.inputText = ""
        historyIndex = nil
        draftBeforeHistory = ""

        if let panel {
            panel.allowsKeyFocus = false
            panel.level = NSWindow.Level(rawValue: NSWindow.Level.statusBar.rawValue + 1)
            panel.sharingType = appState.stealthOnScreenShare ? .none : .readOnly
        }
        if restoreFocus {
            self.restoreFocus(to: previousApp)
        }

        // The window shrinks once the bar's spring has finished collapsing (see `applyPanelFrame`).
        guard wasTyping else { return }
        sync(appState: appState)
    }

    public func windowDidResignKey(_ notification: Notification) {
        guard barState.isTyping else { return }
        hideCommandBar(restoreFocus: false)
    }

    private func restoreFocus(to app: NSRunningApplication?) {
        guard let app, !app.isTerminated else { return }
        NSApp.yieldActivation(to: app)
        _ = app.activate(options: [])
    }

    fileprivate func submitTypedCommand(_ raw: String) {
        let cmd = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        let prev = previousApp
        let wasSteering = JarvisOrchestrator.shared.hasRunningTask
        hideCommandBar(restoreFocus: false)
        guard !cmd.isEmpty else {
            restoreFocus(to: prev)
            return
        }

        recordCommandHistory(cmd)
        restoreFocus(to: prev)
        if wasSteering {
            JarvisOrchestrator.shared.injectSteeringNote(cmd)
        } else {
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

    fileprivate func switchTypingToVoice() {
        let prev = previousApp
        hideCommandBar(restoreFocus: false)
        restoreFocus(to: prev)
        triggerVoiceFromBar()
    }

    fileprivate func handleReadyBarTap() {
        if isCurrentEventSynthetic() {
            triggerSyntheticClickBackoff()
            return
        }
        showCommandBar()
    }

    fileprivate func handleVoiceIndicatorTap(isOpenMic: Bool) {
        if isCurrentEventSynthetic() {
            triggerSyntheticClickBackoff()
            return
        }
        if isOpenMic {
            WakeAndSTTManager.shared.endOpenSessionNow()
        } else {
            triggerVoiceFromBar()
        }
    }

    private func triggerVoiceFromBar() {
        let state = AppState.shared
        if !state.isWakeListeningEnabled {
            let status = AVCaptureDevice.authorizationStatus(for: .audio)
            if status == .authorized {
                state.isListeningPausedForLock = false
                state.isWakeListeningEnabled = true
                state.micFailureNote = nil
                WakeAndSTTManager.shared.startListening()
            } else {
                PopoverMetricsState.shared.onRequestOpenSettingsPopover?()
                return
            }
        }
        WakeAndSTTManager.shared.triggerManualListen()
    }

    private func isCurrentEventSynthetic() -> Bool {
        guard let cg = NSApp.currentEvent?.cgEvent else { return false }
        return cg.getIntegerValueField(.eventSourceUserData) == Self.syntheticEventTag
    }

    private func triggerSyntheticClickBackoff() {
        syntheticBackoffTask?.cancel()
        isSyntheticBackedOff = true
        panel?.orderOut(nil)
        syntheticBackoffTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 2_500_000_000)
            guard !Task.isCancelled, let self else { return }
            self.syntheticBackoffTask = nil
            self.isSyntheticBackedOff = false
            self.sync(appState: AppState.shared)
        }
    }

    // MARK: - Geometry, Hit-Testing & Auto-Dodge

    /// Global macOS top-left rect of the visible bar region (nil when hidden).
    public var visibleCGFrame: CGRect? {
        guard let panel, panel.isVisible, let layout, let primaryH = NSScreen.screens.first?.frame.height else { return nil }
        let appState = AppState.shared
        let rect: CGRect
        if appState.pendingConfirmation != nil || appState.backgroundPiPThumbnail != nil || barState.isTyping {
            rect = panel.frame
        } else {
            // Just the bar, so clicks beside it never trigger needless dodges.
            rect = layout.barRect.insetBy(dx: -8, dy: -7)
        }
        return Self.cgRect(fromAppKit: rect, primaryHeight: primaryH)
    }

    /// True if a global macOS top-left point intersects the currently visible bar panel.
    public func overlapsGlobalPoint(_ pt: CGPoint, padding: CGFloat = 16) -> Bool {
        guard let rect = visibleCGFrame else { return false }
        return rect.insetBy(dx: -padding, dy: -padding).contains(pt)
    }

    private static func cgRect(fromAppKit rect: CGRect, primaryHeight: CGFloat) -> CGRect {
        CGRect(x: rect.minX, y: primaryHeight - rect.maxY, width: rect.width, height: rect.height)
    }

    private func computeConfirmationCardCGFrame() -> CGRect? {
        guard let card = layout?.cardRect, let primaryH = NSScreen.screens.first?.frame.height else { return nil }
        return Self.cgRect(fromAppKit: card, primaryHeight: primaryH)
    }

    private func syncConfirmationCardAccessibility(appState: AppState) {
        if appState.pendingConfirmation != nil {
            AccessibilityEngine.setConfirmationCardVisible(true, cgFrame: computeConfirmationCardCGFrame())
        } else {
            AccessibilityEngine.setConfirmationCardVisible(false)
        }
    }

    /// True if a global macOS top-left point lands on (or within `padding` of) an active confirmation card.
    public func overlapsActiveConfirmation(_ pt: CGPoint, padding: CGFloat = 12) -> Bool {
        guard AppState.shared.pendingConfirmation != nil else { return false }
        if panel != nil, let rect = computeConfirmationCardCGFrame() {
            return rect.insetBy(dx: -padding, dy: -padding).contains(pt)
        }
        return AccessibilityEngine.isPointInsideActiveConfirmationCard(pt, padding: padding)
    }

    /// Briefly yields the floating bar panel during a hit-test / click / drag targeting the area
    /// around the bar so it NEVER blocks clicks or trips SafetyGate.
    public func withTemporaryDodge<T>(for point: CGPoint, _ body: @MainActor () async -> T) async -> T {
        guard AppState.shared.pendingConfirmation == nil,
              !barState.isTyping,
              overlapsGlobalPoint(point, padding: 36),
              let panel, panel.isVisible else {
            return await body()
        }
        isTemporarilyDodged = true
        // Ordered out, the panel cannot take the click. (`ignoresMouseEvents` stays unset so the
        // transparent parts of the window keep passing clicks through.)
        panel.orderOut(nil)
        CATransaction.flush()
        try? await Task.sleep(nanoseconds: 25_000_000)
        defer {
            self.isTemporarilyDodged = false
            if !self.isSyntheticBackedOff && self.isActiveState(appState: AppState.shared) {
                panel.orderFrontRegardless()
            }
        }
        return await body()
    }

    /// Where the bar sits, for anything that follows it (the reply card).
    public struct Anchor: Equatable, Sendable {
        /// The display, in AppKit screen coordinates.
        public let screenFrame: CGRect
        /// The full bar at rest, in AppKit screen coordinates.
        public let barFrame: CGRect
        /// The bar is in the lower half of its display, so cards open above it.
        public let opensAbove: Bool
    }

    /// The bar's place on the display it is on, or would appear on. Nil without displays.
    public func currentAnchor(appState: AppState = .shared) -> Anchor? {
        if let layout, panel?.isVisible == true {
            return Anchor(screenFrame: layout.screen.frame, barFrame: layout.restFrame, opensAbove: layout.opensAbove)
        }
        guard let placement = resolvePlacement(appState: appState, adoptPinned: false) else { return nil }
        let rest = placement.restFrame
        return Anchor(
            screenFrame: placement.screen.frame,
            barFrame: rest,
            opensAbove: TopBarGeometry.cardsOpenAbove(barFrame: rest, on: placement.screen)
        )
    }

    /// The display the bar is on, for Settings.
    public var currentDisplayKey: String? {
        layout?.screen.key ?? resolvePlacement(appState: .shared, adoptPinned: false)?.screen.key
    }

    /// Puts the bar back at top center on every display.
    public func moveToTopCenter() {
        cancelPointerSession()
        AppState.shared.resetTopBarPosition()
    }

    public func hide() {
        visibilityToken &+= 1
        hideDebounceTask?.cancel()
        hideDebounceTask = nil
        presentTask?.cancel()
        presentTask = nil
        cancelPanelShrink()
        syntheticBackoffTask?.cancel()
        syntheticBackoffTask = nil
        cancelPointerSession()
        endPointerHover()
        collapseHoldTask?.cancel()
        collapseHoldTask = nil
        isTemporarilyDodged = false
        isSyntheticBackedOff = false
        barState.isTyping = false
        barState.isPresented = false
        barState.isVisible = false
        if let panel {
            panel.allowsKeyFocus = false
            panel.orderOut(nil)
        }
        AccessibilityEngine.setConfirmationCardVisible(false)
    }

    /// Everything that shows active/blocking bar content (working, error, user pause, confirm, undo, recording, or guide).
    private func hasPillContent(appState: AppState) -> Bool {
        Self.hasBlockingPillContent(
            phase: appState.phase,
            hasPendingConfirmation: appState.pendingConfirmation != nil,
            isScreenRecording: appState.isScreenRecording,
            recordingCountdown: appState.screenRecordingCountdown,
            canUndoLastTask: appState.canUndoLastTask,
            errorPillLabel: appState.errorPillLabel,
            pausedByUserTakeover: appState.pausedByUserTakeover,
            isGuideActive: GuideModeController.shared.isActive
        )
    }

    private func currentDisplayMode(appState: AppState) -> UnifiedBarDisplayMode {
        Self.resolvedUnifiedBarMode(
            isTyping: barState.isTyping,
            isSteeringTyping: barState.isSteeringMode,
            alwaysShowCommandBar: barState.alwaysShowCommandBar,
            phase: appState.phase,
            isSessionAwake: appState.isSessionAwake,
            isListeningEnabled: appState.isWakeListeningEnabled,
            isPausedForLock: appState.isListeningPausedForLock,
            hasPendingConfirmation: appState.pendingConfirmation != nil,
            isScreenRecording: appState.isScreenRecording,
            recordingCountdown: appState.screenRecordingCountdown,
            canUndoLastTask: appState.canUndoLastTask,
            errorPillLabel: appState.errorPillLabel,
            pausedByUserTakeover: appState.pausedByUserTakeover,
            isGuideActive: GuideModeController.shared.isActive
        )
    }

    private func isActiveState(appState: AppState) -> Bool {
        currentDisplayMode(appState: appState) != .hidden
    }

    private func basePanelWidth(for appState: AppState) -> CGFloat {
        if barState.isTyping {
            return Self.typingPanelWidth
        }
        if appState.pendingConfirmation != nil {
            return Self.confirmPanelWidth
        }
        return Self.compactPanelWidth
    }

    /// The confirmation card or the background tab preview, when one shows next to the bar.
    private func cardInfo(for appState: AppState) -> (width: CGFloat, extent: CGFloat)? {
        if appState.pendingConfirmation != nil {
            return (Self.confirmCardWidth, Self.confirmCardExtent)
        }
        if appState.backgroundPiPThumbnail != nil && !barState.isTyping {
            return (Self.backgroundTabCardWidth, Self.backgroundTabCardExtent)
        }
        return nil
    }

    // MARK: - Placement

    private struct Placement {
        let nsScreen: NSScreen?
        let screen: TopBarScreen
        let notchWidth: CGFloat
        let notchHeight: CGFloat
        let topBleed: CGFloat
        let spot: TopBarSpot
        /// The full bar at rest where the user placed it (or where it is being dragged).
        let restFrame: CGRect
        var hasNotch: Bool { notchHeight > 0 && notchWidth > 0 }
    }

    /// Picks the display (pinned while busy, else the one in use, else the main one) and the
    /// bar's resting frame on it.
    private func resolvePlacement(appState: AppState, adoptPinned: Bool) -> Placement? {
        if let override = snapshotScreenOverride {
            let ts = override.screen
            let notchH = ts.safeAreaTop
            let size = CGSize(width: Self.restingBarWidth(notchWidth: override.notchWidth), height: Self.floatingCompactRowHeight)
            let spot = appState.topBarPositions.spot(forDisplay: ts.key)
            let rest = (pointer?.isMoving == true ? pointer?.barFrame : nil)
                ?? TopBarGeometry.barFrame(for: spot, barSize: size, on: ts)
            return Placement(nsScreen: nil, screen: ts, notchWidth: override.notchWidth, notchHeight: notchH,
                             topBleed: NotchBarLayout.topBleed, spot: spot, restFrame: rest)
        }
        let screens = NSScreen.screens
        let frames = screens.map(\.frame)
        var pinned = pinnedScreenFrame
        if let moving = pointer, moving.isMoving, let frame = moving.screenFrame {
            pinned = frame
        }
        guard let index = TopBarGeometry.screenIndex(pinnedFrame: pinned, mouseLocation: NSEvent.mouseLocation, frames: frames) else {
            return nil
        }
        let screen = screens[index]
        if adoptPinned { pinnedScreenFrame = screen.frame }
        let ts = TopBarDisplay.screen(screen)
        let notchH = screen.safeAreaInsets.top
        let notchW = RestingTypeBarLayout.notchWidth(
            screenWidth: screen.frame.width,
            notchTop: notchH,
            leftAreaWidth: screen.auxiliaryTopLeftArea?.width,
            rightAreaWidth: screen.auxiliaryTopRightArea?.width
        )
        let size = CGSize(width: Self.restingBarWidth(notchWidth: notchW), height: Self.floatingCompactRowHeight)
        let spot = appState.topBarPositions.spot(forDisplay: ts.key)
        let rest: CGRect
        if let moving = pointer, moving.isMoving, let frame = moving.barFrame {
            rest = frame
        } else {
            rest = TopBarGeometry.barFrame(for: spot, barSize: size, on: ts)
        }
        return Placement(
            nsScreen: screen,
            screen: ts,
            notchWidth: notchW,
            notchHeight: notchH,
            topBleed: NotchBarLayout.resolvedTopBleed(screenFrame: screen.frame, otherScreenFrames: frames),
            spot: spot,
            restFrame: rest
        )
    }

    // MARK: - Pointer: click, drag, hover

    /// Mouse down or drag on the bar (a SwiftUI drag gesture with no minimum distance).
    fileprivate func pointerChanged() {
        guard !barState.isTyping else { return }
        let mouse = NSEvent.mouseLocation
        guard var session = pointer, !session.isReleased else {
            guard let layout else { return }
            pointer = PointerSession(
                startMouse: mouse,
                startBarFrame: layout.restFrame,
                isSynthetic: isCurrentEventSynthetic()
            )
            installMouseUpMonitor()
            return
        }
        // Benson's own synthetic drags never move the bar.
        guard !session.isSynthetic else { return }
        let dx = mouse.x - session.startMouse.x
        let dy = mouse.y - session.startMouse.y
        if !session.isMoving {
            guard hypot(dx, dy) >= TopBarGeometry.dragThreshold else { return }
            session.isMoving = true
            endPointerHover()
        }
        let proposed = session.startBarFrame.offsetBy(dx: dx, dy: dy)
        if let override = snapshotScreenOverride {
            session.barFrame = TopBarGeometry.draggedBarFrame(proposed: proposed, on: override.screen)
            session.screenFrame = override.screen.frame
        } else {
            let screens = NSScreen.screens
            guard let index = TopBarGeometry.screenIndex(for: CGPoint(x: proposed.midX, y: proposed.midY), in: screens.map(\.frame)) else { return }
            let screen = screens[index]
            let notchW = RestingTypeBarLayout.notchWidth(
                screenWidth: screen.frame.width,
                notchTop: screen.safeAreaInsets.top,
                leftAreaWidth: screen.auxiliaryTopLeftArea?.width,
                rightAreaWidth: screen.auxiliaryTopRightArea?.width
            )
            // The bar is a little wider on a display with a wide notch.
            let width = Self.restingBarWidth(notchWidth: notchW)
            let sized = CGRect(x: proposed.midX - width / 2, y: proposed.maxY - proposed.height, width: width, height: proposed.height)
            session.barFrame = TopBarGeometry.draggedBarFrame(proposed: sized, on: TopBarDisplay.screen(screen))
            session.screenFrame = screen.frame
            pinnedScreenFrame = screen.frame
        }
        pointer = session
        sync(appState: AppState.shared)
    }

    /// Mouse up on the bar. A press that never moved is a click; a drag is never a click.
    fileprivate func pointerEnded(onClick: () -> Void) {
        finishPointerSession()
        guard let session = pointer else { return }
        pointer = nil
        if session.isSynthetic {
            triggerSyntheticClickBackoff()
            return
        }
        if !session.isMoving {
            onClick()
        }
    }

    /// Mouse up, seen before SwiftUI hands it to the gesture (and even if the view under the
    /// pointer was replaced mid-drag). Commits a drag; leaves a click to `pointerEnded`.
    private func finishPointerSession() {
        removeMouseUpMonitor()
        guard var session = pointer, !session.isReleased else { return }
        session.isReleased = true
        pointer = session
        guard session.isMoving, let frame = session.barFrame else { return }
        let screen: TopBarScreen?
        if let override = snapshotScreenOverride {
            screen = override.screen
        } else {
            screen = NSScreen.screens.first(where: { $0.frame == session.screenFrame }).map(TopBarDisplay.screen)
        }
        // A drag is never a click, and the gesture's own end may never arrive, so it ends here.
        pointer = nil
        if let screen {
            let spot = TopBarGeometry.spot(forBarFrame: frame, on: screen)
            var positions = AppState.shared.topBarPositions
            positions.setSpot(spot, forDisplay: screen.key)
            if snapshotScreenOverride == nil { pinnedScreenFrame = screen.frame }
            if positions != AppState.shared.topBarPositions {
                AppState.shared.topBarPositions = positions
            }
        }
        // The pointer is still on the bar: it stays open until the pointer leaves.
        beginPointerHover()
    }

    private func cancelPointerSession() {
        removeMouseUpMonitor()
        guard pointer != nil else { return }
        pointer = nil
    }

    private func installMouseUpMonitor() {
        removeMouseUpMonitor()
        mouseUpMonitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseUp]) { [weak self] event in
            MainActor.assumeIsolated {
                self?.finishPointerSession()
            }
            return event
        }
    }

    private func removeMouseUpMonitor() {
        if let monitor = mouseUpMonitor {
            NSEvent.removeMonitor(monitor)
            mouseUpMonitor = nil
        }
    }

    /// The pointer entered the bar. The small bar opens after a short rest, so sweeping across the
    /// top of the screen does not set it off.
    fileprivate func pointerEnteredBar() {
        guard !isPointerOverBar, hoverDwellTask == nil else { return }
        let dwell = (layout?.form ?? .full) == .full ? 0 : Self.hoverDwellNanos
        hoverDwellTask = Task { @MainActor [weak self] in
            if dwell > 0 { try? await Task.sleep(nanoseconds: dwell) }
            guard !Task.isCancelled, let self else { return }
            self.hoverDwellTask = nil
            guard let zone = self.layout?.hoverZone, zone.contains(NSEvent.mouseLocation) else { return }
            self.beginPointerHover()
        }
    }

    private func beginPointerHover() {
        isPointerOverBar = true
        collapseHoldTask?.cancel()
        collapseHoldTask = nil
        sync(appState: AppState.shared)
        // The bar can move away from under the pointer as it opens (out of the notch), so the
        // pointer leaving is checked against the whole area the bar covers, not by SwiftUI.
        hoverPollTask?.cancel()
        hoverPollTask = Task { @MainActor [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 100_000_000)
                guard !Task.isCancelled, let self else { return }
                if self.pointer?.isMoving == true { continue }
                let inside = self.layout?.hoverZone.contains(NSEvent.mouseLocation) ?? false
                guard !inside else { continue }
                self.hoverPollTask = nil
                self.isPointerOverBar = false
                self.startCollapseHold()
                self.sync(appState: AppState.shared)
                return
            }
        }
    }

    private func endPointerHover() {
        hoverDwellTask?.cancel()
        hoverDwellTask = nil
        hoverPollTask?.cancel()
        hoverPollTask = nil
        isPointerOverBar = false
    }

    /// Keeps the full bar open a moment after the pointer leaves or Benson finishes.
    private func startCollapseHold() {
        collapseHoldTask?.cancel()
        collapseHoldTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: Self.collapseDelayNanos)
            guard !Task.isCancelled, let self else { return }
            self.collapseHoldTask = nil
            self.sync(appState: AppState.shared)
        }
    }

    // MARK: - Window frame

    /// Sets the window frame. When the bar shrinks in place, the window keeps its size until the
    /// bar's spring has settled, so the shrinking bar is never cut off.
    private func applyPanelFrame(_ desired: NSRect, to panel: NSPanel, anchoredAtTop: Bool) {
        let current = panel.frame
        guard current != desired else {
            cancelPanelShrink()
            return
        }
        let sameAnchor = abs(current.midX - desired.midX) < 1
            && (anchoredAtTop ? abs(current.maxY - desired.maxY) < 1 : abs(current.minY - desired.minY) < 1)
        let containsDesired = current.insetBy(dx: -0.5, dy: -0.5).contains(desired)
        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        if panel.isVisible, sameAnchor, !reduceMotion, !(pointer?.isMoving ?? false) {
            let grown = current.union(desired)
            if containsDesired || grown != desired {
                if grown != current { panel.setFrame(grown, display: true) }
                let now = Date()
                if let allowed = panelShrinkAllowedAt, now >= allowed {
                    panelShrinkAllowedAt = nil
                    panel.setFrame(desired, display: true)
                    return
                }
                if panelShrinkAllowedAt == nil {
                    panelShrinkAllowedAt = now.addingTimeInterval(Self.panelShrinkDelay)
                    panelShrinkTask?.cancel()
                    panelShrinkTask = Task { @MainActor [weak self] in
                        try? await Task.sleep(nanoseconds: UInt64(Self.panelShrinkDelay * 1_000_000_000) + 10_000_000)
                        guard !Task.isCancelled, let self else { return }
                        self.panelShrinkTask = nil
                        self.sync(appState: AppState.shared)
                    }
                }
                return
            }
        }
        cancelPanelShrink()
        panel.setFrame(desired, display: true)
    }

    private func cancelPanelShrink() {
        panelShrinkTask?.cancel()
        panelShrinkTask = nil
        panelShrinkAllowedAt = nil
    }

    // MARK: - Sync

    private func sync(appState: AppState) {
        let shouldShow = isActiveState(appState: appState) && !isSyntheticBackedOff
        guard shouldShow else {
            pinnedScreenFrame = nil
            AccessibilityEngine.setConfirmationCardVisible(false)
            presentTask?.cancel()
            presentTask = nil
            guard let panel, panel.isVisible else {
                hideDebounceTask?.cancel()
                hideDebounceTask = nil
                if barState.isPresented { barState.isPresented = false }
                if barState.isVisible { barState.isVisible = false }
                return
            }
            guard hideDebounceTask == nil else { return }
            visibilityToken &+= 1
            let token = visibilityToken
            hideDebounceTask = Task { @MainActor [weak self] in
                try? await Task.sleep(nanoseconds: 220_000_000)
                guard !Task.isCancelled, let self, self.visibilityToken == token else { return }
                guard !self.isActiveState(appState: appState) || self.isSyntheticBackedOff else {
                    self.hideDebounceTask = nil
                    return
                }
                let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
                self.barState.isPresented = false
                if !reduceMotion {
                    try? await Task.sleep(nanoseconds: 160_000_000)
                    guard !Task.isCancelled, self.visibilityToken == token else { return }
                    guard !self.isActiveState(appState: appState) || self.isSyntheticBackedOff else {
                        self.hideDebounceTask = nil
                        return
                    }
                }
                self.hideDebounceTask = nil
                self.barState.isVisible = false
                self.cancelPanelShrink()
                self.panel?.allowsKeyFocus = false
                self.panel?.orderOut(nil)
                AccessibilityEngine.setConfirmationCardVisible(false)
            }
            return
        }

        visibilityToken &+= 1
        let token = visibilityToken
        hideDebounceTask?.cancel()
        hideDebounceTask = nil
        presentTask?.cancel()
        presentTask = nil

        guard var placement = resolvePlacement(appState: appState, adoptPinned: true) else {
            syncConfirmationCardAccessibility(appState: appState)
            return
        }

        let mode = currentDisplayMode(appState: appState)
        let isDragging = pointer?.isMoving == true
        // Benson finishing (or a reply closing) keeps the full bar open a moment before it shrinks.
        let formInputsBase = TopBarFormPolicy.Inputs(
            mode: mode,
            isDragging: isDragging,
            isReplyShowing: appState.replyText != nil,
            spot: placement.spot,
            hasNotch: placement.hasNotch
        )
        let activeExpanded = TopBarFormPolicy.needsFullBar(formInputsBase)
        if wasActiveExpanded && !activeExpanded && !isPointerOverBar && collapseHoldTask == nil {
            startCollapseHold()
        }
        wasActiveExpanded = activeExpanded
        var formInputs = formInputsBase
        formInputs.isPointerHolding = isPointerOverBar || snapshotForcesPointerOver
        formInputs.isHeldOpen = collapseHoldTask != nil
        formInputs.isMenuBarPanelOpen = isPopoverOpen
        if !barState.isVisible || !barState.isPresented {
            // Appearing: no hold, no hover from an earlier showing.
            formInputs.isHeldOpen = false
        }
        let form = TopBarFormPolicy.form(formInputs)

        let screen = placement.screen
        let area = TopBarGeometry.bounds(on: screen)
        let isPaused = appState.pausedByUserTakeover
        let fullWidth = Self.fullBarWidth(mode: mode, notchWidth: placement.notchWidth, isPaused: isPaused)
        let rowHeight = barState.isTyping ? Self.typingRowHeight : Self.floatingCompactRowHeight
        let card = cardInfo(for: appState)

        // Tucked into the notch at rest, the bar's window hangs from the very top of the screen,
        // and the full bar drops out of the notch to its usual place below the menu bar.
        var notchLayout = placement.hasNotch && placement.spot == .topCenter && !isDragging
        var opensAbove = notchLayout ? false : TopBarGeometry.cardsOpenAbove(barFrame: placement.restFrame, on: screen)

        // Keep clear of the menu bar panel.
        if isPopoverOpen, let popover = popoverWindow?.frame, form != .notch {
            let size = TopBarFormPolicy.size(
                for: form,
                fullSize: CGSize(width: fullWidth, height: rowHeight),
                notchWidth: placement.notchWidth,
                notchHeight: placement.notchHeight,
                topBleed: placement.topBleed
            )
            let rest = placement.restFrame
            var content = CGRect(
                x: rest.midX - size.width / 2,
                y: opensAbove ? rest.minY : rest.maxY - size.height,
                width: size.width,
                height: size.height
            )
            if let card {
                content = content.union(CGRect(
                    x: rest.midX - card.width / 2,
                    y: opensAbove ? rest.maxY : rest.minY - card.extent,
                    width: card.width,
                    height: card.extent
                ))
            }
            if let dx = TopBarGeometry.sidewaysClearance(for: content, avoiding: popover, within: area) {
                if dx != 0 {
                    placement = Placement(
                        nsScreen: placement.nsScreen, screen: screen, notchWidth: placement.notchWidth,
                        notchHeight: placement.notchHeight, topBleed: placement.topBleed, spot: placement.spot,
                        restFrame: placement.restFrame.offsetBy(dx: dx, dy: 0)
                    )
                    notchLayout = false
                    opensAbove = TopBarGeometry.cardsOpenAbove(barFrame: placement.restFrame, on: screen)
                }
            } else {
                // No room beside the panel: step aside until it closes.
                panel?.orderOut(nil)
                return
            }
        }

        let rest = placement.restFrame
        let leftRoom = rest.midX - area.minX
        let rightRoom = area.maxX - rest.midX
        let shellSize = TopBarFormPolicy.size(
            for: form,
            fullSize: CGSize(width: fullWidth, height: rowHeight),
            notchWidth: placement.notchWidth,
            notchHeight: placement.notchHeight,
            topBleed: placement.topBleed
        )
        let barOffset = form == .notch ? 0 : TopBarGeometry.centeringOffset(width: shellSize.width, leftRoom: leftRoom, rightRoom: rightRoom)
        let cardOffset = card.map { TopBarGeometry.centeringOffset(width: $0.width, leftRoom: leftRoom, rightRoom: rightRoom) } ?? 0

        // Panel: centered on the bar, hanging from the top of the screen (notch), from just above
        // the bar (upper half) or from just below it (lower half).
        let panelHalfWidth: CGFloat
        switch form {
        case .notch:
            panelHalfWidth = placement.notchWidth / 2 + 4
        case .compact:
            panelHalfWidth = shellSize.width / 2 + 12
        case .full:
            panelHalfWidth = max(
                basePanelWidth(for: appState) / 2,
                abs(barOffset) + shellSize.width / 2 + 12,
                card.map { abs(cardOffset) + $0.width / 2 + 12 } ?? 0
            )
        }
        // An even width keeps the window centered on the same whole point in every form.
        let panelWidth = ceil(panelHalfWidth) * 2
        let edgeInset: CGFloat
        let panelHeight: CGFloat
        let originY: CGFloat
        let barRect: CGRect
        let cardRect: CGRect?
        let barMidX = rest.midX + barOffset
        if notchLayout {
            let panelTop = screen.frame.maxY + placement.topBleed
            let barTopInset = panelTop - rest.maxY
            if form == .notch {
                edgeInset = 0
                panelHeight = shellSize.height + 4
            } else {
                edgeInset = barTopInset
                panelHeight = barTopInset + shellSize.height + Self.barFarPadding + (card.map { 6 + $0.extent } ?? 0)
            }
            originY = panelTop - panelHeight
            barRect = CGRect(x: barMidX - shellSize.width / 2, y: panelTop - edgeInset - shellSize.height,
                             width: shellSize.width, height: shellSize.height)
        } else if opensAbove {
            edgeInset = Self.barEdgePadding
            panelHeight = edgeInset + shellSize.height + Self.barFarPadding + (card.map { 6 + $0.extent } ?? 0)
            originY = rest.minY - edgeInset
            barRect = CGRect(x: barMidX - shellSize.width / 2, y: rest.minY, width: shellSize.width, height: shellSize.height)
        } else {
            edgeInset = Self.barEdgePadding
            panelHeight = edgeInset + shellSize.height + Self.barFarPadding + (card.map { 6 + $0.extent } ?? 0)
            originY = rest.maxY + edgeInset - panelHeight
            barRect = CGRect(x: barMidX - shellSize.width / 2, y: rest.maxY - shellSize.height, width: shellSize.width, height: shellSize.height)
        }
        if let card {
            let cardMidX = rest.midX + cardOffset
            let cardW = min(card.width + 8, panelWidth)
            if opensAbove && !notchLayout {
                cardRect = CGRect(x: cardMidX - cardW / 2, y: barRect.maxY + 6, width: cardW, height: max(80, card.extent - Self.barFarPadding))
            } else {
                let top = barRect.minY - 6
                cardRect = CGRect(x: cardMidX - cardW / 2, y: top - max(80, card.extent - Self.barFarPadding), width: cardW, height: max(80, card.extent - Self.barFarPadding))
            }
        } else {
            cardRect = nil
        }

        let frame = NSRect(x: (rest.midX - panelWidth / 2).rounded(), y: originY, width: panelWidth, height: panelHeight)

        // Where the pointer keeps the bar open: the bar and its cards, plus the notch it drops
        // out of, so the pointer resting on the notch does not shut the bar it just opened.
        var hoverZone = barRect
        if let cardRect { hoverZone = hoverZone.union(cardRect) }
        if notchLayout {
            let notchSize = TopBarFormPolicy.size(for: .notch, fullSize: .zero, notchWidth: placement.notchWidth,
                                                  notchHeight: placement.notchHeight, topBleed: placement.topBleed)
            hoverZone = hoverZone.union(CGRect(x: rest.midX - notchSize.width / 2, y: screen.frame.maxY + placement.topBleed - notchSize.height,
                                               width: notchSize.width, height: notchSize.height))
        }
        hoverZone = hoverZone.insetBy(dx: -6, dy: -6)

        // Publish the layout to the view.
        let roundedLeft = leftRoom.rounded()
        let roundedRight = rightRoom.rounded()
        if barState.isNotchDocked { barState.isNotchDocked = false }
        if barState.notchHeight != placement.notchHeight { barState.notchHeight = placement.notchHeight }
        if barState.notchWidth != placement.notchWidth { barState.notchWidth = placement.notchWidth }
        if barState.topBleed != placement.topBleed { barState.topBleed = placement.topBleed }
        if barState.form != form { barState.form = form }
        if barState.barEdgeInset != edgeInset { barState.barEdgeInset = edgeInset }
        if barState.opensAbove != opensAbove { barState.opensAbove = opensAbove }
        if barState.leftRoom != roundedLeft { barState.leftRoom = roundedLeft }
        if barState.rightRoom != roundedRight { barState.rightRoom = roundedRight }
        let atTopCenter = appState.topBarPositions.isTopCenterEverywhere
        if barState.isAtTopCenter != atTopCenter { barState.isAtTopCenter = atTopCenter }

        layout = BarLayout(
            screen: screen,
            restFrame: rest,
            panelFrame: frame,
            barRect: barRect,
            cardRect: cardRect,
            opensAbove: opensAbove,
            form: form,
            hoverZone: hoverZone
        )

        let existing = ensurePanelCreated(appState: appState, initialFrame: frame)
        existing.sharingType = (appState.stealthOnScreenShare || barState.isTyping) ? .none : .readOnly
        if !barState.isVisible {
            barState.isVisible = true
        }
        if existing.isVisible {
            applyPanelFrame(frame, to: existing, anchoredAtTop: notchLayout || !opensAbove)
        } else {
            cancelPanelShrink()
            if existing.frame != frame { existing.setFrame(frame, display: true) }
        }

        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        if !existing.isVisible && !isTemporarilyDodged {
            if reduceMotion {
                barState.isPresented = true
                existing.orderFrontRegardless()
            } else {
                var snap = Transaction(animation: nil)
                snap.disablesAnimations = true
                withTransaction(snap) {
                    barState.isPresented = false
                }
                existing.orderFrontRegardless()
                presentTask = Task { @MainActor [weak self] in
                    try? await Task.sleep(nanoseconds: 16_000_000)
                    guard !Task.isCancelled, let self, self.visibilityToken == token, self.barState.isVisible else { return }
                    self.presentTask = nil
                    self.barState.isPresented = true
                }
            }
        } else if !barState.isPresented {
            barState.isPresented = true
        }
        syncConfirmationCardAccessibility(appState: appState)

        if lastAnnouncedRestFrame != rest {
            lastAnnouncedRestFrame = rest
            HUDOverlayController.shared.topBarDidMove()
        }
    }

    @discardableResult
    private func ensurePanelCreated(appState: AppState, initialFrame: NSRect? = nil) -> StatusPillPanel {
        if let existing = panel { return existing }
        let defaultHeight: CGFloat = 60
        let frame: NSRect
        if let initialFrame {
            frame = initialFrame
        } else if let screen = NSScreen.screens.first ?? NSScreen.main {
            let topInset = max(screen.safeAreaInsets.top, 26)
            frame = NSRect(
                x: screen.frame.midX - Self.compactPanelWidth / 2.0,
                y: screen.frame.maxY - topInset - defaultHeight - 2,
                width: Self.compactPanelWidth,
                height: defaultHeight
            )
        } else {
            frame = NSRect(x: 0, y: 0, width: Self.compactPanelWidth, height: defaultHeight)
        }

        let p = StatusPillPanel(
            contentRect: frame,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        p.level = NSWindow.Level(rawValue: NSWindow.Level.statusBar.rawValue + 1)
        p.appearance = NSAppearance(named: .darkAqua)
        p.sharingType = appState.stealthOnScreenShare ? .none : .readOnly
        p.backgroundColor = .clear
        p.isOpaque = false
        // No window shadow, and no SwiftUI shadow either: nothing is drawn outside the bar's shape.
        p.hasShadow = false
        p.hidesOnDeactivate = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        p.isReleasedWhenClosed = false
        p.delegate = self
        p.onEscapePressed = { [weak self] in
            self?.hideCommandBar(restoreFocus: true)
        }

        let host = UnifiedBarHostingView(
            rootView: UnifiedTopBarView(
                appState: appState,
                barState: barState,
                guideController: GuideModeController.shared
            )
        )
        host.sizingOptions = []
        host.frame = NSRect(origin: .zero, size: frame.size)
        host.autoresizingMask = [.width, .height]
        host.wantsLayer = true
        host.layer?.backgroundColor = .clear
        p.contentView = host
        self.panel = p
        return p
    }

    /// The bar's window, for the snapshot tests.
    var snapshotWindow: NSWindow? { panel }
    /// The bar's current rect inside its window (top-left origin), for the snapshot tests.
    var snapshotBarRectInWindow: CGRect? {
        guard let layout, let panel else { return nil }
        let f = panel.frame
        return CGRect(x: layout.barRect.minX - f.minX, y: f.maxY - layout.barRect.maxY, width: layout.barRect.width, height: layout.barRect.height)
    }
    var snapshotForm: TopBarForm? { layout?.form }
    /// The bar as drawn and its cards, in screen coordinates, for the snapshot tests.
    var snapshotBarRect: CGRect? { layout?.barRect }
    var snapshotCardRect: CGRect? { layout?.cardRect }
}

// MARK: - Live Voice Indicator (Isolated 20 Hz Subview Inside Ready / Open-Mic Bar)

/// Isolated ~20 Hz voice-reactive mic / audio-bars control observing ONLY `VoiceMeterState.shared`,
/// so live audio bars inside the ready bar redraw strictly this 24x24 button at 0% idle cost when silent.
private struct UnifiedVoiceIndicatorButton: View {
    let isOpenMic: Bool
    let isListeningEnabled: Bool
    let isPausedForLock: Bool
    let isBarVisible: Bool
    let onTap: () -> Void

    @ObservedObject private var voiceMeter = VoiceMeterState.shared
    @State private var isHovered: Bool = false
    @State private var openMicPulse: Bool = false

    private var audioLevel: CGFloat {
        isOpenMic ? CGFloat(voiceMeter.level) : 0
    }

    private var isSpeaking: Bool {
        isOpenMic && audioLevel >= 0.04
    }

    private var skyBlue: Color {
        Color(red: 0.36, green: 0.78, blue: 1.0)
    }

    var body: some View {
        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let micAvailable = isListeningEnabled && !isPausedForLock
        Button(action: onTap) {
            ZStack {
                Circle()
                    .fill(
                        isOpenMic
                            ? skyBlue.opacity(isSpeaking ? 0.24 : (isHovered ? 0.24 : 0.16))
                            : Color.white.opacity(isHovered ? 0.15 : 0.08)
                    )
                    .overlay(
                        Circle()
                            .strokeBorder(
                                isOpenMic ? skyBlue.opacity(isSpeaking ? 0.72 : 0.44) : Color.clear,
                                lineWidth: 0.9
                            )
                    )
                    .frame(width: 24, height: 24)
                    .scaleEffect(isOpenMic && !isSpeaking && !reduceMotion && openMicPulse ? 1.06 : 1.0)

                if isSpeaking {
                    HStack(spacing: 1.8) {
                        ForEach(0..<3, id: \.self) { idx in
                            let weight: CGFloat = (idx == 1) ? 1.0 : 0.68
                            let baseH: CGFloat = (idx == 1) ? 5.0 : 3.5
                            let h = min(12.5, baseH + audioLevel * 8.5 * weight)
                            Capsule()
                                .fill(Color(red: 0.56, green: 0.88, blue: 1.0))
                                .frame(width: 2.1, height: h)
                        }
                    }
                    .animation(reduceMotion ? nil : .easeOut(duration: 0.07), value: audioLevel)
                } else {
                    Image(systemName: micAvailable ? "mic.fill" : "mic.slash.fill")
                        .font(.system(size: 10.5, weight: .semibold))
                        .foregroundStyle(
                            isOpenMic
                                ? Color(red: 0.48, green: 0.84, blue: 1.0)
                                : Color.white.opacity(micAvailable ? (isHovered ? 0.92 : 0.64) : 0.36)
                        )
                }
            }
            .frame(width: 28, height: 28)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { isHovered = $0 }
        .onAppear { syncPulse(active: isOpenMic && isBarVisible && !reduceMotion) }
        .onChange(of: isOpenMic) { _, awake in
            syncPulse(active: awake && isBarVisible && !reduceMotion)
        }
        .onChange(of: isBarVisible) { _, visible in
            syncPulse(active: isOpenMic && visible && !reduceMotion)
        }
        .help(
            isOpenMic
                ? "Listening for follow-ups. Click to sleep."
                : (micAvailable ? "Click to speak to Benson" : "Microphone listening is off. Click to enable.")
        )
        .accessibilityLabel(
            isOpenMic
                ? "Listening for follow-ups"
                : (micAvailable ? "Start voice command" : "Microphone off")
        )
        .accessibilityHint(isOpenMic ? "Stops open-mic listening" : "Starts listening immediately")
    }

    private func syncPulse(active: Bool) {
        if active {
            openMicPulse = false
            withAnimation(.easeInOut(duration: 1.35).repeatForever(autoreverses: true)) {
                openMicPulse = true
            }
        } else {
            var tx = Transaction(animation: nil)
            tx.disablesAnimations = true
            withTransaction(tx) {
                openMicPulse = false
            }
        }
    }
}

// MARK: - Inline Luminous Voice-Reactive Orb

/// Isolated ~20 Hz voice-reactive luminous 5-petal glass orb observing ONLY `VoiceMeterState.shared`,
/// scaled cleanly to fit inline inside Benson's single compact top bar.
private struct VoiceReactiveOrbView: View {
    let phase: JarvisPhase
    let isRecording: Bool
    let isActive: Bool
    var isError: Bool = false
    var isPaused: Bool = false
    @ObservedObject private var voiceMeter = VoiceMeterState.shared

    @State private var orbitAngle: Double = 0
    @State private var breatheScale: CGFloat = 1.0
    @State private var isOrbitRunning: Bool = false

    private var isListening: Bool { phase == .listening }
    private var audioLevel: CGFloat { isListening ? CGFloat(voiceMeter.level) : 0 }

    private var orbColors: (outer: Color, core: Color, rim: Color) {
        if isError {
            return (
                Color(red: 1.0, green: 0.52, blue: 0.40),
                Color(red: 0.90, green: 0.30, blue: 0.22),
                Color(red: 1.0, green: 0.86, blue: 0.80)
            )
        }
        if isRecording {
            return (
                Color(red: 1.0, green: 0.36, blue: 0.38),
                Color(red: 0.90, green: 0.16, blue: 0.22),
                Color(red: 1.0, green: 0.80, blue: 0.82)
            )
        }
        if isPaused {
            return (
                Color(red: 1.0, green: 0.72, blue: 0.32),
                Color(red: 0.95, green: 0.52, blue: 0.14),
                Color(red: 1.0, green: 0.92, blue: 0.76)
            )
        }
        switch phase {
        case .listening:
            return (
                Color(red: 0.36, green: 0.78, blue: 1.0),
                Color(red: 0.16, green: 0.56, blue: 0.98),
                Color(red: 0.78, green: 0.94, blue: 1.0)
            )
        case .thinking:
            return (
                Color(red: 0.48, green: 0.70, blue: 1.0),
                Color(red: 0.34, green: 0.52, blue: 0.98),
                Color(red: 0.84, green: 0.90, blue: 1.0)
            )
        case .acting:
            return (
                Color(red: 0.34, green: 0.76, blue: 1.0),
                Color(red: 0.14, green: 0.54, blue: 0.98),
                Color(red: 0.80, green: 0.95, blue: 1.0)
            )
        case .confirming:
            return (
                Color(red: 1.0, green: 0.72, blue: 0.32),
                Color(red: 0.95, green: 0.52, blue: 0.14),
                Color(red: 1.0, green: 0.92, blue: 0.76)
            )
        default:
            return (
                Color(red: 0.40, green: 0.76, blue: 1.0),
                Color(red: 0.20, green: 0.55, blue: 0.96),
                Color(red: 0.82, green: 0.94, blue: 1.0)
            )
        }
    }

    private var baseGlowOpacity: Double {
        if isRecording { return 0.48 }
        switch phase {
        case .listening: return 0.42
        case .thinking: return 0.46
        case .acting: return 0.38
        case .confirming: return 0.50
        default: return 0.34
        }
    }

    var body: some View {
        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let glowOpacity = min(0.80, baseGlowOpacity + Double(audioLevel) * 0.32)
        let petalOffset: CGFloat = 3.8 + (reduceMotion ? 0 : audioLevel * 1.4)
        let reactiveBoost: CGFloat = reduceMotion ? 1.0 : (1.0 + audioLevel * 0.08)

        ZStack {
            Circle()
                .fill(orbColors.outer.opacity(glowOpacity))
                .frame(width: 26, height: 26)
                .blur(radius: 4.5)
                .animation(.easeInOut(duration: 0.25), value: phase)
                .animation(.easeOut(duration: 0.08), value: audioLevel)

            ZStack {
                ZStack {
                    ForEach(0..<5, id: \.self) { i in
                        let rad = Double(i) * (360.0 / 5.0) * .pi / 180.0
                        Circle()
                            .fill(
                                RadialGradient(
                                    colors: [orbColors.rim.opacity(0.92), orbColors.outer.opacity(0.88), orbColors.core.opacity(0.75)],
                                    center: .center,
                                    startRadius: 1,
                                    endRadius: 9
                                )
                            )
                            .frame(width: 13.5, height: 13.5)
                            .offset(x: CGFloat(cos(rad)) * petalOffset, y: CGFloat(sin(rad)) * petalOffset)
                    }
                }
                .rotationEffect(.degrees(orbitAngle))

                Circle()
                    .fill(
                        RadialGradient(
                            colors: [orbColors.rim.opacity(0.95), orbColors.outer.opacity(0.92), orbColors.core],
                            center: .topLeading,
                            startRadius: 1.5,
                            endRadius: 12
                        )
                    )
                    .frame(width: 17, height: 17)
            }
            .scaleEffect(breatheScale)
            .scaleEffect(reactiveBoost)
            .animation(.easeOut(duration: 0.08), value: audioLevel)

            OrbPointerEmblem(isListening: isListening, level: audioLevel)
                .frame(width: 9, height: 9)
                .shadow(color: Color.white.opacity(0.45), radius: 1.5, y: 0.5)
        }
        .frame(width: 26, height: 26)
        .onAppear { syncOrbit(active: isActive && !isError && !isPaused) }
        .onChange(of: isActive) { _, active in
            syncOrbit(active: active && !isError && !isPaused)
        }
        .onChange(of: isError) { _, err in
            syncOrbit(active: isActive && !err && !isPaused)
        }
        .onChange(of: isPaused) { _, paused in
            syncOrbit(active: isActive && !isError && !paused)
        }
    }

    private func syncOrbit(active: Bool) {
        let shouldRun = active && !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        guard shouldRun != isOrbitRunning else { return }
        isOrbitRunning = shouldRun
        if shouldRun {
            var resetTx = Transaction(animation: nil)
            resetTx.disablesAnimations = true
            withTransaction(resetTx) {
                orbitAngle = 0
                breatheScale = 1.0
            }
            withAnimation(.linear(duration: 8.5).repeatForever(autoreverses: false)) {
                orbitAngle = 360
            }
            withAnimation(.easeInOut(duration: 1.5).repeatForever(autoreverses: true)) {
                breatheScale = 1.06
            }
        } else {
            var stopTx = Transaction(animation: nil)
            stopTx.disablesAnimations = true
            withTransaction(stopTx) {
                orbitAngle = 0
                breatheScale = 1.0
            }
        }
    }
}

/// 1.5 pt bottom hairline progress bar that pauses cleanly at 0% CPU when hovered or hidden.
private struct DrainingHairlineBar: View {
    let startedAt: Date?
    let duration: Double
    let isPaused: Bool
    let color: Color

    @State private var frozenFraction: CGFloat? = nil

    private func fraction(at now: Date) -> CGFloat {
        guard let startedAt, duration > 0 else { return 0 }
        let elapsed = now.timeIntervalSince(startedAt)
        let rem = 1.0 - (elapsed / duration)
        return CGFloat(min(1.0, max(0.0, rem)))
    }

    var body: some View {
        TimelineView(.animation(minimumInterval: 1.0 / 30.0, paused: isPaused || startedAt == nil)) { context in
            let f = isPaused ? (frozenFraction ?? fraction(at: context.date)) : fraction(at: context.date)
            GeometryReader { geo in
                Rectangle()
                    .fill(color)
                    .frame(width: geo.size.width * f, height: 1.5)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        .frame(height: 1.5)
        .allowsHitTesting(false)
        .onChange(of: isPaused) { _, paused in
            frozenFraction = paused ? fraction(at: Date()) : nil
        }
        .onChange(of: startedAt) { _, _ in
            if isPaused {
                frozenFraction = fraction(at: Date())
            }
        }
    }
}

// MARK: - Unified Top Morphing Bar View

private struct UnifiedTopBarView: View {
    @ObservedObject var appState: AppState
    @ObservedObject var barState: UnifiedBarState
    @ObservedObject var guideController: GuideModeController

    @FocusState private var isFieldFocused: Bool
    @State private var isHoveringReady: Bool = false
    @State private var isHoveringStop: Bool = false
    @State private var confirmArmedAt: Date? = nil
    @State private var confirmReady: Bool = false

    private var displayMode: UnifiedBarDisplayMode {
        StatusPillController.resolvedUnifiedBarMode(
            isTyping: barState.isTyping,
            isSteeringTyping: barState.isSteeringMode,
            alwaysShowCommandBar: barState.alwaysShowCommandBar,
            phase: appState.phase,
            isSessionAwake: appState.isSessionAwake,
            isListeningEnabled: appState.isWakeListeningEnabled,
            isPausedForLock: appState.isListeningPausedForLock,
            hasPendingConfirmation: appState.pendingConfirmation != nil,
            isScreenRecording: appState.isScreenRecording,
            recordingCountdown: appState.screenRecordingCountdown,
            canUndoLastTask: appState.canUndoLastTask,
            errorPillLabel: appState.errorPillLabel,
            pausedByUserTakeover: appState.pausedByUserTakeover,
            isGuideActive: guideController.isActive
        )
    }

    private var statusTitle: String {
        StatusPillController.resolvedStatusTitle(
            phase: appState.phase,
            liveStatusText: appState.liveStatusText,
            isScreenRecording: appState.isScreenRecording,
            recordingCountdown: appState.screenRecordingCountdown,
            isGuideActive: guideController.isActive,
            guideProgressLabel: guideController.stepProgressLabel,
            liveStatusTarget: appState.liveStatusTarget,
            errorLabel: appState.errorPillLabel
        )
    }

    private var isErrorState: Bool {
        appState.errorPillLabel != nil && (appState.phase == .error || appState.phase == .sleeping)
    }

    private var pillHoverText: String {
        if isErrorState {
            return appState.lastErrorSummary ?? "Something went wrong. Click for details."
        }
        if let heard = appState.recentHeardCommand() {
            return "Heard: \"\(heard)\""
        }
        if appState.phase == .thinking || appState.phase == .acting {
            return "Click to steer Benson. Drag to move the bar."
        }
        return "Drag to move the bar anywhere. Right-click to move it back."
    }

    private var barCornerRadius: CGFloat {
        switch barState.form {
        case .notch: return TopBarFormPolicy.notchCornerRadius
        case .compact: return TopBarFormPolicy.compactSize.height / 2
        case .full: return barState.isTyping ? NotchBarLayout.cornerRadius : 19
        }
    }

    /// The bar's outline in every form. Tucked into the notch its top corners are square, so it
    /// meets the top of the screen like the notch does; elsewhere it is a rounded pill. The radii
    /// animate, so the notch shape morphs into the pill.
    private var barShape: UnevenRoundedRectangle {
        let top: CGFloat = barState.form == .notch ? 0 : barCornerRadius
        return UnevenRoundedRectangle(
            topLeadingRadius: top,
            bottomLeadingRadius: barCornerRadius,
            bottomTrailingRadius: barCornerRadius,
            topTrailingRadius: top,
            style: .continuous
        )
    }

    private var shellSize: CGSize? {
        switch barState.form {
        case .full:
            return nil
        case .compact:
            return TopBarFormPolicy.compactSize
        case .notch:
            return TopBarFormPolicy.size(
                for: .notch,
                fullSize: .zero,
                notchWidth: barState.notchWidth,
                notchHeight: barState.notchHeight,
                topBleed: barState.topBleed
            )
        }
    }

    private var currentFullBarWidth: CGFloat {
        StatusPillController.fullBarWidth(
            mode: displayMode,
            notchWidth: barState.notchWidth,
            isPaused: appState.pausedByUserTakeover
        )
    }

    private var barOffsetX: CGFloat {
        switch barState.form {
        case .notch: return 0
        case .compact: return barState.offset(forWidth: TopBarFormPolicy.compactSize.width)
        case .full: return barState.offset(forWidth: currentFullBarWidth)
        }
    }

    private var barAnimation: Animation? {
        NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? nil : .spring(response: 0.3, dampingFraction: 0.86)
    }

    private var borderStrokeColor: Color {
        if appState.steeringNotedFlash {
            return Color(red: 0.30, green: 0.86, blue: 0.54).opacity(0.85)
        }
        if case .ready(let isOpenMic) = displayMode {
            if isOpenMic {
                return Color(red: 0.36, green: 0.78, blue: 1.0).opacity(isHoveringReady ? 0.44 : 0.30)
            }
            return Color.white.opacity(isHoveringReady ? 0.18 : 0.11)
        }
        if isErrorState {
            return Color(red: 1.0, green: 0.38, blue: 0.38).opacity(0.45)
        }
        if appState.pausedByUserTakeover {
            return Color(red: 1.0, green: 0.72, blue: 0.30).opacity(0.45)
        }
        return Color.white.opacity(0.12)
    }

    private var topSpacerHeight: CGFloat {
        guard barState.isNotchDocked else { return 0 }
        return barState.notchHeight + barState.topBleed
    }

    private var targetRowHeight: CGFloat {
        if barState.isTyping { return 48 }
        return barState.isNotchDocked ? 36 : 38
    }

    private var readyBarWidth: CGFloat {
        max(StatusPillController.compactBarWidth, barState.notchWidth + 44)
    }

    private func isConfirmationCooldownElapsed() -> Bool {
        guard let armedAt = confirmArmedAt else { return false }
        let now = Date()
        if let gateStarted = SafetyGate.shared.confirmationStartedAt,
           now.timeIntervalSince(gateStarted) < 0.30 {
            return false
        }
        return now.timeIntervalSince(armedAt) >= 0.30
    }

    var body: some View {
        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let above = barState.opensAbove
        ZStack(alignment: above ? .bottom : .top) {
            if barState.isTyping {
                // Clicks outside the expanded typing bar dismiss typing and restore focus.
                Color.clear
                    .contentShape(Rectangle())
                    .onTapGesture {
                        StatusPillController.shared.hideCommandBar(restoreFocus: true)
                    }
            }

            // In the lower half of the screen the cards open above the bar instead of below it.
            VStack(spacing: 6) {
                if above {
                    barCards
                }
                unifiedBarShell
                    .offset(x: barOffsetX)
                    .padding(above ? .bottom : .top, barState.barEdgeInset)
                    .animation(barAnimation, value: displayMode)
                    .animation(barAnimation, value: barState.form)
                if !above {
                    barCards
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: above ? .bottom : .top)
            .opacity(barState.isPresented ? 1.0 : 0.0)
            .scaleEffect(barState.isPresented ? 1.0 : 0.92, anchor: above ? .bottom : .top)
            .offset(y: barState.isPresented ? 0 : (above ? 10 : -10))
            .animation(
                reduceMotion
                    ? nil
                    : (barState.isPresented
                       ? .spring(response: 0.28, dampingFraction: 0.84)
                       : .easeOut(duration: 0.16)),
                value: barState.isPresented
            )
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .task(id: barState.focusTrigger) {
            guard barState.isTyping else { return }
            try? await Task.sleep(nanoseconds: 30_000_000)
            guard !Task.isCancelled, barState.isTyping else { return }
            isFieldFocused = true
        }
        .onChange(of: barState.isTyping) { _, typing in
            if !typing {
                isFieldFocused = false
            }
        }
        .task(id: appState.pendingConfirmation) {
            guard appState.pendingConfirmation != nil else {
                confirmArmedAt = nil
                confirmReady = false
                return
            }
            confirmArmedAt = Date()
            confirmReady = false
            try? await Task.sleep(nanoseconds: 300_000_000)
            guard !Task.isCancelled else { return }
            confirmReady = true
        }
        .onExitCommand {
            if barState.isTyping {
                StatusPillController.shared.hideCommandBar(restoreFocus: true)
            }
        }
        .environment(\.colorScheme, .dark)
    }

    /// The confirmation card and the background tab preview, next to the bar.
    @ViewBuilder
    private var barCards: some View {
        // SafetyGate Confirm popover unfolds cleanly next to the unified bar.
        if let pending = appState.pendingConfirmation {
            confirmPill(pending)
                .offset(x: barState.offset(forWidth: StatusPillController.confirmCardWidth))
        }

        // Background Browser Mini-PiP tucked cleanly next to the bar.
        if !barState.isTyping,
           appState.pendingConfirmation == nil,
           let thumbData = appState.backgroundPiPThumbnail,
           let nsImage = NSImage(data: thumbData) {
            backgroundPiPCard(
                image: nsImage,
                title: appState.backgroundPiPTabTitle,
                tabID: appState.backgroundPiPTabID
            )
            .offset(x: barState.offset(forWidth: StatusPillController.backgroundTabCardWidth))
        }
    }

    // MARK: - Single Pure-Black Morphing Bar Shell

    /// The bar itself. Solid black inside its rounded shape and nothing outside it: no shadow, no
    /// backdrop. (A SwiftUI shadow here used to be cut off by the window's top edge, which drew a
    /// faint sharp-cornered rectangle behind the bar.)
    private var unifiedBarShell: some View {
        let isFull = barState.form == .full
        return ZStack {
            switch barState.form {
            case .full:
                barContentRow
                    .frame(height: targetRowHeight)
                    .padding(.top, topSpacerHeight)
                    .transition(.opacity)
            case .compact:
                compactRestingGlyph
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .contentShape(Rectangle())
                    .contextMenu { moveToTopCenterMenuItem }
                    .transition(.opacity)
            case .notch:
                // Nothing inside: it reads as part of the notch.
                Color.clear
                    .contentShape(Rectangle())
                    .contextMenu { moveToTopCenterMenuItem }
                    .accessibilityElement()
                    .accessibilityLabel("Ask Benson")
                    .accessibilityAddTraits(.isButton)
                    .accessibilityAction { StatusPillController.shared.showCommandBar() }
            }
        }
        .frame(width: shellSize?.width, height: shellSize?.height)
        .background(Color.black)
        .overlay(alignment: .bottom) {
            if isFull && displayMode == .undoChip {
                DrainingHairlineBar(
                    startedAt: appState.undoChipStartedAt,
                    duration: appState.undoChipDuration,
                    isPaused: appState.isUndoHoverPaused || !barState.isVisible,
                    color: Color.white.opacity(0.55)
                )
            }
        }
        .overlay {
            barShape
                .strokeBorder(borderStrokeColor.opacity(barState.form == .notch ? 0 : 1), lineWidth: appState.steeringNotedFlash ? 1.15 : 0.85)
                .allowsHitTesting(false)
        }
        .clipShape(barShape)
        .contentShape(barShape)
        .onHover { hovering in
            if hovering { StatusPillController.shared.pointerEnteredBar() }
        }
        // At rest the whole small bar is the click and drag target; the full bar's rows have
        // their own (its buttons and text field must keep working).
        .gesture(
            barPointerGesture { StatusPillController.shared.handleReadyBarTap() },
            including: barState.form == .full ? .subviews : .all
        )
    }

    /// Right-click menu on the bar (never on the text field while typing).
    @ViewBuilder
    private var moveToTopCenterMenuItem: some View {
        Button("Move to Top Center") {
            StatusPillController.shared.moveToTopCenter()
        }
        .disabled(barState.isAtTopCenter)
    }

    /// A press on the bar: a click if it never moves, otherwise it drags the bar.
    private func barPointerGesture(onClick: @escaping @MainActor () -> Void) -> some Gesture {
        DragGesture(minimumDistance: 0, coordinateSpace: .global)
            .onChanged { _ in StatusPillController.shared.pointerChanged() }
            .onEnded { _ in StatusPillController.shared.pointerEnded(onClick: onClick) }
    }

    /// The compact resting pill shows only a small mic.
    private var compactRestingGlyph: some View {
        let micAvailable = appState.isWakeListeningEnabled && !appState.isListeningPausedForLock
        return Image(systemName: micAvailable ? "mic.fill" : "mic.slash.fill")
            .font(.system(size: 9.5, weight: .semibold))
            .foregroundStyle(Color.white.opacity(0.5))
            .accessibilityLabel("Ask Benson")
            .accessibilityHint(barState.hotkeySpokenName.map { "Opens inline typing. Shortcut: \($0)." } ?? "Opens inline typing")
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { StatusPillController.shared.showCommandBar() }
    }

    @ViewBuilder
    private var barContentRow: some View {
        switch displayMode {
        case .hidden:
            EmptyView()
        case .ready(let isOpenMic):
            readyRow(isOpenMic: isOpenMic)
        case .typing(let isSteering):
            typingRow(isSteering: isSteering)
        case .undoChip:
            undoRow
        case .working:
            if guideController.isActive && appState.phase == .sleeping && appState.pendingConfirmation == nil && !isErrorState {
                guideModeRow
            } else {
                workingRow
            }
        }
    }

    // MARK: - Mode 1: Ready / Open-Mic Row

    private func readyRow(isOpenMic: Bool) -> some View {
        HStack(spacing: 8) {
            UnifiedVoiceIndicatorButton(
                isOpenMic: isOpenMic,
                isListeningEnabled: appState.isWakeListeningEnabled,
                isPausedForLock: appState.isListeningPausedForLock,
                isBarVisible: barState.isVisible,
                onTap: {
                    StatusPillController.shared.handleVoiceIndicatorTap(isOpenMic: isOpenMic)
                }
            )

            HStack(spacing: 6) {
                Text("Ask Benson…")
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(Color.white.opacity(isHoveringReady ? 0.88 : 0.58))
                    .lineLimit(1)

                Spacer(minLength: 6)

                Text(barState.hotkeyHint)
                    .font(.system(size: 10, weight: .semibold, design: .rounded))
                    .foregroundStyle(Color.white.opacity(isHoveringReady ? 0.56 : 0.42))
                    .lineLimit(1)
                    .fixedSize()
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2.5)
                    .background(Color.white.opacity(0.08), in: Capsule())
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .contentShape(Rectangle())
            // One gesture for both: a press that never moves is a click (type), one that moves
            // drags the bar. A drag never counts as a click.
            .gesture(barPointerGesture { StatusPillController.shared.handleReadyBarTap() })
            .help(
                barState.hotkeySpokenName.map { "Click or press \($0) to type to Benson. Drag to move the bar." }
                    ?? "Click to type to Benson. Drag to move the bar."
            )
            .accessibilityLabel("Ask Benson")
            .accessibilityHint("Opens inline typing")
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { StatusPillController.shared.showCommandBar() }
        }
        .padding(.leading, 6)
        .padding(.trailing, 10)
        .frame(width: readyBarWidth)
        .onHover { isHoveringReady = $0 }
        .contextMenu { moveToTopCenterMenuItem }
    }

    // MARK: - Mode 2: Inline Typing / Steering Row

    private func typingRow(isSteering: Bool) -> some View {
        let trimmedEmpty = barState.inputText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        return HStack(spacing: 10) {
            Image(systemName: isSteering ? "arrow.triangle.turn.up.right.diamond.fill" : "waveform")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(
                    isSteering
                        ? Color(red: 0.36, green: 0.88, blue: 0.54)
                        : Color(red: 0.35, green: 0.78, blue: 1.0)
                )

            TextField(isSteering ? "Steer Benson…" : barState.placeholder, text: $barState.inputText)
                .accessibilityLabel(isSteering ? "Steer Benson" : "Command for Benson")
                .textFieldStyle(.plain)
                .font(.system(size: 14, weight: .medium))
                .foregroundStyle(Color.white)
                .focused($isFieldFocused)
                .onSubmit {
                    StatusPillController.shared.submitTypedCommand(barState.inputText)
                }
                .onKeyPress(.upArrow) {
                    StatusPillController.shared.navigateHistoryUp()
                    return .handled
                }
                .onKeyPress(.downArrow) {
                    StatusPillController.shared.navigateHistoryDown()
                    return .handled
                }

            Button {
                StatusPillController.shared.switchTypingToVoice()
            } label: {
                Image(systemName: "mic.fill")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(Color.white.opacity(0.72))
                    .frame(width: 28, height: 28)
                    .background(Color.white.opacity(0.09), in: Circle())
            }
            .buttonStyle(.plain)
            .help("Switch to voice listening")
            .accessibilityLabel("Switch to voice")

            Button {
                StatusPillController.shared.submitTypedCommand(barState.inputText)
            } label: {
                Image(systemName: "arrow.up")
                    .font(.system(size: 12, weight: .bold))
                    .foregroundStyle(.black)
                    .frame(width: 28, height: 28)
                    .background(trimmedEmpty ? Color.white.opacity(0.30) : Color.white, in: Circle())
            }
            .buttonStyle(.plain)
            .disabled(trimmedEmpty)
            .accessibilityLabel("Send command")
        }
        .padding(.horizontal, 14)
        .frame(width: NotchBarLayout.barWidth)
        .onTapGesture { isFieldFocused = true }
    }

    // MARK: - Mode 3: Working Row (Inline Orb + Status Verb + Stop/Resume/Dismiss)

    private var workingRow: some View {
        let isRecActive = appState.isScreenRecording || (appState.screenRecordingCountdown ?? 0) > 0
        let canSteer = (appState.phase == .thinking || appState.phase == .acting)
        let reduceMotion = NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let rowWidth: CGFloat = appState.pausedByUserTakeover ? 344 : readyBarWidth

        return HStack(spacing: 8) {
            VoiceReactiveOrbView(
                phase: appState.phase,
                isRecording: isRecActive,
                isActive: barState.isVisible && displayMode == .working,
                isError: isErrorState,
                isPaused: appState.pausedByUserTakeover
            )

            HStack(spacing: 6) {
                if isRecActive {
                    Circle()
                        .fill(Color(red: 1.0, green: 0.30, blue: 0.30))
                        .frame(width: 7, height: 7)
                }

                Text(statusTitle)
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(isErrorState ? Color(red: 1.0, green: 0.72, blue: 0.72) : Color.white)
                    .lineLimit(1)
                    .truncationMode(.tail)
                    .fixedSize(horizontal: false, vertical: true)
                    .contentTransition(.numericText())
                    .animation(reduceMotion ? nil : .snappy(duration: 0.2), value: statusTitle)

                Spacer(minLength: 4)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
            .contentShape(Rectangle())
            .gesture(barPointerGesture {
                if isErrorState {
                    PopoverMetricsState.shared.onRequestOpenSettingsPopover?()
                } else if canSteer {
                    StatusPillController.shared.showCommandBar()
                }
            })
            .help(pillHoverText)
            .accessibilityElement(children: .combine)
            .accessibilityLabel("Benson status: \(statusTitle)")

            PauseResumeButton(appState: appState)

            if isErrorState {
                Button {
                    appState.errorPillLabel = nil
                    if appState.phase == .error {
                        appState.phase = .sleeping
                    }
                    StatusPillController.shared.syncNow(appState: appState)
                } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 9, weight: .bold))
                        .foregroundStyle(Color.white.opacity(0.86))
                        .frame(width: 20, height: 20)
                        .background(Color.white.opacity(0.16), in: Circle())
                        .frame(width: 28, height: 28)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Dismiss error")
                .help("Dismiss")
            } else {
                Button {
                    if isRecActive && !JarvisOrchestrator.shared.hasRunningTask {
                        Task { await ScreenRecorderEngine.shared.stopRecording() }
                    } else {
                        JarvisOrchestrator.shared.emergencyStop(reason: "Stopped via status bar.")
                    }
                } label: {
                    ZStack {
                        Circle()
                            .fill(isHoveringStop ? Color.white : Color.white.opacity(0.94))
                            .frame(width: 20, height: 20)
                        RoundedRectangle(cornerRadius: 2.0, style: .continuous)
                            .fill(Color(red: 0.08, green: 0.09, blue: 0.12))
                            .frame(width: 7, height: 7)
                    }
                    .frame(width: 28, height: 28)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .onHover { hovering in isHoveringStop = hovering }
                .accessibilityLabel(isRecActive ? "Stop screen recording" : "Stop Benson immediately")
                .help(isRecActive ? "Stop screen recording" : "Stop Benson immediately")
            }
        }
        .padding(.leading, 7)
        .padding(.trailing, 5.5)
        .frame(width: rowWidth)
        .contextMenu { moveToTopCenterMenuItem }
    }

    // MARK: - Mode 4: Undo Row

    private var undoRow: some View {
        Button {
            JarvisOrchestrator.shared.undoLastTask()
        } label: {
            HStack(spacing: 6) {
                Text("↩ Undo")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(Color.white)
                if !appState.lastTaskUndoSummary.isEmpty {
                    Text("·")
                        .foregroundStyle(Color.white.opacity(0.45))
                    Text(appState.lastTaskUndoSummary)
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(Color.white.opacity(0.72))
                        .lineLimit(1)
                }
            }
            .padding(.horizontal, 14)
            .frame(minWidth: max(224, barState.notchWidth + 28), maxWidth: 296)
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering in
            appState.setUndoHoverPaused(hovering)
        }
        .contextMenu { moveToTopCenterMenuItem }
        .help("Rewind Benson's last reversible actions")
        .accessibilityLabel(appState.lastTaskUndoSummary.isEmpty ? "Undo last task" : "Undo: \(appState.lastTaskUndoSummary)")
    }

    // MARK: - Mode 5: Guide Mode Row

    private var guideModeRow: some View {
        HStack(spacing: 8) {
            Text("Step \(guideController.stepProgressLabel)")
                .font(.system(size: 12.5, weight: .semibold))
                .foregroundStyle(Color(red: 0.39, green: 0.70, blue: 1.0))

            Button {
                guideController.advanceStep()
            } label: {
                Text("Next")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(Color.black)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 3.5)
                    .background(Color.white, in: Capsule())
            }
            .buttonStyle(.plain)
            .accessibilityLabel("Next guide step")

            Button {
                guideController.stop(completed: false, dismissedByUser: true)
            } label: {
                Text("Done")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(Color.white.opacity(0.86))
                    .padding(.horizontal, 10)
                    .padding(.vertical, 3.5)
                    .background(Color.white.opacity(0.14), in: Capsule())
            }
            .buttonStyle(.plain)
            .accessibilityLabel("End guide")
        }
        .padding(.horizontal, 14)
        .frame(minWidth: max(224, barState.notchWidth + 28))
        .contextMenu { moveToTopCenterMenuItem }
    }

    // MARK: - Secondary Cards Below Bar (Background Mini-PiP & SafetyGate Confirm)

    private func backgroundPiPCard(image: NSImage, title: String, tabID: String?) -> some View {
        Button {
            if let tabID {
                let port = AppState.shared.cdpPort
                Task {
                    await SystemToolsEngine.shared.cdpFocusTab(port: port, tabID: tabID)
                }
            }
        } label: {
            VStack(spacing: 0) {
                HStack(spacing: 5) {
                    Circle()
                        .fill(Color(red: 0.36, green: 0.88, blue: 0.54))
                        .frame(width: 6, height: 6)
                    Text(title.isEmpty ? "Background Tab" : title)
                        .font(.system(size: 10.5, weight: .semibold))
                        .foregroundStyle(Color.white.opacity(0.88))
                        .lineLimit(1)
                        .truncationMode(.tail)
                    Spacer()
                    Image(systemName: "arrow.up.right.square")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(Color.white.opacity(0.6))
                }
                .padding(.horizontal, 8)
                .padding(.vertical, 4)
                .background(Color.black)

                Image(nsImage: image)
                    .resizable()
                    .aspectRatio(contentMode: .fill)
                    .frame(width: 192, height: 100)
                    .clipped()
            }
            .frame(width: 192)
            .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .strokeBorder(Color.white.opacity(0.16), lineWidth: 0.8)
            )
        }
        .buttonStyle(.plain)
        .help("Click to focus background browser tab")
        .accessibilityLabel("Background browser tab\(title.isEmpty ? "" : ": \(title)"). Focus it")
    }

    private func cleanConfirmTitle(_ pending: PendingConfirmation) -> String {
        let summary = pending.summary.trimmingCharacters(in: .whitespacesAndNewlines)
        let preview = pending.commandPreview.trimmingCharacters(in: .whitespacesAndNewlines)
        if !preview.isEmpty && summary.lowercased().hasPrefix("run shell:") {
            return "Run shell command"
        }
        return summary
    }

    private func confirmPill(_ pending: PendingConfirmation) -> some View {
        VStack(alignment: .leading, spacing: 11) {
            confirmHeader(pending)

            commandPreviewBox(pending)

            confirmActionButtons(pending)

            Text(appState.requireVoiceConfirmation
                 ? "⌃⌥↩ confirm · ⌃⌥⎋ cancel · or say \"confirm\" or \"cancel\""
                 : "⌃⌥↩ confirm · ⌃⌥⎋ cancel")
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(Color.white.opacity(0.46))
                .frame(maxWidth: .infinity, alignment: .center)
                .padding(.top, 1)
                .accessibilityLabel(appState.requireVoiceConfirmation
                    ? "Press Control Option Return to confirm, Control Option Escape to cancel, or say confirm or cancel"
                    : "Press Control Option Return to confirm, or Control Option Escape to cancel")
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 14)
        .frame(width: 336)
        .background {
            RoundedRectangle(cornerRadius: 18, style: .continuous)
                .fill(Color.black)
                .overlay(
                    RoundedRectangle(cornerRadius: 18, style: .continuous)
                        .strokeBorder(Color.white.opacity(0.12), lineWidth: 0.8)
                )
        }
        .clipShape(RoundedRectangle(cornerRadius: 18, style: .continuous))
        .accessibilityElement(children: .contain)
        .accessibilityAddTraits(.isModal)
        .accessibilityLabel("Confirmation required. \(pending.summary)")
        .onAppear {
            Self.postVoiceOverAnnouncement("Benson needs confirmation: \(pending.summary)")
        }
        .onChange(of: pending.summary) { _, newValue in
            Self.postVoiceOverAnnouncement("Benson needs confirmation: \(newValue)")
        }
    }

    private static func postVoiceOverAnnouncement(_ message: String) {
        guard let app = NSApp else { return }
        NSAccessibility.post(
            element: app,
            notification: .announcementRequested,
            userInfo: [
                .announcement: message,
                .priority: NSNumber(value: NSAccessibilityPriorityLevel.high.rawValue)
            ]
        )
    }

    @ViewBuilder
    private func confirmHeader(_ pending: PendingConfirmation) -> some View {
        HStack(alignment: .top, spacing: 9) {
            Circle()
                .fill(Color(red: 1.0, green: 0.74, blue: 0.30))
                .frame(width: 8, height: 8)
                .padding(.top, 5)

            VStack(alignment: .leading, spacing: 3) {
                Text(cleanConfirmTitle(pending))
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundStyle(Color.white)
                    .lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)

                if !pending.reason.isEmpty {
                    Text(pending.reason)
                        .font(.system(size: 11.5, weight: .regular))
                        .foregroundStyle(Color.white.opacity(0.58))
                        .lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer(minLength: 0)
        }
    }

    @ViewBuilder
    private func commandPreviewBox(_ pending: PendingConfirmation) -> some View {
        if !pending.commandPreview.isEmpty {
            Text(pending.commandPreview)
                .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                .foregroundStyle(Color.white.opacity(0.86))
                .lineLimit(2)
                .truncationMode(.tail)
                .accessibilityLabel("Command to run: \(pending.commandPreview)")
                .padding(.horizontal, 9)
                .padding(.vertical, 6)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .fill(Color.white.opacity(0.06))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(Color.white.opacity(0.09), lineWidth: 0.7)
                        )
                )
        }
    }

    @ViewBuilder
    private func confirmActionButtons(_ pending: PendingConfirmation) -> some View {
        HStack(spacing: 6) {
            Button {
                SafetyGate.shared.resolveConfirmation(approved: false)
            } label: {
                Text("Cancel")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(Color.white.opacity(0.78))
                    .padding(.horizontal, 11)
                    .padding(.vertical, 5.5)
                    .background(Color.white.opacity(0.09), in: Capsule())
            }
            .buttonStyle(.plain)
            .accessibilityLabel("Cancel and do not run")

            Spacer(minLength: 4)

            if pending.allowSessionRemember {
                Button {
                    guard confirmReady && isConfirmationCooldownElapsed() else { return }
                    SafetyGate.shared.resolveConfirmation(approved: true, allowSession: true)
                } label: {
                    Text("This session")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(Color.white.opacity(0.90))
                        .padding(.horizontal, 11)
                        .padding(.vertical, 5.5)
                        .background(
                            Capsule()
                                .fill(Color.white.opacity(0.08))
                                .overlay(
                                    Capsule()
                                        .strokeBorder(Color.white.opacity(0.14), lineWidth: 0.7)
                                )
                        )
                }
                .buttonStyle(.plain)
                .opacity(confirmReady ? 1.0 : 0.70)
                .animation(.easeOut(duration: 0.12), value: confirmReady)
                .help("Allow this action for the rest of the session")
                .accessibilityLabel("Approve for the rest of this session")
            }

            Button {
                guard confirmReady && isConfirmationCooldownElapsed() else { return }
                SafetyGate.shared.resolveConfirmation(approved: true)
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: "checkmark")
                        .font(.system(size: 10, weight: .bold))
                    Text("Confirm")
                        .font(.system(size: 11.5, weight: .semibold))
                }
                .foregroundStyle(Color(red: 0.06, green: 0.07, blue: 0.09))
                .padding(.horizontal, 13)
                .padding(.vertical, 5.5)
                .background(Color.white, in: Capsule())
            }
            .buttonStyle(.plain)
            .opacity(confirmReady ? 1.0 : 0.70)
            .animation(.easeOut(duration: 0.12), value: confirmReady)
            .accessibilityLabel("Confirm and run now")
        }
    }
}

private struct OrbPointerEmblem: View {
    let isListening: Bool
    var level: CGFloat = 0

    var body: some View {
        if isListening {
            HStack(spacing: 1.4) {
                ForEach(0..<3, id: \.self) { idx in
                    let weight: CGFloat = (idx == 1) ? 1.0 : 0.65
                    let baseH: CGFloat = (idx == 1) ? 4.2 : 2.8
                    let h = min(8.8, baseH + level * 5.8 * weight)
                    Capsule()
                        .fill(Color(red: 0.08, green: 0.14, blue: 0.24))
                        .frame(width: 1.7, height: h)
                }
            }
            .animation(
                NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? nil : .easeOut(duration: 0.08),
                value: level
            )
        } else {
            // Sleek tilted pointer triangle inside the luminous blue orb
            GeometryReader { geo in
                let sx = geo.size.width / 15.0
                let sy = geo.size.height / 15.0
                Path { p in
                    p.move(to: CGPoint(x: 2.5 * sx, y: 1.8 * sy))
                    p.addLine(to: CGPoint(x: 13.4 * sx, y: 6.4 * sy))
                    p.addLine(to: CGPoint(x: 8.6 * sx, y: 8.5 * sy))
                    p.addLine(to: CGPoint(x: 6.2 * sx, y: 13.4 * sy))
                    p.closeSubpath()
                }
                .fill(Color(red: 0.08, green: 0.16, blue: 0.28))
            }
        }
    }
}
