import AppKit
import AVFoundation
import Security
import ServiceManagement
import Speech
import SwiftUI

public struct SettingsView: View {
    @ObservedObject var appState: AppState
    private let onOpenNotchBar: (() -> Void)?
    private let onRerunSetup: (() -> Void)?
    private let onQuit: (() -> Void)?

    private enum FocusField: Hashable {
        case anthropicKey, openAIKey, openRouterKey, customBaseURL, customModelID, customKey, jevKey, geminiDecisionKey, groqKey
        case wakeWord, manualCommand, newBlockedApp, cdpPort
    }

    @FocusState private var focusedField: FocusField?
    @State private var openAIInput: String = ""
    @State private var openRouterInput = ""
    @State private var anthropicInput: String = ""
    @State private var customKeyInput: String = ""
    @State private var jevKeyInput: String = ""
    @State private var geminiDecisionKeyInput: String = ""
    @State private var groqKeyInput: String = ""
    @State private var groqStatusNote: String = ""
    @State private var newBlockedAppInput: String = ""
    @State private var keyStatusNote: String = ""
    @State private var mcpCopiedNote: Bool = false
    @State private var manualCommand: String = ""
    @State private var showAdvanced: Bool = false
    @State private var showAdvModel: Bool = false
    @State private var showAdvVoice: Bool = false
    @State private var showAdvAutomation: Bool = false
    @State private var showAdvSystem: Bool = false
    @State private var detectedModels: [String] = []
    @State private var detectedModelsBaseURL: String = ""
    @State private var endpointStatusNote: String = ""
    @State private var isDetectingModels: Bool = false
    @State private var memoryClearedNote: Bool = false
    @State private var shortcutsClearedNote: Bool = false
    @State private var launchAtLogin: Bool = (SMAppService.mainApp.status == .enabled)
    @State private var launchAtLoginNote: String = ""
    @State private var keyStatusIsProblem: Bool = false
    @State private var isCheckingKey: Bool = false
    @State private var verifyKeyGeneration: Int = 0
    @State private var showThingsToTry: Bool = false
    @State private var diagnosticsCopiedNote: Bool = false
    @State private var inputDevices: [AudioInputDeviceInfo] = []
    @State private var showCustomWakeField: Bool = false
    @State private var customWakeWordDraft: String = ""
    @State private var permissionRepairNote: String = ""

    public init(
        appState: AppState = .shared,
        onOpenNotchBar: (() -> Void)? = nil,
        onRerunSetup: (() -> Void)? = nil,
        onQuit: (() -> Void)? = nil
    ) {
        self.appState = appState
        self.onOpenNotchBar = onOpenNotchBar
        self.onRerunSetup = onRerunSetup
        self.onQuit = onQuit
    }

    private var isSetupNeeded: Bool {
        JarvisAppDelegate.needsSetup(
            providerChoice: appState.providerChoice,
            hasAnthropicKey: appState.hasAnthropicKey,
            hasOpenAIKey: appState.hasOpenAIKey,
            hasCustomKey: appState.hasCustomKey,
            hasOpenRouterKey: appState.hasOpenRouterKey,
            customBaseURL: appState.customBaseURL,
            customModelID: appState.customModelID,
            hasAccessibility: appState.permissions.accessibility,
            hasScreenRecording: appState.permissions.screenRecording
        )
    }

    public var body: some View {
        let setupNeeded = isSetupNeeded
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                headerRow
                listeningStatusBanner
                if let updateTag = appState.availableUpdateTag {
                    updateBanner(tag: updateTag)
                }
                stalePermissionCard
                sessionBar
                apiCard
                if setupNeeded {
                    permissionsAndTestCard(prominentDemo: true)
                    voiceAndPrivacyCard
                } else {
                    voiceAndPrivacyCard
                    permissionsAndTestCard(prominentDemo: false)
                }
                thingsToTryCard
                advancedDisclosure
            }
            .padding(16)
            .background(
                Color.clear
                    .contentShape(Rectangle())
                    .onTapGesture { dismissFocus() }
            )
        }
        .frame(width: 444, height: 600)
        .onAppear {
            appState.refreshKeychainStatus()
            appState.isEarlybirdAvailable = EarlybirdLocalSTT.isAvailableOnDisk()
            appState.isSileroVADInstalled = SileroVADController.isModelCachedOnDisk()
            appState.isSmartTurnInstalled = SmartTurnController.isModelCachedOnDisk()
            appState.isSpeakerModelInstalled = SpeakerVerifierController.isModelCachedOnDisk()
            appState.isSpeakerEnrolled = SpeakerVerifierController.shared.isEnrolled
            appState.speakerEnrollProgress = SpeakerVerifierController.shared.isEnrolled
                ? SpeakerVerifierController.requiredEnrollmentPhrases
                : SpeakerVerifierController.shared.pendingEnrollmentCount(deviceID: SpeakerVerifierController.currentDefaultInputDeviceUID())
            appState.isEnhancerModelInstalled = SpeechEnhancerController.isModelCachedOnDisk()
            ParakeetLocalSTT.shared.refreshInstallState()
            appState.refreshMemoryUsage()
            launchAtLogin = (SMAppService.mainApp.status == .enabled)
            inputDevices = AudioInputDevices.availableInputs()
            refreshPermissions()
            dismissFocus()
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            refreshPermissions()
        }
        .onReceive(NotificationCenter.default.publisher(for: .bensonSettingsPopoverClosed)) { _ in
            cancelPendingKeyVerification()
            openAIInput = ""
            openRouterInput = ""
            anthropicInput = ""
            customKeyInput = ""
            jevKeyInput = ""
            geminiDecisionKeyInput = ""
            groqKeyInput = ""
            groqStatusNote = ""
            keyStatusNote = ""
            detectedModels = []
            detectedModelsBaseURL = ""
            endpointStatusNote = ""
        }
        .task {
            try? await Task.sleep(nanoseconds: 40_000_000)
            dismissFocus()

            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 1_500_000_000)
                if !appState.permissions.microphone || !appState.permissions.accessibility
                    || !appState.permissions.screenRecording || !appState.permissions.inputMonitoring {
                    refreshPermissions()
                }
            }
        }
    }

    private func dismissFocus() {
        focusedField = nil
        NSApp.keyWindow?.makeFirstResponder(nil)
    }

    // MARK: - Header

    private var headerRow: some View {
        HStack(spacing: 8) {
            Circle()
                .fill(statusColor)
                .frame(width: 9, height: 9)
                .help(statusTooltip)
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text("Benson")
                        .font(.system(size: 17, weight: .semibold, design: .rounded))
                    if hasMonthlyUsageStats {
                        Text("\(appState.monthlyUsageStats.formattedCost) / 30d")
                            .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                            .foregroundStyle(.secondary)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(Color.primary.opacity(0.07), in: Capsule())
                            .help("Last 30 days: \(appState.monthlyUsageStats.formattedCost) · This session: \(appState.usageStats.formattedCost) · \(appState.monthlyUsageStats.cacheHitPercent)% prompt-cached")
                    }
                }
                PopoverMemorySubtitleView(isSessionAwake: appState.isSessionAwake)
            }
            Spacer()

            if let onOpenNotchBar {
                Button(action: onOpenNotchBar) {
                    Image(systemName: "rectangle.topthird.inset.filled")
                        .font(.system(size: 13))
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
                .help(appState.commandShortcut.name.map { "Open Notch Command Bar (\($0))" } ?? "Open Notch Command Bar")
                .accessibilityLabel("Open command bar")
            }

            HStack(spacing: 5) {
                Text("Listening")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .accessibilityHidden(true)
                Toggle("Listening", isOn: $appState.isWakeListeningEnabled)
                    .labelsHidden()
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .accessibilityLabel("Wake word listening")
            }
            .help("Turn the microphone and wake word on or off. Benson remembers this after a restart.")
            .onChange(of: appState.isWakeListeningEnabled) { _, enabled in
                appState.isListeningPausedForLock = false
                if enabled {
                    let micStatus = AVCaptureDevice.authorizationStatus(for: .audio)
                    switch micStatus {
                    case .authorized:
                        appState.micFailureNote = nil
                        WakeAndSTTManager.shared.startListening()
                    case .notDetermined:
                        appState.micFailureNote = "Microphone access is needed before Benson can listen."
                        Task { @MainActor in
                            let perms = await WakeAndSTTManager.shared.requestPermissions()
                            refreshPermissions()
                            if perms.mic {
                                appState.micFailureNote = nil
                            } else {
                                appState.micFailureNote = "Microphone permission is off. Allow Benson in System Settings > Privacy & Security > Microphone."
                            }
                        }
                    case .denied, .restricted:
                        appState.permissions.microphone = false
                        appState.micFailureNote = "Microphone permission is off. Allow Benson in System Settings > Privacy & Security > Microphone."
                    @unknown default:
                        appState.micFailureNote = "Microphone permission is unavailable. Check System Settings > Privacy & Security > Microphone."
                    }
                } else {
                    appState.micFailureNote = nil
                    WakeAndSTTManager.shared.stopListening()
                }
            }

            Button("Quit") {
                if let onQuit {
                    onQuit()
                } else {
                    WakeAndSTTManager.shared.stopListening()
                    AppState.shared.flushLogsNow()
                    NSApplication.shared.terminate(nil)
                }
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
            .help("Quit Benson completely")
        }
    }

    /// Says why Benson cannot hear right now, instead of leaving it to a log line.
    @ViewBuilder
    private var listeningStatusBanner: some View {
        if let micNote = appState.micFailureNote {
            let micStatus = AVCaptureDevice.authorizationStatus(for: .audio)
            if micStatus == .denied || micStatus == .restricted {
                noticeBanner(icon: "mic.slash.fill", tint: .orange, text: "Benson can't hear you. \(micNote)", buttonTitle: "Open Settings") {
                    if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone") {
                        NSWorkspace.shared.open(url)
                    }
                    refreshPermissions()
                }
            } else {
                noticeBanner(icon: "mic.slash.fill", tint: .orange, text: "Benson can't hear you. \(micNote)", buttonTitle: "Retry") {
                    WakeAndSTTManager.shared.retryMicrophone()
                }
            }
        } else if appState.isListeningPausedForLock {
            noticeBanner(
                icon: "lock.fill",
                tint: .secondary,
                text: "Listening is paused while the Mac is locked or the display is asleep.",
                buttonTitle: nil,
                action: nil
            )
        } else if appState.isOpenMicHeldForMedia {
            noticeBanner(
                icon: "speaker.wave.2.fill",
                tint: .secondary,
                text: "Media is playing through the speakers, so follow-ups need the wake word.",
                buttonTitle: nil,
                action: nil
            )
        }
    }

    private func noticeBanner(
        icon: String,
        tint: Color,
        text: String,
        buttonTitle: String?,
        action: (() -> Void)?
    ) -> some View {
        HStack(alignment: .top, spacing: 8) {
            Image(systemName: icon)
                .font(.system(size: 12))
                .foregroundStyle(tint)
                .accessibilityHidden(true)
            Text(text)
                .font(.caption)
                .foregroundStyle(.primary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
            if let buttonTitle, let action {
                Button(buttonTitle, action: action)
                    .controlSize(.mini)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(Color.primary.opacity(0.05), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .stroke(Color.primary.opacity(0.08), lineWidth: 0.75)
        )
    }

    /// After an update, macOS can keep showing Benson as allowed while the permission no longer
    /// applies to the new copy. This card explains the remove-and-re-add step and offers to do the
    /// removal.
    @ViewBuilder
    private var stalePermissionCard: some View {
        let stale = PermissionRepair.staleKinds(
            hasCompletedOnboarding: appState.hasCompletedOnboarding,
            accessibility: appState.permissions.accessibility,
            screenRecording: appState.permissions.screenRecording
        )
        if !stale.isEmpty {
            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 6) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundStyle(.orange)
                        .accessibilityHidden(true)
                    Text("\(stale.map(\.title).joined(separator: " and ")) needs to be granted again")
                        .font(.subheadline.weight(.semibold))
                }
                Text(PermissionRepair.explanation)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                ForEach(stale, id: \.rawValue) { kind in
                    HStack(spacing: 6) {
                        Text(kind.title)
                            .font(.caption.weight(.medium))
                        Spacer()
                        Button("Reset Benson's Entry") {
                            repairPermission(kind)
                        }
                        .controlSize(.mini)
                        .help("Removes Benson's old entry so macOS asks again, then opens the \(kind.title) list")
                        Button("Open Settings") {
                            if let url = URL(string: kind.settingsURL) {
                                NSWorkspace.shared.open(url)
                            }
                        }
                        .controlSize(.mini)
                    }
                }
                if !permissionRepairNote.isEmpty {
                    Text(permissionRepairNote)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(11)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.orange.opacity(0.09), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .stroke(Color.orange.opacity(0.25), lineWidth: 0.75)
            )
        }
    }

    private func repairPermission(_ kind: PermissionRepair.Kind) {
        let cleared = PermissionRepair.resetOwnEntry(kind: kind)
        switch kind {
        case .accessibility:
            _ = AccessibilityEngine.shared.isTrusted(prompt: true)
        case .screenRecording:
            _ = ScreenVisionEngine.shared.requestScreenRecordingPermission()
        }
        if let url = URL(string: kind.settingsURL) {
            NSWorkspace.shared.open(url)
        }
        permissionRepairNote = cleared
            ? "Old entry removed. Turn Benson on in the \(kind.title) list. Screen Recording also needs Benson to be quit and reopened."
            : "Could not remove the old entry automatically. In the \(kind.title) list, select Benson, click the minus button, then add it again."
        refreshPermissions()
    }

    /// Example commands, how to stop, and the two files that teach Benson your preferences.
    private var thingsToTryCard: some View {
        DisclosureGroup("Things to Try", isExpanded: $showThingsToTry) {
            VStack(alignment: .leading, spacing: 6) {
                ForEach(ThingsToTry.examples) { example in
                    VStack(alignment: .leading, spacing: 1) {
                        Text("\"\(example.phrase)\"")
                            .font(.caption.weight(.medium))
                        Text(example.note)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                    .accessibilityElement(children: .combine)
                }
                Divider()
                Text(ThingsToTry.howToStop)
                    .font(.caption)
                    .fixedSize(horizontal: false, vertical: true)
                Text("Moving the mouse while Benson is clicking also takes control back.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                Divider()
                HStack(spacing: 6) {
                    VStack(alignment: .leading, spacing: 1) {
                        Text("Teach Benson your preferences")
                            .font(.caption.weight(.medium))
                        Text("Standing instructions live in memory.md, voice shortcuts in shortcuts.md. Both stay on your Mac.")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer(minLength: 4)
                    Button("Instructions") {
                        JarvisMemoryStore.shared.openInDefaultEditor()
                    }
                    .controlSize(.mini)
                    .help("Open memory.md (for example: \"Use Apple Mail for email\")")
                    Button("Shortcuts") {
                        JarvisShortcutStore.shared.openInDefaultEditor()
                    }
                    .controlSize(.mini)
                    .help("Open shortcuts.md")
                }
            }
            .padding(.top, 8)
        }
        .font(.subheadline.weight(.medium))
        .padding(.horizontal, 11)
        .padding(.vertical, 9)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.primary.opacity(0.04), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }

    private func updateBanner(tag: String) -> some View {
        HStack(spacing: 8) {
            Image(systemName: "arrow.down.circle.fill")
                .font(.system(size: 13))
                .foregroundStyle(Color.accentColor)
            Text("Update available: \(tag)")
                .font(.caption.weight(.medium))
            Spacer()
            Button {
                NSWorkspace.shared.open(UpdateChecker.releasesPageURL)
            } label: {
                HStack(spacing: 3) {
                    Text("Download")
                    Image(systemName: "arrow.up.right")
                        .font(.system(size: 10, weight: .semibold))
                }
                .font(.caption2.weight(.semibold))
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.mini)
            .help("Opens the latest Benson release on GitHub (never auto-installs)")
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(Color.accentColor.opacity(0.10), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .stroke(Color.accentColor.opacity(0.22), lineWidth: 0.75)
        )
    }

    private var hasMonthlyUsageStats: Bool {
        appState.monthlyUsageStats.totalInputTokens > 0
            || appState.monthlyUsageStats.totalCachedReadTokens > 0
            || appState.monthlyUsageStats.totalEstimatedUSD > 0
    }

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

    private var statusTooltip: String {
        if !appState.isWakeListeningEnabled { return "Wake word listening is off" }
        if !appState.permissions.microphone { return "Microphone permission required" }
        return ""
    }

    // MARK: - Session Quick Bar

    private var sessionBar: some View {
        let turns = max(1, appState.sessionTurnCount / 2)
        let hasHistory = appState.sessionTurnCount > 0
        return VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Image(systemName: hasHistory ? "bubble.left.and.bubble.right.fill" : "bubble.left")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(hasHistory ? Color.accentColor : Color.secondary)

                Text(hasHistory
                     ? "Session active · \(turns) \(turns == 1 ? "turn" : "turns")"
                     : "Fresh session ready")
                    .font(.subheadline.weight(.semibold))
                    .foregroundStyle(hasHistory ? Color.primary : Color.secondary)
                    .lineLimit(1)

                Spacer()

                if !appState.drawings.isEmpty {
                    Button {
                        appState.clearDrawings()
                    } label: {
                        Label("Clear Drawings", systemImage: "eraser")
                            .font(.caption.weight(.medium))
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                    .help("Clear on-screen drawings")
                }

                if hasHistory {
                    Button {
                        JarvisOrchestrator.shared.clearSession(showConfirmation: true)
                    } label: {
                        Label("New Session", systemImage: "arrow.counterclockwise")
                            .font(.caption.weight(.semibold))
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .help("Clear conversation context and start fresh (or say \"new session\")")
                } else {
                    Button {
                        JarvisOrchestrator.shared.clearSession(showConfirmation: true)
                    } label: {
                        Label("New Session", systemImage: "arrow.counterclockwise")
                            .font(.caption.weight(.semibold))
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                    .help("Clear conversation context and start fresh (or say \"new session\")")
                }
            }

            if let watcher = appState.activeWatcherSummary, !watcher.isEmpty {
                Divider()
                HStack(spacing: 6) {
                    Image(systemName: "eye.circle.fill")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(Color.accentColor)
                    Text(watcher)
                        .font(.caption2.weight(.medium))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.tail)
                    Spacer(minLength: 4)
                    Button {
                        LocalWatcherManager.shared.cancelAll()
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 10, weight: .bold))
                            .foregroundStyle(.secondary)
                            .frame(width: 16, height: 16)
                            .background(Color.primary.opacity(0.08), in: Circle())
                    }
                    .buttonStyle(.plain)
                    .help("Cancel active screen watcher")
                    .accessibilityLabel("Cancel screen watcher")
                }
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(Color.primary.opacity(0.045), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(Color.primary.opacity(0.07), lineWidth: 0.7)
        )
    }

    // MARK: - API Keys (BYOK)

    private var isGeminiCustomEndpoint: Bool {
        let u = appState.customBaseURL.lowercased()
        let m = appState.customModelID.lowercased()
        return u.contains("googleapis.com") || u.contains("gemini") || m.contains("gemini")
    }

    private var customEndpointWarning: String? {
        if isGeminiCustomEndpoint {
            return "Experimental · Uses 0-1000 coordinates automatically on Auto (tuned best for Claude Haiku 5.5)."
        }
        let lowModel = appState.customModelID.lowercased()
        if !lowModel.contains("haiku-5-5") && !lowModel.contains("haiku-5.5") {
            return "Experimental · Tuned for Claude Haiku 5.5 (or use the OpenRouter tab above)."
        }
        return nil
    }

    private var effortNote: String {
        if appState.providerChoice == .openAI {
            return "On GPT-6 Luna, Lowest skips thinking (fastest), Low adds a little, and Max equals High."
        }
        if appState.providerChoice == .openRouter {
            if OpenRouterCatalog.usesAnthropicMessagesAPI(modelID: appState.openRouterModelID) {
                return "On Anthropic models via OpenRouter, Lowest and Low are the same (both use low). Medium is the first step up."
            }
            return "Lowest omits the reasoning setting. Low to High send it; Max sends High."
        }
        if appState.providerChoice == .custom {
            return "Lowest omits the reasoning setting. Low to High send it; Max sends High."
        }
        return "On Anthropic, Lowest and Low are the same (both use low). Medium is the first step up."
    }

    private var apiCard: some View {
        card("Model & API Key (Keychain)") {
            if appState.providerChoice == .custom {
                HStack(spacing: 8) {
                    Image(systemName: "server.rack")
                        .foregroundStyle(.blue)
                    VStack(alignment: .leading, spacing: 1) {
                        Text("Custom / Local (Experimental)")
                            .font(.subheadline.weight(.medium))
                        Text(appState.customModelID.isEmpty ? appState.customBaseURL : appState.customModelID)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                    Spacer()
                    Button("Use Cloud") {
                        cancelPendingKeyVerification()
                        keyStatusNote = ""
                        appState.providerChoice = .anthropic
                    }
                    .controlSize(.mini)
                }
                if let warning = customEndpointWarning {
                    Text(warning)
                        .font(.caption2)
                        .foregroundStyle(.orange)
                }
            } else {
                Picker("Provider", selection: $appState.providerChoice) {
                    Text("Anthropic").tag(LLMProviderChoice.anthropic)
                    Text("OpenAI").tag(LLMProviderChoice.openAI)
                    Text("OpenRouter").tag(LLMProviderChoice.openRouter)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .onChange(of: appState.providerChoice) { _, _ in
                    cancelPendingKeyVerification()
                    keyStatusNote = ""
                    openRouterInput = ""
                    dismissFocus()
                }

                if appState.providerChoice == .openRouter {
                    openRouterSettings
                } else if appState.providerChoice == .openAI {
                    HStack(spacing: 6) {
                        Text("Model")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Text("GPT-6 Luna")
                            .font(.caption.weight(.semibold))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2)
                            .background(Color.primary.opacity(0.07), in: Capsule())
                        Spacer()
                    }
                    Text("Benson is tuned best for Claude Haiku 5.5.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                    keyRow(
                        label: "OpenAI",
                        placeholder: "sk-...",
                        field: .openAIKey,
                        isSaved: appState.hasOpenAIKey,
                        input: $openAIInput,
                        onSave: {
                            let savedKey = openAIInput
                            let status = KeychainStore.saveWithStatus(openAIInput, for: .openAI)
                            if status == errSecSuccess {
                                openAIInput = ""
                                appState.refreshKeychainStatus()
                                keyStatusNote = "OpenAI key saved."
                                dismissFocus()
                                verifySavedKey(savedKey, provider: .openAI)
                            } else {
                                cancelPendingKeyVerification()
                                keyStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                            }
                        },
                        onClear: {
                            cancelPendingKeyVerification()
                            KeychainStore.delete(.openAI)
                            appState.refreshKeychainStatus()
                            keyStatusNote = "OpenAI key removed."
                            dismissFocus()
                        }
                    )
                } else {
                    HStack(spacing: 6) {
                        Text("Model")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Text("Claude Haiku 5.5")
                            .font(.caption.weight(.semibold))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2)
                            .background(Color.accentColor.opacity(0.14), in: Capsule())
                        Spacer()
                    }
                    keyRow(
                        label: "Anthropic",
                        placeholder: "sk-ant-...",
                        field: .anthropicKey,
                        isSaved: appState.hasAnthropicKey,
                        input: $anthropicInput,
                        onSave: {
                            let savedKey = anthropicInput
                            let status = KeychainStore.saveWithStatus(anthropicInput, for: .anthropic)
                            if status == errSecSuccess {
                                anthropicInput = ""
                                appState.refreshKeychainStatus()
                                keyStatusNote = "Anthropic key saved."
                                dismissFocus()
                                verifySavedKey(savedKey, provider: .anthropic)
                            } else {
                                cancelPendingKeyVerification()
                                keyStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                            }
                        },
                        onClear: {
                            cancelPendingKeyVerification()
                            KeychainStore.delete(.anthropic)
                            appState.refreshKeychainStatus()
                            keyStatusNote = "Anthropic key removed."
                            dismissFocus()
                        }
                    )
                }
            }

            if !keyStatusNote.isEmpty {
                HStack(spacing: 5) {
                    if isCheckingKey {
                        ProgressView().controlSize(.mini)
                    }
                    Text(keyStatusNote)
                        .font(.caption)
                        .foregroundStyle(
                            (keyStatusNote.hasPrefix("Could not save") || keyStatusIsProblem) ? Color.orange : Color.secondary
                        )
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            Divider()

            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 8) {
                    Text("Effort")
                        .font(.subheadline)
                        .frame(width: 84, alignment: .leading)
                    Picker("Effort", selection: simpleEffortBinding) {
                        ForEach(SimpleEffortLevel.allCases) { level in
                            Text(level.displayName).tag(level)
                        }
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .accessibilityLabel("Effort")
                }
                Text(SimpleEffortLevel(effort: appState.reasoningEffort).detail)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .help("How hard the model thinks before acting (also controllable by voice). The exact level is under Advanced.")
        }
    }

    private var simpleEffortBinding: Binding<SimpleEffortLevel> {
        Binding(
            get: { SimpleEffortLevel(effort: appState.reasoningEffort) },
            set: { appState.reasoningEffort = $0.effort }
        )
    }

    private func cancelPendingKeyVerification() {
        verifyKeyGeneration &+= 1
        isCheckingKey = false
        keyStatusIsProblem = false
    }

    /// Checks a freshly saved key with one read-only request, so a typo or an empty
    /// account shows up now instead of on the first real command.
    private func verifySavedKey(_ key: String, provider: APIKeyValidator.Provider) {
        verifyKeyGeneration &+= 1
        let generation = verifyKeyGeneration
        isCheckingKey = true
        keyStatusIsProblem = false
        keyStatusNote = "Key saved. Checking it…"
        Task { @MainActor in
            let result = await APIKeyValidator.validate(provider: provider, key: key)
            guard verifyKeyGeneration == generation else { return }
            isCheckingKey = false
            keyStatusIsProblem = result.isProblem
            keyStatusNote = result.note
        }
    }

    private var openRouterSettings: some View {
        VStack(alignment: .leading, spacing: 9) {
            keyRow(
                label: "API key",
                placeholder: "sk-or-v1-…",
                field: .openRouterKey,
                isSaved: appState.hasOpenRouterKey,
                input: $openRouterInput,
                onSave: {
                    let savedKey = openRouterInput.trimmingCharacters(in: .whitespacesAndNewlines)
                    guard !savedKey.isEmpty else { return }
                    let status = KeychainStore.saveWithStatus(savedKey, for: .openRouter)
                    guard status == errSecSuccess else {
                        cancelPendingKeyVerification()
                        keyStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                        return
                    }
                    openRouterInput = ""
                    appState.refreshKeychainStatus()
                    keyStatusNote = "OpenRouter key saved."
                    dismissFocus()
                    verifySavedKey(savedKey, provider: .openRouter)
                },
                onClear: {
                    cancelPendingKeyVerification()
                    let removed = KeychainStore.delete(.openRouter)
                    keyStatusNote = removed ? "OpenRouter key removed." : "Could not remove OpenRouter key."
                    appState.refreshKeychainStatus()
                    dismissFocus()
                }
            )
            if !appState.hasOpenRouterKey, let url = URL(string: "https://openrouter.ai/settings/keys") {
                Link("Get an OpenRouter key", destination: url).font(.caption)
            }
            Divider()
            OpenRouterModelPicker(
                selection: $appState.openRouterModelID,
                imageSelection: $appState.openRouterImageModelID
            )
        }
    }

    private func keyRow(
        label: String,
        placeholder: String,
        field: FocusField,
        isSaved: Bool,
        input: Binding<String>,
        onSave: @escaping () -> Void,
        onClear: @escaping () -> Void
    ) -> some View {
        HStack(spacing: 8) {
            Text(label)
                .font(.subheadline)
                .frame(width: 84, alignment: .leading)

            if isSaved && input.wrappedValue.isEmpty {
                HStack(spacing: 5) {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundStyle(.green)
                    Text("Saved in Keychain")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button("Remove", role: .destructive, action: onClear)
                    .controlSize(.small)
            } else {
                SecureField(placeholder, text: input)
                    .textFieldStyle(.roundedBorder)
                    .autocorrectionDisabled()
                    .focused($focusedField, equals: field)
                    .onSubmit(onSave)
                Button("Save", action: onSave)
                    .controlSize(.small)
                    .disabled(input.wrappedValue.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
    }

    // MARK: - Listening & Privacy

    private var voiceAndPrivacyCard: some View {
        card("Listening & Privacy") {
            wakePhraseRows

            PopoverLiveMicRow()

            voicePackSummaryRow

            voiceReplyRows

            Divider()

            Toggle(isOn: $appState.enablePrivacyShield) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Local Privacy Shield")
                        .font(.subheadline)
                    let redNote = appState.lastRedactionCount > 0 ? " · Redacted \(appState.lastRedactionCount) item(s) last shot" : ""
                    Text("Hides blocked apps & masks keys, cards & passwords locally\(redNote)")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }

            if appState.enablePrivacyShield {
                VStack(alignment: .leading, spacing: 6) {
                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 5) {
                            ForEach(appState.excludedAppNamesList(), id: \.self) { app in
                                HStack(spacing: 3) {
                                    Text(app)
                                        .font(.caption2.weight(.medium))
                                    Button {
                                        appState.removeExcludedApp(app)
                                    } label: {
                                        Image(systemName: "xmark")
                                            .font(.system(size: 8, weight: .bold))
                                            .foregroundStyle(.secondary)
                                    }
                                    .buttonStyle(.plain)
                                    .accessibilityLabel("Stop hiding \(app)")
                                }
                                .padding(.horizontal, 7)
                                .padding(.vertical, 3)
                                .background(Color.primary.opacity(0.07), in: Capsule())
                            }
                        }
                    }

                    HStack(spacing: 6) {
                        TextField("Hide another app (e.g. Banking, WhatsApp)", text: $newBlockedAppInput)
                            .textFieldStyle(.roundedBorder)
                            .font(.caption)
                            .focused($focusedField, equals: .newBlockedApp)
                            .onSubmit(addBlockedApp)
                        Button("Hide", action: addBlockedApp)
                            .controlSize(.small)
                            .disabled(newBlockedAppInput.trimmingCharacters(in: .whitespaces).isEmpty)
                    }
                }
            }
        }
    }

    // MARK: - Wake phrase, voice pack summary, voice reply

    private var wakePhraseBinding: Binding<WakePhraseChoice> {
        Binding(
            get: {
                if showCustomWakeField { return .custom }
                return WakePhraseChoice.from(wakeWord: appState.wakeWord)
            },
            set: { choice in
                switch choice {
                case .preset(let phrase):
                    showCustomWakeField = false
                    appState.wakeWord = phrase
                case .custom:
                    // Keep the current phrase until a custom name is typed, so Benson is never left
                    // with an empty wake word.
                    customWakeWordDraft = WakePhraseChoice.from(wakeWord: appState.wakeWord) == .custom ? appState.wakeWord : ""
                    showCustomWakeField = true
                }
            }
        )
    }

    @ViewBuilder
    private var wakePhraseRows: some View {
        let presets = VoiceLexicon.active.wake.selectablePhrases
        let isCustom = showCustomWakeField || WakePhraseChoice.from(wakeWord: appState.wakeWord) == .custom
        HStack {
            Text("Wake Phrase")
                .font(.subheadline)
            Spacer()
            Picker("Wake Phrase", selection: wakePhraseBinding) {
                ForEach(presets, id: \.self) { preset in
                    Text(WakePhraseChoice.displayName(forPreset: preset)).tag(WakePhraseChoice.preset(preset))
                }
                Text("Custom…").tag(WakePhraseChoice.custom)
            }
            .labelsHidden()
            .frame(width: 150)
            .accessibilityLabel("Wake phrase")
        }
        .help("\"Hey Benson\" is harder to trigger by accident than the name alone.")
        if isCustom {
            HStack {
                Text("Custom name")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer()
                TextField("for example: Athena", text: $customWakeWordDraft)
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 150)
                    .focused($focusedField, equals: .wakeWord)
                    .onChange(of: customWakeWordDraft) { _, draft in
                        let trimmed = draft.trimmingCharacters(in: .whitespacesAndNewlines)
                        if !trimmed.isEmpty {
                            appState.wakeWord = trimmed
                        }
                    }
                    .onAppear {
                        if customWakeWordDraft.isEmpty, WakePhraseChoice.from(wakeWord: appState.wakeWord) == .custom {
                            customWakeWordDraft = appState.wakeWord
                        }
                    }
            }
            Text("Pick a name of two or more syllables that you do not say often.")
                .font(.caption2)
                .foregroundStyle(.secondary)
        }
    }

    /// One line on the main view about speech recognition. The engine pickers live under Advanced.
    @ViewBuilder
    private var voicePackSummaryRow: some View {
        let isLocalHybrid = (appState.sttMode == .earlybird || appState.sttMode == .parakeet)
        if appState.isParakeetDownloading {
            VStack(alignment: .leading, spacing: 3) {
                if let fraction = appState.parakeetDownloadFraction {
                    ProgressView(value: fraction)
                        .controlSize(.small)
                        .accessibilityLabel("Voice pack download")
                } else {
                    ProgressView().controlSize(.mini)
                }
                Text(appState.parakeetStatusNote.isEmpty ? "Downloading the voice pack…" : appState.parakeetStatusNote)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
                Text("Benson already works with the lighter built-in engine and switches over when this finishes.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        } else {
            HStack(spacing: 6) {
                Image(systemName: (isLocalHybrid && !appState.isParakeetInstalled) ? "sparkles" : "checkmark.circle.fill")
                    .font(.caption2)
                    .foregroundStyle((isLocalHybrid && !appState.isParakeetInstalled) ? Color.blue : Color.green)
                    .accessibilityHidden(true)
                Text(voicePackSummaryText)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 4)
                if isLocalHybrid && !appState.isParakeetInstalled {
                    Button("Download") {
                        ParakeetLocalSTT.shared.downloadModel()
                    }
                    .controlSize(.mini)
                    .help("Download the high-accuracy voice pack (~630 MB, one time)")
                }
                Button("Change…") {
                    showAdvanced = true
                    showAdvVoice = true
                }
                .controlSize(.mini)
                .help("Speech engine options are under Advanced, Voice & Audio")
            }
            if !appState.parakeetStatusNote.isEmpty && !appState.isParakeetInstalled {
                Text(appState.parakeetStatusNote)
                    .font(.caption2)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var voicePackSummaryText: String {
        switch appState.sttMode {
        case .earlybird, .parakeet:
            return appState.isParakeetInstalled
                ? "Speech is recognized on this Mac (\(appState.parakeetModelChoice.shortName) voice pack installed)."
                : "Speech is recognized on this Mac with the lighter built-in engine. The voice pack (~630 MB) is more accurate."
        case .appleLocal:
            return "Speech is recognized on this Mac with Apple Speech."
        case .openAI:
            return "Commands are transcribed by OpenAI (short clips only)."
        case .groq:
            return "Commands are transcribed by Groq (short clips only)."
        }
    }

    /// Voices that can speak with their own engine in this build, plus the current choice.
    private var selectableVoiceChoices: [DarianVoiceChoice] {
        var list: [DarianVoiceChoice] = [.off, .system]
        for choice in [DarianVoiceChoice.pico, .nano, .clear] where DarianTTSPlayer.helperURL(for: choice) != nil {
            list.append(choice)
        }
        if !list.contains(appState.voiceReplyChoice) {
            list.append(appState.voiceReplyChoice)
        }
        return list
    }

    @ViewBuilder
    private var voiceReplyRows: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                Text("Voice Reply")
                    .font(.subheadline)
                    .frame(width: 84, alignment: .leading)
                Picker("Voice Reply", selection: $appState.voiceReplyChoice) {
                    ForEach(selectableVoiceChoices) { choice in
                        Text(choice.displayName).tag(choice)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .accessibilityLabel("Voice reply")
                if appState.voiceReplyChoice != .off {
                    Button {
                        DarianTTSPlayer.shared.speak(
                            "Ready whenever you need me.",
                            voice: appState.voiceReplyChoice
                        )
                    } label: {
                        Image(systemName: "speaker.wave.2.fill")
                            .font(.caption)
                    }
                    .controlSize(.small)
                    .help("Preview the \(appState.voiceReplyChoice.displayName) voice")
                    .accessibilityLabel("Preview voice")
                }
            }
            if appState.voiceReplyChoice == .system {
                Text("Uses the macOS system voice. Add an Enhanced or Premium voice in System Settings, Accessibility, Spoken Content for a more natural sound.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            } else if appState.voiceReplyChoice != .off && DarianTTSPlayer.helperURL(for: appState.voiceReplyChoice) == nil {
                Text("The \(appState.voiceReplyChoice.displayName) voice is not bundled in this build, so Benson speaks with the macOS system voice.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    /// Speech engine pickers (moved off the main view: most people never need to change them).
    @ViewBuilder
    private var advVoiceEngineSection: some View {
        // Selectable voice transcription engine (persisted across launches)
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Text("Voice Engine")
                    .font(.subheadline)
                    .frame(width: 84, alignment: .leading)
                Picker("Voice Engine", selection: $appState.sttMode) {
                    Text(appState.isParakeetInstalled ? "Earlybird + Parakeet ($0)" : "Earlybird (Fast, $0)")
                        .tag(STTProviderMode.earlybird)
                    Text("\(appState.parakeetModelChoice.shortName) ($0, Best Offline)")
                        .tag(STTProviderMode.parakeet)
                    Text("Apple Speech ($0, Built-in)")
                        .tag(STTProviderMode.appleLocal)
                    Text("OpenAI Cloud (Accurate)")
                        .tag(STTProviderMode.openAI)
                    Text("Groq Whisper Turbo (Fast Cloud)")
                        .tag(STTProviderMode.groq)
                }
                .labelsHidden()
            }

            if appState.sttMode == .earlybird || appState.sttMode == .parakeet {
                let parakeetName = appState.parakeetModelChoice.shortName
                HStack(spacing: 8) {
                    Text("Parakeet")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .frame(width: 84, alignment: .leading)
                    Picker("Parakeet Model", selection: $appState.parakeetModelChoice) {
                        ForEach(ParakeetModelChoice.allCases) { choice in
                            Text(choice.displayName).tag(choice)
                        }
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                }
                .help("English (v2) is strictly English-only; Multilingual (Ultra) supports 25 languages")

                if appState.isParakeetDownloading {
                    VStack(alignment: .leading, spacing: 3) {
                        if let fraction = appState.parakeetDownloadFraction {
                            ProgressView(value: fraction)
                                .controlSize(.small)
                                .accessibilityLabel("Voice pack download")
                        } else {
                            ProgressView().controlSize(.mini)
                        }
                        Text(appState.parakeetStatusNote.isEmpty
                             ? "Installing \(parakeetName) (~630 MB)…"
                             : appState.parakeetStatusNote)
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                            .lineLimit(2)
                    }
                } else if appState.isParakeetInstalled {
                    HStack(spacing: 6) {
                        Image(systemName: "checkmark.circle.fill")
                            .font(.caption2)
                            .foregroundStyle(.green)
                        Text("\(parakeetName) ready · refines every command on this Mac ($0). Stays loaded for 5 minutes after the session sleeps.")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                        Spacer()
                        Button("Remove", role: .destructive) {
                            ParakeetLocalSTT.shared.removeDownloadedModel()
                        }
                        .controlSize(.mini)
                    }
                } else {
                    HStack(spacing: 6) {
                        Image(systemName: "sparkles")
                            .font(.caption2)
                            .foregroundStyle(.blue)
                        Text("Recommended: add \(parakeetName) (~630 MB, $0) for ~2.5x better accuracy on casual speech")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                        Spacer()
                        Button("Download") {
                            ParakeetLocalSTT.shared.downloadModel()
                        }
                        .controlSize(.mini)
                    }
                    if !appState.parakeetStatusNote.isEmpty {
                        Text(appState.parakeetStatusNote)
                            .font(.caption2)
                            .foregroundStyle(.orange)
                    }
                }
                if !appState.isEarlybirdAvailable {
                    Text("Earlybird weights missing · using Apple Speech for live trigger")
                        .font(.caption2)
                        .foregroundStyle(.orange)
                }
            } else if appState.sttMode == .openAI {
                if !appState.hasOpenAIKey {
                    Text("Add an OpenAI API key above (reuses the same key for gpt-4o-mini-transcribe).")
                        .font(.caption2)
                        .foregroundStyle(.orange)
                } else {
                    Text("Uses gpt-4o-mini-transcribe (~$0.003/min). Only short command clips are sent.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            } else if appState.sttMode == .groq {
                keyRow(
                    label: "Groq Key",
                    placeholder: "gsk_... (whisper-large-v3-turbo)",
                    field: .groqKey,
                    isSaved: appState.hasGroqKey,
                    input: $groqKeyInput,
                    onSave: {
                        let status = KeychainStore.saveWithStatus(groqKeyInput, for: .groq)
                        if status == errSecSuccess {
                            groqKeyInput = ""
                            appState.refreshKeychainStatus()
                            groqStatusNote = ""
                            dismissFocus()
                        } else {
                            groqStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                        }
                    },
                    onClear: {
                        KeychainStore.delete(.groq)
                        appState.refreshKeychainStatus()
                        groqStatusNote = ""
                        dismissFocus()
                    }
                )
                if !groqStatusNote.isEmpty {
                    Text(groqStatusNote)
                        .font(.caption2)
                        .foregroundStyle(.orange)
                } else {
                    Text("Uses Groq whisper-large-v3-turbo (~150-300 ms, ~$0.04/hr). Only short command clips are sent.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            } else {
                Text("Uses built-in on-device Apple Speech Recognition (requires Speech permission).")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
    }

    // MARK: - Permissions & Quick Test

    @ViewBuilder
    private var commandShortcutWarning: some View {
        if let warning = appState.commandShortcut.warning {
            Text(warning)
                .font(.caption)
                .foregroundStyle(.orange)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func permissionsAndTestCard(prominentDemo: Bool) -> some View {
        card("Permissions & Quick Command") {
            HStack(spacing: 6) {
                permButton("Mic", ok: appState.permissions.microphone) {
                    let status = AVCaptureDevice.authorizationStatus(for: .audio)
                    if status == .denied || status == .restricted {
                        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone") {
                            NSWorkspace.shared.open(url)
                        }
                        refreshPermissions()
                    } else {
                        Task { _ = await WakeAndSTTManager.shared.requestPermissions() }
                    }
                }
                if !appState.isEarlybirdAvailable || !appState.sttMode.usesEarlybirdTriggerWhenAvailable {
                    permButton("Speech", ok: appState.permissions.speechRecognition) {
                        let status = SFSpeechRecognizer.authorizationStatus()
                        if status == .denied || status == .restricted {
                            if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_SpeechRecognition") {
                                NSWorkspace.shared.open(url)
                            }
                            refreshPermissions()
                        } else {
                            Task { _ = await WakeAndSTTManager.shared.requestSpeechPermission() }
                        }
                    }
                }
                permButton("Accessibility", ok: appState.permissions.accessibility) {
                    _ = AccessibilityEngine.shared.isTrusted(prompt: true)
                    if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
                        NSWorkspace.shared.open(url)
                    }
                    refreshPermissions()
                }
                permButton("Screen", ok: appState.permissions.screenRecording) {
                    _ = ScreenVisionEngine.shared.requestScreenRecordingPermission()
                    if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture") {
                        NSWorkspace.shared.open(url)
                    }
                    refreshPermissions()
                }
                if !appState.permissions.inputMonitoring {
                    permButton("Shortcuts", ok: false) {
                        InputInjector.requestInputMonitoringAccess()
                        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent") {
                            NSWorkspace.shared.open(url)
                        }
                        InputInjector.shared.startHardwareMonitor()
                        refreshPermissions()
                    }
                }
            }
            if !appState.permissions.inputMonitoring {
                Text("Esc twice and push-to-talk need Input Monitoring (or Accessibility). You can still use the Stop button.")
                    .font(.caption2)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }

            commandShortcutWarning
            HStack(spacing: 8) {
                TextField(appState.commandShortcut.placeholder, text: $manualCommand)
                    .textFieldStyle(.roundedBorder)
                    .focused($focusedField, equals: .manualCommand)
                    .onSubmit(runManual)
                Button("Run", action: runManual)
                    .controlSize(.small)
                if appState.phase == .acting || appState.phase == .thinking {
                    Button("Stop", role: .destructive) {
                        JarvisOrchestrator.shared.emergencyStop()
                    }
                    .controlSize(.small)
                }
            }

            HStack(spacing: 8) {
                Text((appState.commandShortcut.name.map { "\($0): Notch bar · " } ?? "") + "\(appState.abortHotkey.displayName): halt")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                Spacer()
                tryDemoButton(prominent: prominentDemo)
            }
        }
    }

    @ViewBuilder
    private func tryDemoButton(prominent: Bool) -> some View {
        let disabled = appState.phase != .sleeping || appState.pendingConfirmation != nil
        if prominent {
            Button {
                PopoverMetricsState.shared.onRequestCloseSettingsPopover?()
                appState.playOfflineDemoTour()
            } label: {
                Label("Try Demo", systemImage: "play.circle")
                    .font(.caption2.weight(.medium))
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.mini)
            .disabled(disabled)
            .help("Preview Benson's orb, hand-drawn overlay, and reply card offline (no API key or permissions needed)")
        } else {
            Button {
                PopoverMetricsState.shared.onRequestCloseSettingsPopover?()
                appState.playOfflineDemoTour()
            } label: {
                Label("Try Demo", systemImage: "play.circle")
                    .font(.caption2.weight(.medium))
            }
            .buttonStyle(.bordered)
            .controlSize(.mini)
            .disabled(disabled)
            .help("Preview Benson's orb, hand-drawn overlay, and reply card offline (no API key or permissions needed)")
        }
    }

    // MARK: - Collapsible Advanced

    private var advancedDisclosure: some View {
        DisclosureGroup("Advanced & Activity Log", isExpanded: $showAdvanced) {
            VStack(alignment: .leading, spacing: 8) {
                advGroupCard("Model & Speed", isExpanded: $showAdvModel) {
                    advModelGroup
                }
                advGroupCard("Voice & Audio", isExpanded: $showAdvVoice) {
                    advVoiceGroup
                }
                advGroupCard("Automation & Privacy", isExpanded: $showAdvAutomation) {
                    advAutomationGroup
                }
                advGroupCard("System & Data", isExpanded: $showAdvSystem) {
                    advSystemGroup
                }

                HStack {
                    Text("Browser: \(SystemToolsEngine.defaultBrowserName()) · Msgs: \(appState.sessionTurnCount)")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Spacer()
                    if hasMonthlyUsageStats {
                        Button("Reset 30d") { appState.resetMonthlyUsage() }
                            .controlSize(.mini)
                    }
                    if !appState.recentLog.isEmpty {
                        Button("Clear Log") { appState.clearLogs() }
                            .controlSize(.mini)
                            .help("Clear the activity log (in memory and on disk)")
                    }
                    if let onRerunSetup {
                        Button("Setup", action: onRerunSetup)
                            .controlSize(.mini)
                            .help("Re-run the first-run setup & voice pack window")
                    }
                    Button("Refresh") { refreshPermissions() }
                        .controlSize(.mini)
                        .help("Refresh macOS permissions and RAM usage")
                }
                .padding(.top, 2)

                if !appState.recentLog.isEmpty {
                    Text(appState.recentLog.suffix(8).joined(separator: "\n"))
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(8)
                        .background(Color.black.opacity(0.08), in: RoundedRectangle(cornerRadius: 8))
                }
            }
            .padding(.top, 8)
            .font(.subheadline)
        }
        .font(.subheadline.weight(.medium))
    }

    private func advGroupCard<Content: View>(
        _ title: String,
        isExpanded: Binding<Bool>,
        @ViewBuilder content: () -> Content
    ) -> some View {
        let inner = content()
        return DisclosureGroup(title, isExpanded: isExpanded) {
            VStack(alignment: .leading, spacing: 10) {
                inner
            }
            .padding(.top, 8)
            .font(.subheadline)
        }
        .font(.subheadline.weight(.medium))
        .padding(.horizontal, 10)
        .padding(.vertical, 8)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.primary.opacity(0.035), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .stroke(Color.primary.opacity(0.06), lineWidth: 0.75)
        )
    }

    @ViewBuilder
    private var advModelGroup: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                Text("Exact Effort")
                    .frame(width: 84, alignment: .leading)
                Picker("Exact Effort", selection: $appState.reasoningEffort) {
                    ForEach(ReasoningEffortLevel.allCases) { level in
                        Text(level.shortLabel).tag(level)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .accessibilityLabel("Exact effort level")
            }
            Text(effortNote)
                .font(.caption2)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        Divider()
        advCustomEndpointSection
        Divider()
        advHelperKeysSection
        Divider()

        Toggle(isOn: $appState.autoEffortBump) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Auto-Boost Effort When Stuck")
                Text("Temporarily bumps reasoning to Medium if a step stalls")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        Toggle(isOn: $appState.useDeepEscalation) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Deep Model Escalation")
                Text("Escalate hard/stuck turns to Sonnet 5.5 / Sol (otherwise stays fast-only).")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        Toggle(isOn: $appState.useSpeculativeTriageOverlap) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Speculative Open-Mic Overlap")
                Text("Starts buffered LLM stream alongside open-mic triage (~120-170 ms faster).")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        if appState.providerChoice == .openAI {
            Toggle(isOn: $appState.useOpenAIFastMode) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("OpenAI Fast Mode")
                    Text("Uses service_tier: fast on OpenAI (~2x token cost).")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }

            Toggle(isOn: $appState.useOpenAIWebSocket) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("OpenAI WebSocket Mode (Beta)")
                    Text("Persistent connection with store: false (auto-falls back to REST).")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    @ViewBuilder
    private var advCustomEndpointSection: some View {
        // Optional Local / Custom Model Endpoint (Vercel AI Gateway / Ollama / LM Studio / MLX / vLLM / oMLX)
        Toggle("Use Local / Custom Endpoint (Experimental)", isOn: Binding(
            get: { appState.providerChoice == .custom },
            set: { enabled in
                cancelPendingKeyVerification()
                keyStatusNote = ""
                appState.providerChoice = enabled ? .custom : .anthropic
            }
        ))
        if appState.providerChoice == .custom {
            VStack(alignment: .leading, spacing: 8) {
                if let warning = customEndpointWarning {
                    Text(warning)
                        .font(.caption2)
                        .foregroundStyle(.orange)
                }
                HStack(spacing: 5) {
                    presetChip("Ollama", url: "http://localhost:11434/v1", model: "qwen3.5:9b")
                    presetChip("LM Studio", url: "http://localhost:1234/v1", model: "local-model")
                    presetChip("MLX", url: "http://localhost:8080/v1", model: "mlx-community/Qwen3.5-4B-4bit")
                    presetChip("oMLX", url: "http://127.0.0.1:8000/v1", model: "")
                        .help("oMLX (github.com/jundot/omlx) · run `omlx serve`, then Detect Models. If you started it with --api-key, paste that key below.")
                    Spacer()
                    Button {
                        detectEndpointModels()
                    } label: {
                        if isDetectingModels {
                            ProgressView().controlSize(.mini)
                        } else {
                            // Named for what it will do: with no server set it looks for Ollama.
                            Text(CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: appState.customBaseURL).isFallback
                                 ? "Detect Ollama" : "Detect Models")
                                .font(.caption2.weight(.medium))
                        }
                    }
                    .help("Lists the models served at the Base URL above. With no URL, or the default OpenRouter URL, it looks for Ollama on localhost:11434 instead. Your saved key only goes to the Base URL you set.")
                    .controlSize(.mini)
                    .disabled(isDetectingModels)
                }
                HStack(spacing: 5) {
                    presetChip("vLLM", url: "http://localhost:8000/v1", model: "Qwen/Qwen3.8-27B")
                        .help("Local or SSH-tunneled vLLM / SGLang server (e.g. Qwen/Qwen3.8-27B or Hcompany/Holo3.1-35B-A3B)")
                    presetChip(
                        "Vercel DeepSeek 1k/s",
                        url: "https://ai-gateway.vercel.sh/v1",
                        model: "deepseek/deepseek-v4.1-flash-1017-ultrafast"
                    )
                    .help("Vercel AI Gateway · deepseek-v4.1-flash-1017-ultrafast (~1,000 tok/s, requires Vercel AI Gateway API key)")
                    Spacer()
                }
                if !detectedModels.isEmpty {
                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 5) {
                            ForEach(detectedModels, id: \.self) { model in
                                Button(model) {
                                    if !detectedModelsBaseURL.isEmpty {
                                        appState.customBaseURL = detectedModelsBaseURL
                                    }
                                    appState.customModelID = model
                                    endpointStatusNote = "Selected model: \(model)"
                                }
                                .help("Benson sends screenshots, so pick a vision model (for example Qwen-VL, GLM-4V or Pixtral).")
                                .font(.caption2.weight(.medium))
                                .buttonStyle(.bordered)
                                .controlSize(.mini)
                            }
                        }
                    }
                } else if !endpointStatusNote.isEmpty {
                    Text(endpointStatusNote)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
                HStack(spacing: 8) {
                    Text("Base URL")
                        .frame(width: 84, alignment: .leading)
                    TextField("http://localhost:11434/v1", text: $appState.customBaseURL)
                        .textFieldStyle(.roundedBorder)
                        .focused($focusedField, equals: .customBaseURL)
                }
                HStack(spacing: 8) {
                    Text("Model ID")
                        .frame(width: 84, alignment: .leading)
                    TextField("qwen3.5:9b", text: $appState.customModelID)
                        .textFieldStyle(.roundedBorder)
                        .focused($focusedField, equals: .customModelID)
                }
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 8) {
                        Text("Coords")
                            .frame(width: 84, alignment: .leading)
                        Picker("Coords", selection: $appState.customCoordinateSpace) {
                            ForEach(ModelCoordinateSpace.allCases) { space in
                                Text(space.shortLabel).tag(space)
                            }
                        }
                        .pickerStyle(.segmented)
                        .labelsHidden()
                    }
                    .help("Click coordinate scale for custom models. Auto picks 0-1000 for Gemini, Qwen3+, Holo, and GUI-Owl; 0-1 for Moondream; exact pixels otherwise.")
                    if appState.customCoordinateSpace == .auto {
                        let resolved = appState.customCoordinateSpace.resolved(
                            modelID: appState.customModelID,
                            baseURL: appState.customBaseURL
                        )
                        Text("Auto currently using: \(resolved.shortLabel)")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                }
                keyRow(
                    label: "API Key",
                    placeholder: "Required for cloud; optional for localhost",
                    field: .customKey,
                    isSaved: appState.hasCustomKey,
                    input: $customKeyInput,
                    onSave: {
                        let savedKey = customKeyInput.trimmingCharacters(in: .whitespacesAndNewlines)
                        let status = KeychainStore.saveWithStatus(savedKey, for: .custom)
                        if status == errSecSuccess {
                            customKeyInput = ""
                            appState.refreshKeychainStatus()
                            keyStatusNote = "Custom key saved."
                            dismissFocus()
                            if !savedKey.isEmpty,
                               !appState.customBaseURL.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                                verifySavedKey(savedKey, provider: .custom(baseURL: appState.customBaseURL))
                            } else {
                                cancelPendingKeyVerification()
                            }
                        } else {
                            cancelPendingKeyVerification()
                            keyStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                        }
                    },
                    onClear: {
                        cancelPendingKeyVerification()
                        KeychainStore.delete(.custom)
                        appState.refreshKeychainStatus()
                        keyStatusNote = "Custom key removed."
                        dismissFocus()
                    }
                )
                if appState.hasCustomKey, customEndpointIsLocalHTTP {
                    Text("The saved key is sent to this local server. Remove it if the server does not need one.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
    }

    private var advHelperKeysSection: some View {
        // Optional Speed & Accuracy Helpers
        VStack(alignment: .leading, spacing: 8) {
            Text("Optional Speed & Accuracy Helpers")
                .font(.caption.weight(.semibold))
                .foregroundStyle(.secondary)

            VStack(alignment: .leading, spacing: 4) {
                keyRow(
                    label: "Gemini Dec 2",
                    placeholder: "Optional Google AI Studio key",
                    field: .geminiDecisionKey,
                    isSaved: appState.hasGeminiDecisionKey,
                    input: $geminiDecisionKeyInput,
                    onSave: {
                        cancelPendingKeyVerification()
                        let status = KeychainStore.saveWithStatus(geminiDecisionKeyInput, for: .geminiDecision)
                        if status == errSecSuccess {
                            geminiDecisionKeyInput = ""
                            appState.refreshKeychainStatus()
                            keyStatusNote = "Gemini Decision 2 key saved."
                            dismissFocus()
                        } else {
                            keyStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                        }
                    },
                    onClear: {
                        cancelPendingKeyVerification()
                        KeychainStore.delete(.geminiDecision)
                        appState.refreshKeychainStatus()
                        keyStatusNote = "Gemini Decision 2 key removed."
                        dismissFocus()
                    }
                )
                let geminiNote = appState.hasGeminiDecisionKey
                    ? "Active · ~140 ms side-talk filter, faster button picking & injection guard" + (appState.geminiDecisionCallsCount > 0 ? " (\(appState.geminiDecisionCallsCount) calls)" : "")
                    : "Optional · filters background chatter, picks buttons faster & checks for prompt injection"
                Text(geminiNote)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }

            VStack(alignment: .leading, spacing: 4) {
                keyRow(
                    label: "Jev Turbo",
                    placeholder: "Optional TypeSafe Jev key",
                    field: .jevKey,
                    isSaved: appState.hasJevKey,
                    input: $jevKeyInput,
                    onSave: {
                        cancelPendingKeyVerification()
                        let status = KeychainStore.saveWithStatus(jevKeyInput, for: .jev)
                        if status == errSecSuccess {
                            jevKeyInput = ""
                            appState.refreshKeychainStatus()
                            keyStatusNote = "Jev Turbo key saved."
                            dismissFocus()
                        } else {
                            keyStatusNote = "Could not save key: \(KeychainStore.describeError(status))"
                        }
                    },
                    onClear: {
                        cancelPendingKeyVerification()
                        KeychainStore.delete(.jev)
                        appState.refreshKeychainStatus()
                        keyStatusNote = "Jev Turbo key removed."
                        dismissFocus()
                    }
                )
                let jevNote = appState.hasJevKey
                    ? "Active · ~90 ms icon finder, side-talk filter & injection guard" + (appState.jevCallsCount > 0 ? " (\(appState.jevCallsCount) calls)" : "")
                    : "Optional · finds unlabeled icons faster, filters side-talk & checks for prompt injection"
                Text(jevNote)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
    }

    @ViewBuilder
    private var advVoiceGroup: some View {
        advVoiceEngineSection

        Divider()

        Toggle("Subtle Sound Chimes", isOn: $appState.enableChimes)

        Toggle(isOn: $appState.enableTTSBargeIn) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Interrupt While Speaking (Beta)")
                Text(bargeInSubtitle)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .disabled(appState.voiceReplyChoice == .off)

        advMicrophoneSection

        Toggle(isOn: $appState.useLocalAddresseeFilter) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Ignore Side Conversation")
                Text("Follow-ups that read as talk with someone else are dropped on this Mac. No cloud key needed.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }

        Toggle(isOn: $appState.requireWakeWordDuringMedia) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Wake Word While Media Plays")
                Text("While another app plays through the speakers, follow-ups need the wake word. This detects playback, not loudness.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }

        Toggle(isOn: $appState.pauseListeningWhenLocked) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Pause When Locked or Asleep")
                Text("Stops listening while the Mac is locked or the display is asleep")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        Divider()

        HStack(spacing: 8) {
            Toggle(isOn: $appState.useSileroVAD) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Smart Speech Detection (Recommended)")
                    Text(sileroVADSubtitle)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
            if appState.useSileroVAD && !appState.isSileroVADInstalled {
                if appState.isSileroVADDownloading {
                    ProgressView().controlSize(.mini)
                } else {
                    Button("Download (~2 MB)") {
                        SileroVADController.shared.downloadAndLoad()
                    }
                    .controlSize(.mini)
                }
            }
        }

        HStack(spacing: 8) {
            Toggle(isOn: $appState.useSmartTurn) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Smart Turn Detection (Beta)")
                    Text(smartTurnSubtitle)
                        .font(.caption2)
                        .foregroundStyle(appState.smartTurnStatusNote.hasPrefix("Download failed") ? Color.orange : Color.secondary)
                }
            }
            if !appState.isSmartTurnInstalled {
                if appState.isSmartTurnDownloading {
                    ProgressView().controlSize(.mini)
                } else {
                    Button("Download (~16 MB)") {
                        SmartTurnController.shared.downloadAndLoad()
                    }
                    .controlSize(.mini)
                }
            }
        }

        speakerVerifierRow
        speechEnhancerRow

        Divider()

        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 8) {
                Text("Push-to-Talk")
                    .frame(width: 84, alignment: .leading)
                Picker("Push-to-Talk", selection: $appState.pushToTalkTrigger) {
                    ForEach(PushToTalkTrigger.allCases) { trigger in
                        Text(trigger.displayName).tag(trigger)
                    }
                }
                .labelsHidden()
            }
            if appState.pushToTalkTrigger != .off {
                HStack(spacing: 8) {
                    Text("PTT Mode")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .frame(width: 84, alignment: .leading)
                    Picker("PTT Mode", selection: $appState.pushToTalkMode) {
                        ForEach(PushToTalkMode.allCases) { mode in
                            Text(mode.displayName).tag(mode)
                        }
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                }
            }
        }

        // C9: Opt-In On-Device System Audio Ear (default OFF, RAM-only, strictly on-demand!)
        VStack(alignment: .leading, spacing: 6) {
            Toggle(isOn: $appState.enableSystemAudioEar) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Remember Recent Mac Audio")
                    Text("Optional · private RAM-only buffer (cleared on sleep; only transcribed when asked)")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
            if appState.enableSystemAudioEar {
                HStack(spacing: 8) {
                    Text("Buffer")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .frame(width: 52, alignment: .leading)
                    Picker("Buffer Duration", selection: $appState.systemAudioBufferSeconds) {
                        Text("30s").tag(30)
                        Text("60s").tag(60)
                        Text("90s").tag(90)
                        Text("120s").tag(120)
                        Text("180s").tag(180)
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                }
            }
        }
    }

    /// What the barge-in toggle really does: only "stop" or the wake word interrupt, not any speech.
    private var bargeInSubtitle: String {
        if appState.voiceReplyChoice == .off {
            return "Turn on a voice reply first."
        }
        if DarianTTSPlayer.resolvedEngine(for: appState.voiceReplyChoice) == .systemVoice {
            return "Not available with the system voice, which mutes the mic while it speaks."
        }
        return "Say \"stop\" or the wake phrase to cut Benson off mid-reply. Keeps the mic open with echo cancellation; other speech does not interrupt."
    }

    @ViewBuilder
    private var advMicrophoneSection: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 8) {
                Text("Microphone")
                    .frame(width: 84, alignment: .leading)
                Picker("Microphone", selection: $appState.preferredInputDeviceUID) {
                    Text("System Default").tag("")
                    ForEach(inputDevices) { device in
                        Text(device.name).tag(device.uid)
                    }
                    // A saved device that is unplugged stays selectable so the choice is not lost.
                    if !appState.preferredInputDeviceUID.isEmpty,
                       !inputDevices.contains(where: { $0.uid == appState.preferredInputDeviceUID }) {
                        Text("Saved device (not connected)").tag(appState.preferredInputDeviceUID)
                    }
                }
                .labelsHidden()
                .accessibilityLabel("Microphone")
                Button {
                    inputDevices = AudioInputDevices.availableInputs()
                } label: {
                    Image(systemName: "arrow.clockwise")
                        .font(.caption)
                }
                .controlSize(.small)
                .help("Refresh the list of microphones")
                .accessibilityLabel("Refresh microphones")
            }
            Toggle(isOn: $appState.preferBuiltInMicWithBluetooth) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Use Built-in Mic with Bluetooth Headphones")
                    Text("Keeps AirPods in high-quality playback instead of call mode while Benson listens. Leave off if you use Benson away from the Mac or with the lid closed.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
    }

    @ViewBuilder
    private var advAutomationGroup: some View {
        Toggle(isOn: $appState.backgroundModeEnabled) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Background Mode")
                    .font(.subheadline)
                Text("Prefer background AX/scripts & restore your mouse cursor after clicks")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        Toggle(isOn: $appState.preferActiveWindowCrop) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Crop Screenshots to Active Window")
                Text("Faster & ~40% cheaper vision tokens (off = full display context)")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        Stepper(
            "Keep last \(appState.screenshotHistoryTurns) screenshot\(appState.screenshotHistoryTurns == 1 ? "" : "s") in context",
            value: $appState.screenshotHistoryTurns,
            in: 1...10
        )

        Toggle(isOn: $appState.enableShellAndAppleScript) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Instant App & Tab Shortcuts")
                Text("Switches and reuses browser tabs fast")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        HStack(alignment: .center, spacing: 8) {
            Toggle(isOn: $appState.enableBrowserCDP) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Background Browser Control (CDP)")
                    Text("Optional · reads pages and opens links through the debug port of Brave, Chrome or Arc. Clicks and typing still use the front window")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
            if appState.enableBrowserCDP {
                TextField("9222", value: $appState.cdpPort, format: .number)
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 60)
                    .focused($focusedField, equals: .cdpPort)
                    .help("Local debugging port (default 9222)")
            }
        }

        Toggle(isOn: $appState.requireVoiceConfirmation) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Confirm Before Risky Actions")
                Text("Asks you to click Confirm (or say \"confirm\") before deleting, sending, or running commands. Requests that follow web or message content always ask.")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }

        AgentCoreSettingsRows(appState: appState)

        // C17a: Stealth on Screen Share
        Toggle(isOn: $appState.stealthOnScreenShare) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Stealth on Screen Share")
                Text("Hide Benson orb, status pill & HUD drawings during Zoom/Meet/Discord shares")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
        }
    }

    @ViewBuilder
    private var advSystemGroup: some View {
        Toggle(isOn: Binding(
            get: { launchAtLogin },
            set: { enabled in
                do {
                    if enabled {
                        try SMAppService.mainApp.register()
                    } else {
                        try SMAppService.mainApp.unregister()
                    }
                    launchAtLogin = (SMAppService.mainApp.status == .enabled)
                    launchAtLoginNote = ""
                } catch {
                    launchAtLogin = (SMAppService.mainApp.status == .enabled)
                    launchAtLoginNote = "Requires running Benson.app (approve in System Settings -> Login Items)"
                }
            }
        )) {
            VStack(alignment: .leading, spacing: 1) {
                Text("Launch at Login")
                Text(launchAtLoginNote.isEmpty ? "Start Benson automatically when you sign in to macOS" : launchAtLoginNote)
                    .font(.caption2)
                    .foregroundStyle(launchAtLoginNote.isEmpty ? Color.secondary : Color.orange)
            }
        }

        // C17b: Configurable Hotkeys
        HStack(spacing: 8) {
            Text("Notch Bar")
                .frame(width: 84, alignment: .leading)
            Picker("Notch Bar Hotkey", selection: $appState.notchBarHotkey) {
                ForEach(NotchBarHotkey.allCases) { hk in
                    Text(hk.displayName).tag(hk)
                }
            }
            .labelsHidden()
        }
        commandShortcutWarning
        AlwaysShowTypeBarToggleRow(hotkeyName: appState.commandShortcut.name)
        HStack(spacing: 8) {
            Text("Abort Key")
                .frame(width: 84, alignment: .leading)
            Picker("Abort Hotkey", selection: $appState.abortHotkey) {
                ForEach(AbortHotkey.allCases) { hk in
                    Text(hk.displayName).tag(hk)
                }
            }
            .labelsHidden()
        }
        HStack(spacing: 8) {
            Text("Status Pill")
                .frame(width: 84, alignment: .leading)
            Picker("Status Pill Position", selection: $appState.statusPillPlacement) {
                ForEach(StatusPillPlacement.allCases) { placement in
                    Text(placement.displayName).tag(placement)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .accessibilityLabel("Status pill position")
        }
        .help("You can also drag the pill to the left, center or right of the top edge")

        Divider()

        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text("Diagnostics")
                    .font(.subheadline)
                Text(appState.lastTurnTimingSummary.isEmpty
                     ? "Stage timings, model versions, settings and recent log. No keys, and what was said is reduced to word counts."
                     : "Last command: \(appState.lastTurnTimingSummary)")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            Button(diagnosticsCopiedNote ? "Copied!" : "Copy Diagnostics") {
                DiagnosticsReport.copyToClipboard(from: appState)
                diagnosticsCopiedNote = true
                Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 1_800_000_000)
                    diagnosticsCopiedNote = false
                }
            }
            .controlSize(.small)
            .help("Copies a report you can paste into a GitHub issue")
        }

        Divider()

        // C17c: Opt-In Local Personal Memory (`memory.md`)
        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text("Personal Memory (memory.md)")
                    .font(.subheadline)
                Text(memoryClearedNote ? "Memory cleared." : "Say \"Benson, remember that…\" · 0 tokens when empty")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button("Open") {
                JarvisMemoryStore.shared.openInDefaultEditor()
            }
            .controlSize(.small)
            Button("Clear", role: .destructive) {
                JarvisMemoryStore.shared.clear()
                memoryClearedNote = true
                Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 2_000_000_000)
                    memoryClearedNote = false
                }
            }
            .controlSize(.small)
        }

        // Opt-In Local Voice Shortcuts (`shortcuts.md`)
        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text("Voice Shortcuts (shortcuts.md)")
                    .font(.subheadline)
                Text(shortcutsClearedNote ? "Shortcuts cleared." : "Say \"when I say <phrase>, <action>\" · 0 I/O when empty")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button("Open") {
                JarvisShortcutStore.shared.openInDefaultEditor()
            }
            .controlSize(.small)
            Button("Clear", role: .destructive) {
                JarvisShortcutStore.shared.clear()
                shortcutsClearedNote = true
                Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 2_000_000_000)
                    shortcutsClearedNote = false
                }
            }
            .controlSize(.small)
        }

        Divider()

        HStack {
            VStack(alignment: .leading, spacing: 1) {
                Text("MCP Server (`Benson --mcp`)")
                    .font(.subheadline)
                Text("Drive Benson safely from Claude Code, Cursor, or Codex")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button(mcpCopiedNote ? "Copied!" : "Copy Config") {
                _ = SystemToolsEngine.shared.setClipboard(JarvisMCPServer.mcpConfigSnippet())
                mcpCopiedNote = true
                Task { @MainActor in
                    try? await Task.sleep(nanoseconds: 1_800_000_000)
                    mcpCopiedNote = false
                }
            }
            .controlSize(.small)
        }
    }

    // MARK: - Helpers

    private func card<Content: View>(_ title: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 9) {
            Text(title)
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(.secondary)
            content()
        }
        .padding(11)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.primary.opacity(0.04), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }

    private func permButton(_ title: String, ok: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 4) {
                Image(systemName: ok ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                    .foregroundStyle(ok ? .green : .orange)
                Text(title)
                    .font(.caption.weight(.medium))
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5)
            .background(Color.primary.opacity(0.06), in: Capsule())
        }
        .buttonStyle(.plain)
        .help(ok ? "\(title) granted" : "Click to grant \(title)")
        .accessibilityLabel(ok ? "\(title) permission granted" : "Grant \(title) permission")
    }

    private var sileroVADSubtitle: String {
        if !appState.useSileroVAD {
            return "Off · using basic local volume detection"
        }
        if appState.isSileroVADLoaded {
            return "Silero VAD active · ignores keyboard clicks & background noise"
        }
        if appState.isSileroVADInstalled {
            return "Silero VAD installed · activates automatically when listening"
        }
        return "Silero VAD not downloaded yet · using basic fallback"
    }

    private var smartTurnSubtitle: String {
        if !appState.smartTurnStatusNote.isEmpty {
            return appState.smartTurnStatusNote
        }
        if !appState.useSmartTurn {
            return "Off · optional ~16 MB model that hears when you finished a thought"
        }
        if appState.isSmartTurnLoaded {
            return "Smart Turn v3.2 active · waits longer mid-thought, replies faster when done"
        }
        if appState.isSmartTurnInstalled {
            return "Smart Turn v3.2 installed · activates automatically when listening"
        }
        return "Not downloaded yet · click Download (~16 MB) to enable (using timers for now)"
    }

    private var speakerVerifierRow: some View {
        let speakerSupported = SpeakerVerifierController.isSupportedOnThisOS
        return HStack(spacing: 8) {
            Toggle(isOn: $appState.useSpeakerVerification) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Voice ID (Speaker Verification, Beta)")
                    Text(speakerVerifierSubtitle)
                        .font(.caption2)
                        .foregroundStyle(speakerStatusIsWarning ? Color.orange : Color.secondary)
                }
            }
            .disabled(!speakerSupported)
            if speakerSupported {
                speakerVerifierActionControl
            }
        }
    }

    @ViewBuilder
    private var speakerVerifierActionControl: some View {
        if !appState.isSpeakerModelInstalled {
            if appState.isSpeakerDownloading {
                ProgressView().controlSize(.mini)
            } else {
                Button("Download (~8 MB)") {
                    downloadSpeakerModel()
                }
                .controlSize(.mini)
            }
        } else if !appState.isSpeakerEnrolled {
            if appState.isSpeakerEnrollingPhrase {
                ProgressView().controlSize(.mini)
            } else {
                Button("Record phrase (\(appState.speakerEnrollProgress)/\(SpeakerVerifierController.requiredEnrollmentPhrases))") {
                    recordSpeakerEnrollmentPhrase()
                }
                .controlSize(.mini)
            }
        } else {
            Button("Clear", role: .destructive) {
                SpeakerVerifierController.shared.clearProfile()
                appState.isSpeakerEnrolled = false
                appState.speakerEnrollProgress = 0
                appState.speakerStatusNote = ""
            }
            .controlSize(.mini)
        }
    }

    private func downloadSpeakerModel() {
        Task { @MainActor in
            appState.isSpeakerDownloading = true
            let ok = await SpeakerVerifierController.shared.downloadModelIfNeeded { msg in
                appState.speakerStatusNote = msg
            }
            let verifier = SpeakerVerifierController.shared
            appState.isSpeakerDownloading = verifier.isDownloading
            appState.isSpeakerModelInstalled = verifier.isModelInstalled
            appState.isSpeakerEnrolled = verifier.isEnrolled
            if ok && verifier.statusNote.isEmpty {
                appState.speakerStatusNote = ""
            }
        }
    }

    private func recordSpeakerEnrollmentPhrase() {
        Task { @MainActor in
            guard WakeAndSTTManager.shared.isRunning else {
                appState.speakerStatusNote = "Enable wake listening and Microphone access to record."
                return
            }
            let previousCount = appState.speakerEnrollProgress
            appState.isSpeakerEnrollingPhrase = true
            appState.speakerStatusNote = ""
            let result = await WakeAndSTTManager.shared.captureSpeakerEnrollmentSample()
            appState.isSpeakerEnrollingPhrase = false
            appState.speakerEnrollProgress = result.enrolledCount
            appState.isSpeakerEnrolled = SpeakerVerifierController.shared.isEnrolled || result.completed
            if result.completed {
                appState.speakerStatusNote = ""
            } else if result.enrolledCount == previousCount {
                appState.speakerStatusNote = "Could not capture phrase · speak clearly and try again."
            }
        }
    }

    private var speechEnhancerRow: some View {
        let enhancerSupported = SystemAudioLoopback.isSupported
        return HStack(spacing: 8) {
            Toggle(isOn: $appState.useSpeechEnhancement) {
                VStack(alignment: .leading, spacing: 1) {
                    Text("Speaker Echo Cancellation (LocalVQE, Beta)")
                    Text(speechEnhancerSubtitle)
                        .font(.caption2)
                        .foregroundStyle(enhancerStatusIsWarning ? Color.orange : Color.secondary)
                }
            }
            .disabled(!enhancerSupported)
            if enhancerSupported && !appState.isEnhancerModelInstalled {
                if appState.isEnhancerDownloading {
                    ProgressView().controlSize(.mini)
                } else {
                    Button("Download (~19 MB)") {
                        downloadEnhancerModel()
                    }
                    .controlSize(.mini)
                }
            }
        }
    }

    private func downloadEnhancerModel() {
        Task { @MainActor in
            appState.isEnhancerDownloading = true
            let ok = await SpeechEnhancerController.shared.downloadModelIfNeeded { msg in
                appState.enhancerStatusNote = msg
            }
            let enhancer = SpeechEnhancerController.shared
            appState.isEnhancerDownloading = enhancer.isDownloading
            appState.isEnhancerModelInstalled = enhancer.isModelInstalled
            if ok && enhancer.statusNote.isEmpty {
                appState.enhancerStatusNote = ""
            }
        }
    }

    private var speakerStatusIsWarning: Bool {
        let note = appState.speakerStatusNote.lowercased()
        return note.contains("failed") || note.contains("blocked") || note.contains("could not")
            || note.contains("requires") || note.contains("enable wake listening")
    }

    private var speakerVerifierSubtitle: String {
        if !SpeakerVerifierController.isSupportedOnThisOS {
            return "Requires macOS 15+"
        }
        if !appState.speakerStatusNote.isEmpty {
            return appState.speakerStatusNote
        }
        if appState.isSpeakerEnrollingPhrase {
            return "Listening (~2.8s)… speak naturally in your normal voice."
        }
        if appState.isSpeakerEnrolled {
            return "Enrolled · stores only a ~1 KB local fingerprint, zero audio saved."
        }
        return "Stores only a ~1 KB local fingerprint, zero audio saved."
    }

    private var enhancerStatusIsWarning: Bool {
        let note = appState.enhancerStatusNote.lowercased()
        return note.contains("failed") || note.contains("blocked") || note.contains("requires")
    }

    private var speechEnhancerSubtitle: String {
        if !SystemAudioLoopback.isSupported {
            return "Requires macOS 14.2+"
        }
        if !appState.enhancerStatusNote.isEmpty {
            return appState.enhancerStatusNote
        }
        return "Cancels loud laptop-speaker media while active."
    }

    private func presetChip(_ title: String, url: String, model: String) -> some View {
        let isSelected = appState.customBaseURL.trimmingCharacters(in: .whitespacesAndNewlines) == url
        return Button(title) {
            appState.customBaseURL = url
            appState.customModelID = model
            detectedModels = []
            detectedModelsBaseURL = ""
            endpointStatusNote = ""
            dismissFocus()
        }
        .font(.caption2.weight(isSelected ? .semibold : .medium))
        .buttonStyle(.bordered)
        .tint(isSelected ? Color.accentColor : nil)
        .controlSize(.mini)
    }

    /// True when the Custom endpoint is plain HTTP on this Mac, the one case where a saved key is
    /// sent without TLS.
    private var customEndpointIsLocalHTTP: Bool {
        guard let url = CustomOpenAIClient.resolvedEndpointURL(from: appState.customBaseURL) else { return false }
        return url.scheme?.lowercased() == "http" && CustomOpenAIClient.isLocalEndpoint(url)
    }

    /// Lists the models a Custom endpoint serves with `GET {base}/models`. Works for Ollama,
    /// LM Studio, MLX servers and oMLX. Probes the Base URL the user set; with none set (or the
    /// untouched OpenRouter default) it looks for Ollama on localhost:11434, as "Detect Ollama" did.
    /// The saved Custom key follows the chat client's rule (`shouldAttachBearerKey`) and is never
    /// sent to the Ollama fallback, a server the user did not point Benson at.
    private func detectEndpointModels() {
        guard !isDetectingModels else { return }
        isDetectingModels = true
        endpointStatusNote = ""
        Task { @MainActor in
            defer { isDetectingModels = false }
            func fail(_ note: String) {
                detectedModels = []
                detectedModelsBaseURL = ""
                endpointStatusNote = note
            }
            let target = CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: appState.customBaseURL)
            let probeBase = target.baseURL
            guard let url = CustomOpenAIClient.modelsURL(from: probeBase),
                  let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https",
                  let host = url.host, !host.isEmpty else {
                fail("Enter a valid Base URL first")
                return
            }
            var req = URLRequest(url: url)
            req.timeoutInterval = 3.0
            let apiKey = target.isFallback ? "" : (KeychainStore.load(.custom) ?? "")
            let sentKey = CustomOpenAIClient.shouldAttachBearerKey(apiKey, scheme: scheme, isLocal: CustomOpenAIClient.isLocalEndpoint(url))
            if sentKey {
                req.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization")
            }
            do {
                let (data, resp) = try await URLSession.shared.data(for: req)
                guard let http = resp as? HTTPURLResponse else {
                    fail("Unexpected response from \(host)")
                    return
                }
                if http.statusCode == 401 || http.statusCode == 403 {
                    fail(sentKey
                        ? "The server at \(host) rejected the saved API key. Save the correct key below (for oMLX, the one passed to --api-key)."
                        : "The server at \(host) needs an API key. Save it below (for oMLX, the one passed to --api-key).")
                    return
                }
                guard (200..<300).contains(http.statusCode),
                      let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any],
                      let models = obj["data"] as? [[String: Any]] else {
                    fail(http.statusCode == 200
                        ? "Server responded, but no OpenAI-style model list"
                        : "Server responded HTTP \(http.statusCode)")
                    return
                }
                let ids = models.compactMap { $0["id"] as? String }.filter { !$0.isEmpty }
                detectedModels = ids
                detectedModelsBaseURL = probeBase
                if let first = ids.first {
                    let currentModel = appState.customModelID.trimmingCharacters(in: .whitespacesAndNewlines)
                    if target.isFallback {
                        // "Detect Ollama" found one: point Benson at it, so URL and model match.
                        appState.customBaseURL = probeBase
                        if !ids.contains(currentModel) { appState.customModelID = first }
                    } else if currentModel.isEmpty {
                        appState.customModelID = first
                    }
                }
                endpointStatusNote = ids.isEmpty
                    ? "Server is running, but no models are loaded yet"
                    : "Found \(ids.count) model(s) on \(host)"
            } catch {
                fail(target.isFallback
                    ? "No Ollama on localhost:11434. Set a Base URL above to check another server."
                    : "No server reachable at \(probeBase)")
            }
        }
    }

    private func addBlockedApp() {
        let name = newBlockedAppInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty else { return }
        appState.addExcludedApp(name)
        newBlockedAppInput = ""
        dismissFocus()
    }

    private func runManual() {
        let cmd = manualCommand.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cmd.isEmpty else { return }
        manualCommand = ""
        dismissFocus()
        JarvisOrchestrator.shared.handleUserCommand(cmd)
    }

    private func refreshPermissions() {
        let wasMic = appState.permissions.microphone
        let wasSpeech = appState.permissions.speechRecognition
        let micGranted = AVCaptureDevice.authorizationStatus(for: .audio) == .authorized
        let speechGranted = SFSpeechRecognizer.authorizationStatus() == .authorized
        appState.permissions.microphone = micGranted
        appState.permissions.speechRecognition = speechGranted
        if micGranted && !wasMic {
            appState.micFailureNote = nil
        }
        let canUseEarlybirdOnly = EarlybirdLocalSTT.isAvailableOnDisk()
            && appState.sttMode.usesEarlybirdTriggerWhenAvailable
        if micGranted && (speechGranted || canUseEarlybirdOnly)
            && appState.isWakeListeningEnabled
            && !WakeAndSTTManager.shared.isRunning
            && (!wasMic || (!wasSpeech && speechGranted)) {
            WakeAndSTTManager.shared.startListening()
        }
        let axTrusted = AccessibilityEngine.shared.isTrusted(prompt: false)
        appState.permissions.accessibility = axTrusted
        appState.permissions.screenRecording = ScreenVisionEngine.shared.hasScreenRecordingPermission()
        if axTrusted {
            InputInjector.shared.startHardwareMonitor()
        }
        let shortcutsWork = InputInjector.tapShortcutsWork(
            health: InputInjector.shared.eventTapHealth,
            hasListenAccess: InputInjector.hasInputMonitoringAccess(),
            hasAccessibility: axTrusted
        )
        if appState.permissions.inputMonitoring != shortcutsWork {
            appState.permissions.inputMonitoring = shortcutsWork
        }
        appState.refreshMemoryUsage()
    }
}

/// Isolated popover subtitle observing `PopoverMetricsState` so RAM updates never re-diff the entire SettingsView.
private struct PopoverMemorySubtitleView: View {
    let isSessionAwake: Bool
    @ObservedObject private var metrics = PopoverMetricsState.shared

    var body: some View {
        Text("\(isSessionAwake ? "Active Session" : "Standby") · \(metrics.memoryMB) MB RAM")
            .font(.caption)
            .foregroundStyle(.secondary)
    }
}

/// Isolated popover mic meter & preview row observing ONLY `PopoverMetricsState` while popover is visible.
private struct PopoverLiveMicRow: View {
    @ObservedObject private var metrics = PopoverMetricsState.shared

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "mic.fill")
                .font(.caption)
                .foregroundStyle(metrics.micLevel > 0.05 ? .green : .secondary)
                .accessibilityHidden(true)
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule().fill(Color.primary.opacity(0.08))
                    Capsule()
                        .fill(Color.green)
                        .frame(width: max(4, geo.size.width * CGFloat(metrics.micLevel)))
                }
            }
            .frame(width: 68, height: 6)

            Text(metrics.lastHeardPreview.isEmpty ? "Listening for speech…" : "\"\(metrics.lastHeardPreview)\"")
                .font(.caption)
                .foregroundStyle(.secondary)
                .lineLimit(1)
                .truncationMode(.head)
        }
    }
}
