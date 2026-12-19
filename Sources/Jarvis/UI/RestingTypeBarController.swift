import AppKit
import Combine
import SwiftUI

// MARK: - Setting

/// "Always show the type bar": keeps a compact, quiet form of the Notch Command Bar at the top of
/// the screen while Benson is idle, so typing a command never starts with finding a button.
enum RestingTypeBarSettings {
    static let defaultsKey = "jarvis.alwaysShowTypeBar"
    static let defaultValue = false

    static func isEnabled(in defaults: UserDefaults = .standard) -> Bool {
        defaults.object(forKey: defaultsKey) as? Bool ?? defaultValue
    }
}

// MARK: - Show/hide decision (pure)

enum RestingTypeBarPolicy {
    enum HideReason: Equatable, Sendable {
        case disabled
        case noScreen
        /// The full command bar is open (or opening) in its place.
        case commandBarOpen
        /// Benson is listening, thinking, acting, confirming or driving the pointer. Its own clicks
        /// and lookups near the top edge must never land on the bar.
        case bensonWorking
        case replyShowing
        /// The status pill has something to show where the bar sits.
        case pillInTheWay
        /// The pill has nothing left to show but its panel is still fading out over the bar.
        case pillStillFading
    }

    enum Decision: Equatable, Sendable {
        case show
        case hide(HideReason)
    }

    struct Inputs: Equatable, Sendable {
        var isEnabled: Bool
        var isCommandBarOpen: Bool = false
        var phase: JarvisPhase = .sleeping
        var hasRunningTask: Bool = false
        var hasPendingConfirmation: Bool = false
        var isDrivingPointer: Bool = false
        var isReplyShowing: Bool = false
        /// Anything the pill shows: active phases, error, paused chip, undo, recording, guide, open mic.
        var pillHasContent: Bool = false
        /// The column along the top edge the pill uses for its placement (nil when unknown).
        var pillSlotFrame: CGRect? = nil
        /// The pill panel's actual frame while it is on screen.
        var pillVisibleFrame: CGRect? = nil
        /// Where the resting bar would sit (nil when there is no screen).
        var restingFrame: CGRect?
    }

    static func decide(_ inputs: Inputs) -> Decision {
        guard inputs.isEnabled else { return .hide(.disabled) }
        guard let resting = inputs.restingFrame, !resting.isEmpty else { return .hide(.noScreen) }
        if inputs.isCommandBarOpen { return .hide(.commandBarOpen) }
        switch inputs.phase {
        case .listening, .thinking, .acting, .confirming:
            return .hide(.bensonWorking)
        case .sleeping, .error:
            break
        }
        if inputs.hasRunningTask || inputs.hasPendingConfirmation || inputs.isDrivingPointer {
            return .hide(.bensonWorking)
        }
        if inputs.isReplyShowing { return .hide(.replyShowing) }
        let visiblePillOverlaps = inputs.pillVisibleFrame.map { $0.intersects(resting) } ?? false
        if inputs.pillHasContent {
            guard let slot = inputs.pillSlotFrame else { return .hide(.pillInTheWay) }
            if slot.intersects(resting) || visiblePillOverlaps { return .hide(.pillInTheWay) }
        } else if visiblePillOverlaps {
            return .hide(.pillStillFading)
        }
        return .show
    }

    static func shouldShow(_ inputs: Inputs) -> Bool {
        decide(inputs) == .show
    }
}

// MARK: - Geometry (pure)

enum RestingTypeBarLayout {
    /// Narrow enough to sit just past the notch, wide enough for the label and the shortcut.
    static let minimumWidth: CGFloat = 212
    /// Extra width beyond the notch itself, split between both sides.
    static let notchMargin: CGFloat = 8
    /// Height of the text row that hangs below the notch.
    static let rowHeightBelowNotch: CGFloat = 26
    /// Total height on displays without a notch: about the menu bar plus a few points.
    static let heightWithoutNotch: CGFloat = 28
    static let cornerRadius: CGFloat = 12
    /// Mirrors `StatusPillController`: panel width, and the tallest panel it shows (the confirm card).
    static let pillPanelWidth: CGFloat = 368
    static let pillTallestPanelHeight: CGFloat = 288

    /// Width of the camera housing, from the unobscured areas either side of it (0 without a notch).
    static func notchWidth(screenWidth: CGFloat, notchTop: CGFloat, leftAreaWidth: CGFloat?, rightAreaWidth: CGFloat?) -> CGFloat {
        guard notchTop > 0, let left = leftAreaWidth, let right = rightAreaWidth else { return 0 }
        return max(0, screenWidth - left - right)
    }

    static func width(notchWidth: CGFloat) -> CGFloat {
        notchWidth > 0 ? max(minimumWidth, notchWidth + notchMargin) : minimumWidth
    }

    static func height(notchTop: CGFloat) -> CGFloat {
        notchTop > 0 ? notchTop + rowHeightBelowNotch : heightWithoutNotch
    }

    /// The bar's visible rect in AppKit screen coordinates, flush with the top edge at the center.
    static func barFrame(screenFrame: NSRect, notchTop: CGFloat, notchWidth: CGFloat) -> NSRect {
        let w = width(notchWidth: notchWidth)
        let h = height(notchTop: notchTop)
        return NSRect(x: (screenFrame.midX - w / 2.0).rounded(), y: screenFrame.maxY - h, width: w, height: h)
    }

    /// The panel is the bar itself (no shadow margins, so it only catches clicks on itself) plus
    /// `topBleed` above the screen edge, as the full bar does.
    static func panelFrame(screenFrame: NSRect, notchTop: CGFloat, notchWidth: CGFloat, topBleed: CGFloat) -> NSRect {
        let bar = barFrame(screenFrame: screenFrame, notchTop: notchTop, notchWidth: notchWidth)
        return NSRect(x: bar.minX, y: bar.minY, width: bar.width, height: bar.height + topBleed)
    }

    /// The column along the top edge the status pill uses for a placement: from the screen top down
    /// to the bottom of its tallest panel. Any horizontal overlap with the bar counts as a clash.
    static func pillSlotFrame(placement: StatusPillPlacement, screenFrame: NSRect, notchTop: CGFloat) -> NSRect {
        let originX = StatusPillController.panelOriginX(
            placement: placement,
            screenFrame: screenFrame,
            panelWidth: pillPanelWidth
        )
        let bottom = screenFrame.maxY - max(notchTop, 24) - 2 - pillTallestPanelHeight
        return NSRect(x: originX, y: bottom, width: pillPanelWidth, height: screenFrame.maxY - bottom)
    }

    /// "Option + Space" becomes "⌥ Space"; modifiers in the standard ⌃⌥⇧⌘ order.
    static func keycapHint(forHotkeyName name: String) -> String {
        let parts = name.components(separatedBy: "+").map { $0.trimmingCharacters(in: .whitespaces) }
        guard parts.count >= 2, let key = parts.last, !key.isEmpty else { return name }
        let symbols: [(names: Set<String>, symbol: String)] = [
            (["control", "ctrl"], "⌃"),
            (["option", "opt", "alt"], "⌥"),
            (["shift"], "⇧"),
            (["cmd", "command"], "⌘")
        ]
        let modifiers = Set(parts.dropLast().map { $0.lowercased() })
        let known = symbols.reduce(into: Set<String>()) { $0.formUnion($1.names) }
        guard modifiers.isSubset(of: known) else { return name }
        let prefix = symbols.filter { !$0.names.isDisjoint(with: modifiers) }.map(\.symbol).joined()
        return "\(prefix) \(key)"
    }
}

// MARK: - Panel and view

/// Never key, never main and non-activating: resting on screen never takes keyboard focus or
/// activates Benson. A click on it opens the full command bar.
private final class RestingTypeBarPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect {
        frameRect
    }
}

@MainActor
private final class RestingTypeBarModel: ObservableObject {
    @Published var notchHeight: CGFloat = 0
    @Published var topBleed: CGFloat = 0
    @Published var hotkeyHint: String = "Click"
    @Published var hotkeySpokenName: String?
    var activationHint: String {
        hotkeySpokenName.map { "Opens the command bar. Shortcut: \($0)." } ?? "Opens the command bar."
    }
    @Published var isPresented: Bool = false
}

private struct RestingTypeBarView: View {
    @ObservedObject var model: RestingTypeBarModel
    let onActivate: () -> Void

    @State private var isHovered = false

    private var barShape: UnevenRoundedRectangle {
        UnevenRoundedRectangle(
            topLeadingRadius: 0,
            bottomLeadingRadius: RestingTypeBarLayout.cornerRadius,
            bottomTrailingRadius: RestingTypeBarLayout.cornerRadius,
            topTrailingRadius: 0,
            style: .continuous
        )
    }

    var body: some View {
        Button(action: onActivate) {
            VStack(spacing: 0) {
                Color.clear.frame(height: model.notchHeight + model.topBleed)
                HStack(spacing: 7) {
                    Image(systemName: "keyboard")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(Color.white.opacity(isHovered ? 0.72 : 0.46))
                    Text("Type to Benson")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(Color.white.opacity(isHovered ? 0.84 : 0.54))
                        .lineLimit(1)
                    Spacer(minLength: 6)
                    Text(model.hotkeyHint)
                        .font(.system(size: 10.5, weight: .semibold, design: .rounded))
                        .foregroundStyle(Color.white.opacity(0.42))
                        .lineLimit(1)
                        .fixedSize()
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.white.opacity(0.08), in: Capsule())
                }
                .padding(.horizontal, 12)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
            // Same treatment as the full bar: solid black on every macOS version (no Liquid Glass),
            // rounded bottom corners clipped, and a hairline on the sides and bottom only so the top
            // meets the bezel with no pale line. No shadow: the panel is exactly the bar.
            .background(Color.black)
            .overlay {
                barShape
                    .strokeBorder(Color.white.opacity(isHovered ? 0.16 : 0.11), lineWidth: 0.75)
                    .mask {
                        Rectangle().padding(.top, NotchBarLayout.openTopInset)
                    }
                    .allowsHitTesting(false)
            }
            .clipShape(barShape)
            .contentShape(barShape)
        }
        .buttonStyle(.plain)
        .onHover { isHovered = $0 }
        .accessibilityLabel("Type to Benson")
        .accessibilityHint(Text(model.activationHint))
        .opacity(model.isPresented ? 1.0 : 0.0)
        .offset(y: model.isPresented ? 0 : -6)
        .animation(
            NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? nil : .easeOut(duration: 0.18),
            value: model.isPresented
        )
        .environment(\.colorScheme, .dark)
    }
}

/// The first click on the bar must act even though Benson is not the active app.
private final class RestingTypeBarHostingView: NSHostingView<RestingTypeBarView> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

// MARK: - Controller

/// Resting state of the Notch Command Bar. When "Always show the type bar" is on and Benson is idle,
/// a compact "Type to Benson" bar stays at the top center. A click on it, or the command bar
/// hotkey, opens the full bar through `NotchCommandBarController.show()`; after submit, Esc or
/// losing focus it comes back. It steps aside whenever Benson is working or the status pill or a
/// reply card would sit where it is. With the setting off nothing here is shown.
@MainActor
final class RestingTypeBarController {
    static let shared = RestingTypeBarController()

    /// Idle time before the bar comes back. Longer than the pill's hide debounce plus fade
    /// (220 + 160 ms) and the typed-command dispatch delay (90 ms), so it never flashes between them.
    private static let showDelayNanos: UInt64 = 450_000_000
    /// While the pill is still fading out over the bar, check again this often.
    private static let fadeRetryNanos: UInt64 = 150_000_000
    private static let maxFadeRetries = 20
    /// Keeps the resting bar under the full bar while the full bar animates open.
    private static let handoffNanos: UInt64 = 200_000_000
    /// After one of Benson's own synthetic clicks hits the bar, stay out of the way this long.
    private static let syntheticClickBackoffNanos: UInt64 = 3_000_000_000
    /// Same tag `InputInjector` stamps on every event it posts.
    private static let syntheticEventTag: Int64 = 0x4A52_5653_0001

    private var appState: AppState?
    private var panel: RestingTypeBarPanel?
    private let model = RestingTypeBarModel()
    private var cancellables: Set<AnyCancellable> = []
    private var observers: [(center: NotificationCenter, token: NSObjectProtocol)] = []
    private var showTask: Task<Void, Never>?
    private var hideTask: Task<Void, Never>?
    private var presentTask: Task<Void, Never>?
    /// Display the bar is resting on, kept until it hides or the display in use changes.
    private var pinnedScreenFrame: NSRect?
    private var lastKnownEnabled = false
    private var isStarted = false

    private init() {}

    var isShowing: Bool { panel?.isVisible ?? false }

    func start(appState: AppState) {
        self.appState = appState
        isStarted = true
        lastKnownEnabled = RestingTypeBarSettings.isEnabled()
        cancellables.removeAll()
        for entry in observers { entry.center.removeObserver(entry.token) }
        observers.removeAll()

        watch(appState.$phase.removeDuplicates())
        watch(appState.$pendingConfirmation.map { $0 != nil }.removeDuplicates())
        watch(appState.$canUndoLastTask.removeDuplicates())
        watch(appState.$errorPillLabel.map { $0 != nil }.removeDuplicates())
        watch(appState.$pausedByUserTakeover.removeDuplicates())
        watch(appState.$isScreenRecording.removeDuplicates())
        watch(appState.$screenRecordingCountdown.map { ($0 ?? 0) > 0 }.removeDuplicates())
        watch(appState.$isSessionAwake.removeDuplicates())
        watch(appState.$isWakeListeningEnabled.removeDuplicates())
        watch(appState.$isListeningPausedForLock.removeDuplicates())
        watch(appState.$statusPillPlacement.removeDuplicates())
        watch(appState.$replyText.map { $0 != nil }.removeDuplicates())
        watch(CursorOverlayState.shared.$agentCursorPoint.map { $0 != nil }.removeDuplicates())
        watch(GuideModeController.shared.$activeSteps.map { $0.isEmpty }.removeDuplicates())

        appState.$notchBarHotkey
            .combineLatest(appState.$failedNotchBarHotkey)
            .receive(on: RunLoop.main)
            .sink { [weak self] _ in
                self?.refreshHotkeyLabels()
            }
            .store(in: &cancellables)

        // Follows "Stealth on Screen Share" live, like the status pill. Benson's own screenshots
        // and recordings leave it out regardless, since they exclude every window of this process.
        appState.$stealthOnScreenShare
            .receive(on: RunLoop.main)
            .sink { [weak self] stealth in
                self?.panel?.sharingType = stealth ? .none : .readOnly
            }
            .store(in: &cancellables)

        observe(NotificationCenter.default, UserDefaults.didChangeNotification) { controller in
            let enabled = RestingTypeBarSettings.isEnabled()
            guard enabled != controller.lastKnownEnabled else { return }
            controller.lastKnownEnabled = enabled
            controller.sync()
        }
        observe(NotificationCenter.default, NSApplication.didChangeScreenParametersNotification) { controller in
            controller.relocate()
        }
        // Move to the display in use when the user switches apps or Spaces, as the pill picks the
        // display under the pointer.
        observe(NSWorkspace.shared.notificationCenter, NSWorkspace.activeSpaceDidChangeNotification) { controller in
            controller.relocate()
            if controller.isShowing { controller.panel?.orderFrontRegardless() }
        }
        observe(NSWorkspace.shared.notificationCenter, NSWorkspace.didActivateApplicationNotification) { controller in
            controller.relocate()
        }

        refreshHotkeyLabels()
        sync()
    }

    /// Called by `NotchCommandBarController` whenever the full bar opens or closes.
    func commandBarVisibilityChanged() {
        sync()
    }

    // MARK: Wiring

    private func watch<P: Publisher>(_ publisher: P) where P.Failure == Never {
        publisher
            .map { _ in () }
            .receive(on: RunLoop.main)
            .sink { [weak self] in
                self?.sync()
            }
            .store(in: &cancellables)
    }

    private func observe(
        _ center: NotificationCenter,
        _ name: Notification.Name,
        _ handler: @escaping @MainActor @Sendable (RestingTypeBarController) -> Void
    ) {
        let token = center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in
                guard let self else { return }
                handler(self)
            }
        }
        observers.append((center: center, token: token))
    }

    private func refreshHotkeyLabels() {
        guard let appState else { return }
        let name = appState.commandShortcut.name
        let hint = name.map { RestingTypeBarLayout.keycapHint(forHotkeyName: $0) } ?? "Click"
        if model.hotkeySpokenName != name { model.hotkeySpokenName = name }
        if model.hotkeyHint != hint { model.hotkeyHint = hint }
    }

    // MARK: Decision

    private struct Placement {
        let screenFrame: NSRect
        let notchTop: CGFloat
        let topBleed: CGFloat
        let barFrame: NSRect
        let panelFrame: NSRect
    }

    private func currentPlacement() -> Placement? {
        let screens = NSScreen.screens
        let frames = screens.map(\.frame)
        let chosen: NSRect?
        if let pinned = pinnedScreenFrame, frames.contains(pinned) {
            chosen = pinned
        } else {
            chosen = StatusPillController.screenFrameInUse(mouseLocation: NSEvent.mouseLocation, screenFrames: frames)
        }
        guard let chosen, let screen = screens.first(where: { $0.frame == chosen }) else { return nil }
        let notchTop = screen.safeAreaInsets.top
        let notchWidth = RestingTypeBarLayout.notchWidth(
            screenWidth: screen.frame.width,
            notchTop: notchTop,
            leftAreaWidth: screen.auxiliaryTopLeftArea?.width,
            rightAreaWidth: screen.auxiliaryTopRightArea?.width
        )
        let topBleed = NotchBarLayout.resolvedTopBleed(screenFrame: screen.frame, otherScreenFrames: frames)
        return Placement(
            screenFrame: screen.frame,
            notchTop: notchTop,
            topBleed: topBleed,
            barFrame: RestingTypeBarLayout.barFrame(screenFrame: screen.frame, notchTop: notchTop, notchWidth: notchWidth),
            panelFrame: RestingTypeBarLayout.panelFrame(
                screenFrame: screen.frame,
                notchTop: notchTop,
                notchWidth: notchWidth,
                topBleed: topBleed
            )
        )
    }

    /// The pill panel's frame in AppKit coordinates while it is on screen.
    private func pillVisibleFrame() -> CGRect? {
        guard let cg = StatusPillController.shared.visibleCGFrame,
              let primaryH = NSScreen.screens.first?.frame.height else { return nil }
        return CGRect(x: cg.minX, y: primaryH - cg.minY - cg.height, width: cg.width, height: cg.height)
    }

    private func currentInputs(appState: AppState, placement: Placement?) -> RestingTypeBarPolicy.Inputs {
        let guideActive = GuideModeController.shared.isActive
        let blocking = StatusPillController.hasBlockingPillContent(
            phase: appState.phase,
            hasPendingConfirmation: appState.pendingConfirmation != nil,
            isScreenRecording: appState.isScreenRecording,
            recordingCountdown: appState.screenRecordingCountdown,
            canUndoLastTask: appState.canUndoLastTask,
            errorPillLabel: appState.errorPillLabel,
            pausedByUserTakeover: appState.pausedByUserTakeover,
            isGuideActive: guideActive
        )
        let openMic = StatusPillController.showsOpenMicIndicator(
            phase: appState.phase,
            isSessionAwake: appState.isSessionAwake,
            isListeningEnabled: appState.isWakeListeningEnabled,
            isPausedForLock: appState.isListeningPausedForLock,
            hasOtherPillContent: blocking
        )
        let visiblePill = pillVisibleFrame()
        // The pill stays on the display it appeared on; before it appears, assume it will share
        // the bar's display.
        var pillScreen = placement?.screenFrame
        if let visiblePill,
           let screen = NSScreen.screens.first(where: { $0.frame.contains(CGPoint(x: visiblePill.midX, y: visiblePill.midY)) }) {
            pillScreen = screen.frame
        }
        let pillNotchTop = pillScreen.flatMap { frame in NSScreen.screens.first(where: { $0.frame == frame }) }?
            .safeAreaInsets.top ?? 0
        let slot = pillScreen.map {
            RestingTypeBarLayout.pillSlotFrame(placement: appState.statusPillPlacement, screenFrame: $0, notchTop: pillNotchTop)
        }
        return RestingTypeBarPolicy.Inputs(
            isEnabled: RestingTypeBarSettings.isEnabled(),
            isCommandBarOpen: NotchCommandBarController.shared.isVisible,
            phase: appState.phase,
            hasRunningTask: JarvisOrchestrator.shared.hasRunningTask,
            hasPendingConfirmation: appState.pendingConfirmation != nil,
            isDrivingPointer: appState.agentCursorPoint != nil,
            isReplyShowing: appState.replyText != nil,
            pillHasContent: blocking || openMic,
            pillSlotFrame: slot,
            pillVisibleFrame: visiblePill,
            restingFrame: placement?.barFrame
        )
    }

    private func currentDecision() -> (RestingTypeBarPolicy.Decision, Placement?) {
        // Setting off (the default): nothing to place or measure, and no panel is ever created.
        guard isStarted, let appState, RestingTypeBarSettings.isEnabled() else { return (.hide(.disabled), nil) }
        let placement = currentPlacement()
        return (RestingTypeBarPolicy.decide(currentInputs(appState: appState, placement: placement)), placement)
    }

    // MARK: Show / hide

    private func sync() {
        let (decision, placement) = currentDecision()
        switch decision {
        case .show:
            hideTask?.cancel()
            hideTask = nil
            if let placement, let panel, panel.isVisible, model.isPresented {
                apply(placement, to: panel)
                return
            }
            scheduleShow(afterNanos: Self.showDelayNanos)
        case .hide(let reason):
            showTask?.cancel()
            showTask = nil
            if reason == .commandBarOpen {
                hideAfterHandoff()
            } else {
                hideNow()
            }
        }
    }

    /// Drops the pinned display so the next placement uses the one in use, then re-evaluates.
    private func relocate() {
        guard isStarted else { return }
        pinnedScreenFrame = nil
        sync()
    }

    private func scheduleShow(afterNanos delay: UInt64) {
        // An already pending show keeps its timer, so unrelated state ticks never postpone it.
        guard showTask == nil else { return }
        showTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: delay)
            var retries = 0
            while !Task.isCancelled {
                guard let self else { return }
                let (decision, placement) = self.currentDecision()
                if decision == .show, let placement {
                    self.showTask = nil
                    self.present(placement)
                    return
                }
                guard decision == .hide(.pillStillFading), retries < Self.maxFadeRetries else {
                    self.showTask = nil
                    return
                }
                retries += 1
                try? await Task.sleep(nanoseconds: Self.fadeRetryNanos)
            }
        }
    }

    private func present(_ placement: Placement) {
        guard let appState else { return }
        pinnedScreenFrame = placement.screenFrame
        let p = ensurePanel(frame: placement.panelFrame)
        p.sharingType = appState.stealthOnScreenShare ? .none : .readOnly
        apply(placement, to: p)
        refreshHotkeyLabels()
        if p.isVisible && model.isPresented { return }

        presentTask?.cancel()
        presentTask = nil
        if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion {
            model.isPresented = true
            p.orderFrontRegardless()
            return
        }
        var snap = Transaction(animation: nil)
        snap.disablesAnimations = true
        withTransaction(snap) {
            model.isPresented = false
        }
        // Ordered front without becoming key or activating Benson.
        p.orderFrontRegardless()
        presentTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 16_000_000)
            guard !Task.isCancelled, let self, self.panel?.isVisible == true else { return }
            self.presentTask = nil
            self.model.isPresented = true
        }
    }

    private func apply(_ placement: Placement, to panel: RestingTypeBarPanel) {
        pinnedScreenFrame = placement.screenFrame
        if model.notchHeight != placement.notchTop { model.notchHeight = placement.notchTop }
        if model.topBleed != placement.topBleed { model.topBleed = placement.topBleed }
        if panel.frame != placement.panelFrame {
            panel.setFrame(placement.panelFrame, display: true)
        }
    }

    /// Gets out of the way at once, so it never overlaps the pill or catches one of Benson's clicks.
    private func hideNow() {
        hideTask?.cancel()
        hideTask = nil
        presentTask?.cancel()
        presentTask = nil
        pinnedScreenFrame = nil
        guard let panel, panel.isVisible else {
            if model.isPresented { model.isPresented = false }
            return
        }
        var snap = Transaction(animation: nil)
        snap.disablesAnimations = true
        withTransaction(snap) {
            model.isPresented = false
        }
        panel.orderOut(nil)
    }

    /// The full bar opens over the resting one; the resting one leaves once the full bar covers it.
    private func hideAfterHandoff() {
        guard let panel, panel.isVisible else {
            hideNow()
            return
        }
        guard hideTask == nil else { return }
        hideTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: Self.handoffNanos)
            guard !Task.isCancelled, let self else { return }
            self.hideTask = nil
            if case .hide = self.currentDecision().0 {
                self.hideNow()
            }
        }
    }

    // MARK: Activation

    private func activateFromRest() {
        // Benson's own synthetic clicks (an action or an MCP client aiming at something under the
        // bar) must never open the command bar. Step aside so a retry reaches its real target.
        if let cg = NSApp.currentEvent?.cgEvent,
           cg.getIntegerValueField(.eventSourceUserData) == Self.syntheticEventTag {
            hideNow()
            scheduleShow(afterNanos: Self.syntheticClickBackoffNanos)
            return
        }
        NotchCommandBarController.shared.show()
    }

    private func ensurePanel(frame: NSRect) -> RestingTypeBarPanel {
        if let existing = panel { return existing }
        let p = RestingTypeBarPanel(
            contentRect: frame,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        // Just under the full command bar (`statusBar + 2`), which opens over it.
        p.level = NSWindow.Level(rawValue: NSWindow.Level.statusBar.rawValue + 1)
        p.appearance = NSAppearance(named: .darkAqua)
        p.sharingType = (appState?.stealthOnScreenShare ?? false) ? .none : .readOnly
        p.backgroundColor = .clear
        p.isOpaque = false
        // No window shadow: it would outline the rectangle instead of the rounded bar.
        p.hasShadow = false
        p.hidesOnDeactivate = false
        p.becomesKeyOnlyIfNeeded = true
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        p.isReleasedWhenClosed = false

        let host = RestingTypeBarHostingView(
            rootView: RestingTypeBarView(
                model: model,
                onActivate: { [weak self] in
                    self?.activateFromRest()
                }
            )
        )
        host.sizingOptions = []
        host.frame = NSRect(origin: .zero, size: frame.size)
        host.autoresizingMask = [.width, .height]
        host.wantsLayer = true
        host.layer?.backgroundColor = .clear
        p.contentView = host
        panel = p
        return p
    }
}

// MARK: - Settings row

/// Toggle for "Always show the type bar", placed next to the command bar hotkey in Settings.
struct AlwaysShowTypeBarToggleRow: View {
    let hotkeyName: String?
    private var activationHint: String {
        hotkeyName.map { "Click it or press \($0) to type." } ?? "Click it to type."
    }
    @AppStorage(RestingTypeBarSettings.defaultsKey) private var isOn: Bool = RestingTypeBarSettings.defaultValue

    var body: some View {
        Toggle(isOn: $isOn) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Always show the type bar")
                Text("Keeps a small \"Type to Benson\" bar at the top of the screen while Benson is idle. \(activationHint)")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}
