import AppKit
import AVFoundation
import SwiftUI

/// The menu bar popover: a small control panel. It shows whether Benson is listening (with the
/// listening switch), the session, what happened last and anything that needs attention, and
/// opens Settings, the command bar or quits. Nothing is configured here.
public struct MenuBarPanelView: View {
    @ObservedObject var appState: AppState
    private let onOpenNotchBar: (() -> Void)?
    private let onOpenSettings: ((SettingsPage?) -> Void)?
    private let onRerunSetup: (() -> Void)?
    private let onQuit: (() -> Void)?

    public init(
        appState: AppState = .shared,
        onOpenNotchBar: (() -> Void)? = nil,
        onOpenSettings: ((SettingsPage?) -> Void)? = nil,
        onRerunSetup: (() -> Void)? = nil,
        onQuit: (() -> Void)? = nil
    ) {
        self.appState = appState
        self.onOpenNotchBar = onOpenNotchBar
        self.onOpenSettings = onOpenSettings
        self.onRerunSetup = onRerunSetup
        self.onQuit = onQuit
    }

    static let width: CGFloat = 340

    public var body: some View {
        let setupNeeded = SettingsActions.isSetupNeeded(appState)
        VStack(spacing: 0) {
            header
                .padding(.horizontal, 14)
                .padding(.top, 14)
                .padding(.bottom, 10)

            VStack(spacing: 8) {
                banners
                if setupNeeded {
                    setupCard
                }
                if !setupNeeded || hasSessionContent {
                    sessionCard
                }
                if !setupNeeded {
                    recentCard
                }
            }
            .padding(.horizontal, 12)

            footer
                .padding(.horizontal, 12)
                .padding(.top, 10)
                .padding(.bottom, 12)
        }
        .frame(width: Self.width)
        .fixedSize(horizontal: false, vertical: true)
        .onAppear {
            SettingsActions.refreshOnOpen(appState)
        }
        .onChange(of: appState.isWakeListeningEnabled) { _, enabled in
            SettingsActions.wakeListeningChanged(enabled, appState: appState)
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            SettingsActions.refreshPermissions(appState)
        }
        .task {
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 1_500_000_000)
                if SettingsActions.hasMissingPermission(appState) {
                    SettingsActions.refreshPermissions(appState)
                }
            }
        }
    }

    // MARK: - Header

    private var statusColor: Color {
        if !appState.isWakeListeningEnabled { return .gray }
        if !appState.permissions.microphone { return .orange }
        switch appState.phase {
        case .sleeping: return .green
        case .listening: return .blue
        case .thinking: return .purple
        case .acting: return .blue
        case .confirming: return .orange
        case .error: return .red
        }
    }

    private var wakePhraseName: String {
        WakePhraseChoice.displayName(forPreset: appState.wakeWord.lowercased())
    }

    private var statusLine: String {
        if !appState.isWakeListeningEnabled { return "Listening is off" }
        if !appState.permissions.microphone { return "Needs microphone access" }
        if appState.isListeningPausedForLock { return "Paused while the Mac is locked" }
        switch appState.phase {
        case .sleeping:
            return appState.isSessionAwake
                ? "Listening for follow-ups"
                : "Listening for \u{201C}\(wakePhraseName)\u{201D}"
        case .listening: return "Listening…"
        case .thinking: return "Thinking…"
        case .acting: return "Working…"
        case .confirming: return "Waiting for you to confirm"
        case .error: return appState.errorPillLabel ?? "Something went wrong"
        }
    }

    private var hasMonthlyUsageStats: Bool {
        appState.monthlyUsageStats.totalInputTokens > 0
            || appState.monthlyUsageStats.totalCachedReadTokens > 0
            || appState.monthlyUsageStats.totalEstimatedUSD > 0
    }

    private var header: some View {
        HStack(spacing: 11) {
            ZStack {
                Circle()
                    .fill(statusColor.opacity(0.16))
                Image(systemName: appState.isWakeListeningEnabled ? "waveform" : "waveform.slash")
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(statusColor)
            }
            .frame(width: 32, height: 32)
            .accessibilityHidden(true)

            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 6) {
                    Text("Benson")
                        .font(.system(size: 14.5, weight: .semibold))
                    if hasMonthlyUsageStats {
                        Text("\(appState.monthlyUsageStats.formattedCost) / 30d")
                            .font(.system(size: 10, weight: .medium, design: .monospaced))
                            .foregroundStyle(.secondary)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 1.5)
                            .background(Capsule().fill(Color.primary.opacity(0.07)))
                            .help("Last 30 days: \(appState.monthlyUsageStats.formattedCost) · This session: \(appState.usageStats.formattedCost) · \(appState.monthlyUsageStats.cacheHitPercent)% prompt-cached")
                    }
                }
                Text(statusLine)
                    .font(.system(size: 11.5))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
            .accessibilityElement(children: .combine)

            Spacer(minLength: 6)

            Toggle("Listening", isOn: $appState.isWakeListeningEnabled)
                .toggleStyle(.switch)
                .labelsHidden()
                .controlSize(.small)
                .accessibilityLabel("Wake word listening")
                .help("Turn the microphone and wake word on or off. Benson remembers this after a restart.")
        }
    }

    // MARK: - Banners

    @ViewBuilder
    private var banners: some View {
        if let micNote = appState.micFailureNote {
            let micStatus = AVCaptureDevice.authorizationStatus(for: .audio)
            if micStatus == .denied || micStatus == .restricted {
                SettingsBanner(systemImage: "mic.slash.fill", tint: .orange, text: "Benson can't hear you. \(micNote)", buttonTitle: "Open Settings") {
                    SettingsActions.openSystemSettings(.microphone)
                    SettingsActions.refreshPermissions(appState)
                }
            } else {
                SettingsBanner(systemImage: "mic.slash.fill", tint: .orange, text: "Benson can't hear you. \(micNote)", buttonTitle: "Retry") {
                    WakeAndSTTManager.shared.retryMicrophone()
                }
            }
        } else if appState.isListeningPausedForLock {
            SettingsBanner(systemImage: "lock.fill", tint: .secondary, text: "Listening is paused while the Mac is locked or the display is asleep.")
        } else if appState.isOpenMicHeldForMedia {
            SettingsBanner(systemImage: "speaker.wave.2.fill", tint: .secondary, text: "Media is playing through the speakers, so follow-ups need the wake word.")
        }

        let stale = PermissionRepair.staleKinds(
            hasCompletedOnboarding: appState.hasCompletedOnboarding,
            accessibility: appState.permissions.accessibility,
            screenRecording: appState.permissions.screenRecording
        )
        if !stale.isEmpty {
            SettingsBanner(
                systemImage: "exclamationmark.triangle.fill",
                tint: .orange,
                title: "\(stale.map(\.title).joined(separator: " and ")) needs to be granted again",
                text: "macOS stopped applying it after an update.",
                buttonTitle: "Fix…"
            ) {
                onOpenSettings?(.permissions)
            }
        }

        if let tag = appState.availableUpdateTag {
            SettingsBanner(
                systemImage: "arrow.down.circle.fill",
                tint: .accentColor,
                text: "Update available: \(tag)",
                buttonTitle: "Download",
                prominent: true
            ) {
                NSWorkspace.shared.open(UpdateChecker.releasesPageURL)
            }
            .help("Opens the latest Benson release on GitHub (never auto-installs)")
        }
    }

    // MARK: - Setup

    private var setupCard: some View {
        let hasModel = SettingsActions.hasConfiguredModel(appState)
        return VStack(alignment: .leading, spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                Text("Finish setting up Benson")
                    .font(.system(size: 13, weight: .semibold))
                Text("Benson needs a model and two permissions before it can act.")
                    .font(.system(size: 11.5))
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            VStack(spacing: 6) {
                setupStep("Connect a model", done: hasModel, buttonTitle: "Add Key") {
                    onOpenSettings?(.modelAndKeys)
                }
                setupStep("Accessibility", done: appState.permissions.accessibility, buttonTitle: "Allow") {
                    SettingsActions.requestAccessibility(appState)
                }
                setupStep("Screen Recording", done: appState.permissions.screenRecording, buttonTitle: "Allow") {
                    SettingsActions.requestScreenRecording(appState)
                }
            }

            HStack(spacing: 8) {
                Button {
                    onRerunSetup?()
                } label: {
                    Text("Continue Setup")
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.regular)
                .disabled(onRerunSetup == nil)

                Button {
                    SettingsActions.tryDemo(appState)
                } label: {
                    Label("Try Demo", systemImage: "play.circle")
                }
                .controlSize(.regular)
                .disabled(!SettingsActions.canTryDemo(appState))
                .help("Preview Benson's orb, hand-drawn overlay, and reply card offline (no API key or permissions needed)")
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PanelCardBackground())
    }

    private func setupStep(_ title: String, done: Bool, buttonTitle: String, action: @escaping () -> Void) -> some View {
        HStack(spacing: 8) {
            Image(systemName: done ? "checkmark.circle.fill" : "circle")
                .font(.system(size: 14))
                .foregroundStyle(done ? Color.green : Color.secondary.opacity(0.6))
                .accessibilityHidden(true)
            Text(title)
                .font(.system(size: 12.5))
                .foregroundStyle(done ? Color.secondary : Color.primary)
            Spacer(minLength: 4)
            if !done {
                Button(buttonTitle, action: action)
                    .controlSize(.small)
                    .accessibilityLabel("\(buttonTitle): \(title)")
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(done ? "\(title), done" : title)
    }

    // MARK: - Session

    private var hasSessionContent: Bool {
        appState.sessionTurnCount > 0 || !appState.drawings.isEmpty || !(appState.activeWatcherSummary ?? "").isEmpty
    }

    private var sessionCard: some View {
        let turns = max(1, appState.sessionTurnCount / 2)
        let hasHistory = appState.sessionTurnCount > 0
        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Image(systemName: hasHistory ? "bubble.left.and.bubble.right.fill" : "bubble.left")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(hasHistory ? Color.accentColor : Color.secondary)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 1) {
                    Text(hasHistory ? "Session active" : "Fresh session ready")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(hasHistory ? Color.primary : Color.secondary)
                    if hasHistory {
                        Text("\(turns) \(turns == 1 ? "turn" : "turns")")
                            .font(.system(size: 11))
                            .foregroundStyle(.secondary)
                    }
                }
                .lineLimit(1)
                .accessibilityElement(children: .combine)
                Spacer(minLength: 4)
                if !appState.drawings.isEmpty {
                    Button {
                        appState.clearDrawings()
                    } label: {
                        Label("Clear Drawings", systemImage: "eraser")
                            .labelStyle(.iconOnly)
                    }
                    .controlSize(.small)
                    .help("Clear on-screen drawings")
                    .accessibilityLabel("Clear drawings")
                }
                if hasHistory {
                    Button {
                        JarvisOrchestrator.shared.clearSession(showConfirmation: true)
                    } label: {
                        Label("New Session", systemImage: "arrow.counterclockwise")
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .help("Clear conversation context and start fresh (or say \"new session\")")
                } else {
                    Button {
                        JarvisOrchestrator.shared.clearSession(showConfirmation: true)
                    } label: {
                        Label("New Session", systemImage: "arrow.counterclockwise")
                    }
                    .controlSize(.small)
                    .help("Clear conversation context and start fresh (or say \"new session\")")
                }
            }

            if let watcher = appState.activeWatcherSummary, !watcher.isEmpty {
                HStack(spacing: 6) {
                    Image(systemName: "eye.circle.fill")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(Color.accentColor)
                        .accessibilityHidden(true)
                    Text(watcher)
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.tail)
                    Spacer(minLength: 4)
                    Button {
                        LocalWatcherManager.shared.cancelAll()
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 9, weight: .bold))
                            .foregroundStyle(.secondary)
                            .frame(width: 16, height: 16)
                            .background(Color.primary.opacity(0.08), in: Circle())
                    }
                    .buttonStyle(.plain)
                    .help("Cancel active screen watcher")
                    .accessibilityLabel("Cancel screen watcher")
                }
            }

            if appState.phase == .acting || appState.phase == .thinking {
                Button(role: .destructive) {
                    JarvisOrchestrator.shared.emergencyStop()
                } label: {
                    Label("Stop", systemImage: "stop.fill")
                        .frame(maxWidth: .infinity)
                }
                .controlSize(.small)
                .help("Stop what Benson is doing")
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PanelCardBackground())
    }

    // MARK: - Recent

    private var recentLines: [(label: String, text: String)] {
        var lines: [(String, String)] = []
        let heard = appState.lastHeardCommand.trimmingCharacters(in: .whitespacesAndNewlines)
        if !heard.isEmpty {
            lines.append(("You", "\u{201C}\(heard)\u{201D}"))
        }
        if let reply = appState.lastReplyText?
            .split(whereSeparator: \.isNewline).first.map(String.init)?
            .trimmingCharacters(in: .whitespacesAndNewlines), !reply.isEmpty {
            lines.append(("Benson", reply))
        }
        if lines.isEmpty, let last = appState.recentLog.last {
            lines.append(("Log", Self.strippedTimestamp(last)))
        }
        return lines
    }

    static func strippedTimestamp(_ line: String) -> String {
        guard line.hasPrefix("["), let close = line.firstIndex(of: "]") else { return line }
        return String(line[line.index(after: close)...]).trimmingCharacters(in: .whitespaces)
    }

    private var recentCard: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack {
                Text("Recent")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(.secondary)
                    .accessibilityAddTraits(.isHeader)
                Spacer()
                Button("Activity…") {
                    onOpenSettings?(.activity)
                }
                .buttonStyle(.link)
                .font(.system(size: 11.5))
                .help("Open the activity log in Settings")
            }

            if appState.isWakeListeningEnabled && appState.permissions.microphone {
                PanelLiveMicRow()
            }

            let lines = recentLines
            if lines.isEmpty {
                Text("Nothing yet. Try \u{201C}\(wakePhraseName), open YouTube\u{201D}.")
                    .font(.system(size: 12))
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else {
                ForEach(Array(lines.enumerated()), id: \.offset) { _, line in
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(line.label)
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(.secondary)
                            .frame(width: 44, alignment: .leading)
                        Text(line.text)
                            .font(.system(size: 12))
                            .lineLimit(2)
                            .truncationMode(.tail)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .accessibilityElement(children: .combine)
                }
            }

            if let problem = recentProblem {
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Image(systemName: "exclamationmark.circle.fill")
                        .font(.system(size: 11))
                        .foregroundStyle(.orange)
                        .accessibilityHidden(true)
                    Text(problem)
                        .font(.system(size: 11.5))
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .accessibilityElement(children: .combine)
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PanelCardBackground())
    }

    /// The last failure, for an hour (the same window as the menu bar tooltip).
    private var recentProblem: String? {
        guard let error = appState.lastErrorSummary, !error.isEmpty,
              let at = appState.lastErrorAt else { return nil }
        let age = Date().timeIntervalSince(at)
        guard age < 3_600 else { return nil }
        let minutes = max(0, Int(age / 60))
        return "Last problem (\(minutes == 0 ? "just now" : "\(minutes) min ago")): \(error)"
    }

    // MARK: - Footer

    private var footer: some View {
        HStack(spacing: 8) {
            if let onOpenNotchBar {
                Button(action: onOpenNotchBar) {
                    Label("Command Bar", systemImage: "rectangle.topthird.inset.filled")
                }
                .help(appState.commandShortcut.name.map { "Open Notch Command Bar (\($0))" } ?? "Open Notch Command Bar")
                .accessibilityLabel("Open command bar")
            }
            Spacer(minLength: 4)
            Button("Settings…") {
                onOpenSettings?(nil)
            }
            .keyboardShortcut(",", modifiers: .command)
            .help("Open Benson Settings")
            Button("Quit") {
                SettingsActions.quit(onQuit)
            }
            .help("Quit Benson completely")
        }
        .controlSize(.regular)
    }
}

/// A soft card on the popover's material, matching the setup window's surfaces.
private struct PanelCardBackground: View {
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        RoundedRectangle(cornerRadius: 12, style: .continuous)
            .fill(colorScheme == .dark ? Color.white.opacity(0.06) : Color.white.opacity(0.75))
            .overlay(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .strokeBorder(colorScheme == .dark ? Color.white.opacity(0.08) : Color.black.opacity(0.07), lineWidth: 0.75)
            )
            .shadow(color: colorScheme == .dark ? .clear : Color.black.opacity(0.03), radius: 1.5, y: 1)
    }
}

/// Live mic level and the last words heard. Observes only `PopoverMetricsState`, which updates
/// while the popover is open, so it never re-renders the rest of the panel.
private struct PanelLiveMicRow: View {
    @ObservedObject private var metrics = PopoverMetricsState.shared

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "mic.fill")
                .font(.system(size: 11))
                .foregroundStyle(metrics.micLevel > 0.05 ? Color.green : Color.secondary)
                .accessibilityHidden(true)
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule().fill(Color.primary.opacity(0.08))
                    Capsule()
                        .fill(Color.green)
                        .frame(width: max(4, geo.size.width * CGFloat(metrics.micLevel)))
                }
            }
            .frame(width: 56, height: 5)
            .accessibilityHidden(true)

            Text(metrics.lastHeardPreview.isEmpty ? "Listening for speech…" : "\u{201C}\(metrics.lastHeardPreview)\u{201D}")
                .font(.system(size: 11.5))
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .truncationMode(.head)
        }
        .accessibilityElement(children: .combine)
    }
}
