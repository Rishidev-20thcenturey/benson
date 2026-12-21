import AppKit
import SwiftUI
import XCTest
@testable import JarvisCore

/// Renders the menu bar panel to PNG in light and dark mode, in the states people see most:
/// idle, listening, working, an alert, setup needed, listening off, the effort and model
/// controls with a highlighted row, and a rejected key. Opt-in, like `SettingsSnapshotTests`,
/// because it opens off-screen windows:
///
///     BENSON_SETTINGS_SNAPSHOT_DIR=/path/to/folder swift test --filter MenuBarPanelSnapshotTests
@MainActor
final class MenuBarPanelSnapshotTests: XCTestCase {

    private final class SnapshotWindow: NSWindow {
        override var isKeyWindow: Bool { true }
        override var isMainWindow: Bool { true }
        override func constrainFrameRect(_ frameRect: NSRect, to screen: NSScreen?) -> NSRect { frameRect }
    }

    private struct Saved {
        let providerChoice: LLMProviderChoice
        let hasAnthropicKey: Bool
        let hasOpenAIKey: Bool
        let hasOpenRouterKey: Bool
        let hasCustomKey: Bool
        let openRouterModelID: String
        let reasoningEffort: ReasoningEffortLevel
        let permissions: PermissionStatus
        let hasCompletedOnboarding: Bool
        let isWakeListeningEnabled: Bool
        let phase: JarvisPhase
        let sessionTurnCount: Int
        let lastHeardCommand: String
        let lastErrorSummary: String?
        let availableUpdateTag: String?
        let micFailureNote: String?
        let activeWatcherSummary: String?
        let drawings: [HUDDrawing]
        let monthlyUsageStats: TokenUsageStats
        let usageStats: TokenUsageStats
        let wakeWord: String
        let notchBarHotkey: NotchBarHotkey
    }

    func testRenderMenuBarPanelSnapshots() throws {
        guard let outDir = ProcessInfo.processInfo.environment["BENSON_SETTINGS_SNAPSHOT_DIR"], !outDir.isEmpty else {
            throw XCTSkip("Set BENSON_SETTINGS_SNAPSHOT_DIR to render menu bar panel snapshots.")
        }
        let folder = URL(fileURLWithPath: outDir, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

        _ = NSApplication.shared
        NSApp.setActivationPolicy(.accessory)

        let state = AppState.shared
        let saved = Saved(
            providerChoice: state.providerChoice,
            hasAnthropicKey: state.hasAnthropicKey,
            hasOpenAIKey: state.hasOpenAIKey,
            hasOpenRouterKey: state.hasOpenRouterKey,
            hasCustomKey: state.hasCustomKey,
            openRouterModelID: state.openRouterModelID,
            reasoningEffort: state.reasoningEffort,
            permissions: state.permissions,
            hasCompletedOnboarding: state.hasCompletedOnboarding,
            isWakeListeningEnabled: state.isWakeListeningEnabled,
            phase: state.phase,
            sessionTurnCount: state.sessionTurnCount,
            lastHeardCommand: state.lastHeardCommand,
            lastErrorSummary: state.lastErrorSummary,
            availableUpdateTag: state.availableUpdateTag,
            micFailureNote: state.micFailureNote,
            activeWatcherSummary: state.activeWatcherSummary,
            drawings: state.drawings,
            monthlyUsageStats: state.monthlyUsageStats,
            usageStats: state.usageStats,
            wakeWord: state.wakeWord,
            notchBarHotkey: state.notchBarHotkey
        )
        SettingsActions.isRenderingSnapshot = true
        defer {
            SettingsActions.isRenderingSnapshot = false
            MenuBarPanelView.snapshotHighlight = nil
            restore(saved)
        }

        let states: [(String, () -> Void)] = [
            ("idle", applyIdle),
            ("listening", applyListening),
            ("working", applyWorking),
            ("alert", applyAlert),
            ("setup-needed", applySetupNeeded),
            ("listening-off", applyListeningOff),
            ("controls", applyControls),
            ("key-rejected", applyKeyRejected)
        ]
        for appearance in [NSAppearance.Name.aqua, .darkAqua] {
            let mode = appearance == .aqua ? "light" : "dark"
            for (name, apply) in states {
                MenuBarPanelView.snapshotHighlight = nil
                apply()
                try renderPanel(to: folder.appendingPathComponent("menubar-\(name)-\(mode).png"), appearance: appearance)
            }
        }
    }

    // MARK: - Sample state

    private func applyCommon() {
        let state = AppState.shared
        state.providerChoice = .anthropic
        state.hasAnthropicKey = true
        state.hasOpenAIKey = false
        state.hasOpenRouterKey = false
        state.hasCustomKey = false
        state.reasoningEffort = .lowest
        state.permissions = PermissionStatus(microphone: true, speechRecognition: true, accessibility: true, screenRecording: true, inputMonitoring: true)
        state.hasCompletedOnboarding = true
        state.isWakeListeningEnabled = true
        state.phase = .sleeping
        state.wakeWord = "hey benson"
        state.notchBarHotkey = .optionSpace
        state.sessionTurnCount = 0
        state.lastHeardCommand = ""
        state.clearLastError()
        state.availableUpdateTag = nil
        state.micFailureNote = nil
        state.activeWatcherSummary = nil
        state.drawings = []
        state.monthlyUsageStats = TokenUsageStats(totalInputTokens: 182_000, totalCachedReadTokens: 410_000, totalOutputTokens: 21_000, totalEstimatedUSD: 0.574)
        state.usageStats = TokenUsageStats(totalInputTokens: 9_000, totalCachedReadTokens: 22_000, totalOutputTokens: 1_100, totalEstimatedUSD: 0.061)
    }

    private func applyIdle() {
        applyCommon()
    }

    private func applyListening() {
        applyCommon()
        let state = AppState.shared
        state.sessionTurnCount = 6
        state.phase = .listening
    }

    private func applyWorking() {
        applyCommon()
        let state = AppState.shared
        state.sessionTurnCount = 4
        state.noteHeardCommand("find the cheapest flight to Lisbon in March")
        state.drawings = [HUDDrawing(kind: .circle, x: 400, y: 300)]
        state.activeWatcherSummary = "Watching for \u{201C}Download complete\u{201D}"
        state.phase = .acting
    }

    private func applyAlert() {
        applyCommon()
        let state = AppState.shared
        state.sessionTurnCount = 2
        state.micFailureNote = "Your microphone was disconnected."
        state.availableUpdateTag = "v0.6.0"
    }

    private func applySetupNeeded() {
        applyCommon()
        let state = AppState.shared
        state.hasAnthropicKey = false
        state.permissions = PermissionStatus(microphone: true, speechRecognition: false, accessibility: false, screenRecording: true, inputMonitoring: false)
        state.hasCompletedOnboarding = false
        state.availableUpdateTag = "v0.6.0"
        state.monthlyUsageStats = TokenUsageStats()
    }

    private func applyListeningOff() {
        applyCommon()
        let state = AppState.shared
        state.isWakeListeningEnabled = false
        state.sessionTurnCount = 2
    }

    private func applyControls() {
        applyCommon()
        let state = AppState.shared
        state.providerChoice = .openRouter
        state.hasOpenRouterKey = true
        state.openRouterModelID = "anthropic/claude-haiku-5.5"
        state.reasoningEffort = .medium
        state.sessionTurnCount = 6
        MenuBarPanelView.snapshotHighlight = .model
    }

    private func applyKeyRejected() {
        applyCommon()
        let state = AppState.shared
        state.reasoningEffort = .high
        state.sessionTurnCount = 2
        state.noteHeardCommand("open my calendar")
        state.recordError("Anthropic rejected your API key. Check or replace it in Settings.")
    }

    private func restore(_ saved: Saved) {
        let state = AppState.shared
        state.providerChoice = saved.providerChoice
        state.hasAnthropicKey = saved.hasAnthropicKey
        state.hasOpenAIKey = saved.hasOpenAIKey
        state.hasOpenRouterKey = saved.hasOpenRouterKey
        state.hasCustomKey = saved.hasCustomKey
        state.openRouterModelID = saved.openRouterModelID
        state.reasoningEffort = saved.reasoningEffort
        state.permissions = saved.permissions
        state.hasCompletedOnboarding = saved.hasCompletedOnboarding
        state.isWakeListeningEnabled = saved.isWakeListeningEnabled
        state.phase = saved.phase
        state.sessionTurnCount = saved.sessionTurnCount
        state.lastHeardCommand = saved.lastHeardCommand
        if let error = saved.lastErrorSummary {
            state.recordError(error)
        } else {
            state.clearLastError()
        }
        state.availableUpdateTag = saved.availableUpdateTag
        state.micFailureNote = saved.micFailureNote
        state.activeWatcherSummary = saved.activeWatcherSummary
        state.drawings = saved.drawings
        state.monthlyUsageStats = saved.monthlyUsageStats
        state.usageStats = saved.usageStats
        state.wakeWord = saved.wakeWord
        state.notchBarHotkey = saved.notchBarHotkey
    }

    // MARK: - Rendering

    private static let margin: CGFloat = 24

    private func renderPanel(to url: URL, appearance: NSAppearance.Name) throws {
        let root = MenuBarPanelView(
            appState: AppState.shared,
            onOpenNotchBar: {},
            onOpenSettings: { _ in },
            onRerunSetup: {},
            onQuit: {}
        )
        .background(MenuMaterial())
        .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(MenuOutline())
        .padding(Self.margin)
        .background(Desktop())
        .environment(\.controlActiveState, .key)

        let host = NSHostingController(rootView: root)
        host.sizingOptions = [.preferredContentSize]
        let width = MenuBarPanelView.width + Self.margin * 2
        let fitting = host.sizeThatFits(in: NSSize(width: width, height: 2_000))
        let size = NSSize(width: width, height: ceil(fitting.height))
        let window = SnapshotWindow(contentRect: NSRect(origin: .zero, size: size), styleMask: [.borderless], backing: .buffered, defer: false)
        window.appearance = NSAppearance(named: appearance)
        window.isReleasedWhenClosed = false
        window.contentViewController = host
        window.setContentSize(size)
        window.setFrameOrigin(NSPoint(x: -6_000, y: -6_000))
        window.orderFrontRegardless()
        defer {
            window.orderOut(nil)
            window.contentViewController = nil
        }
        RunLoop.main.run(until: Date().addingTimeInterval(1.0))
        window.contentView?.layoutSubtreeIfNeeded()
        window.displayIfNeeded()
        RunLoop.main.run(until: Date().addingTimeInterval(0.3))
        guard let image = CGWindowListCreateImage(.null, .optionIncludingWindow, CGWindowID(window.windowNumber), [.boundsIgnoreFraming, .bestResolution]) else {
            XCTFail("Could not capture \(url.lastPathComponent)")
            return
        }
        guard let data = NSBitmapImageRep(cgImage: image).representation(using: .png, properties: [:]) else {
            XCTFail("Could not encode \(url.lastPathComponent)")
            return
        }
        try data.write(to: url)
    }
}

/// The popover's material, blended with the "desktop" drawn behind it in the same window.
private struct MenuMaterial: NSViewRepresentable {
    func makeNSView(context: Context) -> NSVisualEffectView {
        let view = NSVisualEffectView()
        view.material = .popover
        view.blendingMode = .withinWindow
        view.state = .active
        return view
    }

    func updateNSView(_ nsView: NSVisualEffectView, context: Context) {}
}

private struct MenuOutline: View {
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        RoundedRectangle(cornerRadius: 12, style: .continuous)
            .strokeBorder(colorScheme == .dark ? Color.white.opacity(0.14) : Color.black.opacity(0.12), lineWidth: 0.5)
    }
}

/// A plain stand-in for a wallpaper, so the material has something to show through.
private struct Desktop: View {
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        LinearGradient(
            colors: colorScheme == .dark
                ? [Color(red: 0.10, green: 0.13, blue: 0.22), Color(red: 0.20, green: 0.14, blue: 0.24)]
                : [Color(red: 0.62, green: 0.74, blue: 0.90), Color(red: 0.86, green: 0.78, blue: 0.86)],
            startPoint: .topLeading,
            endPoint: .bottomTrailing
        )
    }
}
