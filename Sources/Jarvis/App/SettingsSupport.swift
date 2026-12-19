import AppKit
import Foundation

/// Three plainly named effort levels for the main Settings view. The exact five-level setting
/// stays available under Advanced; on the recommended provider "Lowest" and "Low" are the same
/// thing, which made the old five-way picker confusing.
public enum SimpleEffortLevel: String, CaseIterable, Identifiable, Sendable {
    case fast
    case balanced
    case thorough

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .fast: return "Fast"
        case .balanced: return "Balanced"
        case .thorough: return "Thorough"
        }
    }

    public var detail: String {
        switch self {
        case .fast: return "Acts right away. Best for everyday commands."
        case .balanced: return "Thinks a little before acting. Better on multi-step tasks."
        case .thorough: return "Thinks carefully before acting. Slower and costs more."
        }
    }

    /// The exact effort this level selects.
    public var effort: ReasoningEffortLevel {
        switch self {
        case .fast: return .lowest
        case .balanced: return .medium
        case .thorough: return .high
        }
    }

    /// The level that best describes an exact effort setting (including ones only reachable in Advanced).
    public init(effort: ReasoningEffortLevel) {
        switch effort {
        case .lowest, .low: self = .fast
        case .medium: self = .balanced
        case .high, .max: self = .thorough
        }
    }
}

/// The wake phrase picker: two presets plus a custom name.
public enum WakePhraseChoice: Hashable, Sendable {
    case preset(String)
    case custom

    /// Which picker entry a stored wake word belongs to.
    public static func from(wakeWord: String, presets: [String] = VoiceLexicon.active.wake.selectablePhrases) -> WakePhraseChoice {
        let normalized = wakeWord.lowercased()
            .split(whereSeparator: { $0.isWhitespace })
            .joined(separator: " ")
        if presets.contains(normalized) { return .preset(normalized) }
        return .custom
    }

    public static func displayName(forPreset preset: String) -> String {
        preset.split(separator: " ").map { $0.prefix(1).uppercased() + $0.dropFirst() }.joined(separator: " ")
    }
}

/// Builds the text behind "Copy Diagnostics": stage timings, model versions, non-secret settings
/// and the recent log. It is meant to be pasted into a public issue, so it never includes API
/// keys, and what was said or replied is reduced to word counts.
public enum DiagnosticsReport {

    /// Log prefixes whose remainder is something the user said, typed, or was told.
    private static let spokenPrefixes: [String] = [
        "User:", "Jarvis:", "Jarvis (hidden):", "Steer:", "STT", "Live dictated", "Live scrolled",
        "Mid-task triage", "Speculative"
    ]

    /// Replaces the spoken or replied part of a log line with a word count.
    public static func redactLogLine(_ line: String) -> String {
        // Lines look like "[12:34:56] User: open my bank statement".
        var stamp = ""
        var body = line
        if line.hasPrefix("["), let close = line.firstIndex(of: "]") {
            stamp = String(line[...close]) + " "
            body = String(line[line.index(after: close)...]).trimmingCharacters(in: .whitespaces)
        }
        for prefix in spokenPrefixes where body.hasPrefix(prefix) {
            guard let colon = body.range(of: ": ") else { break }
            // The head of an STT line can quote a rejected transcript ("clipped '...'"): drop it too.
            var head = String(body[..<colon.lowerBound])
            if let quote = head.firstIndex(of: "'") {
                head = String(head[..<quote]).trimmingCharacters(in: .whitespaces) + " [text])"
            }
            let text = body[colon.upperBound...]
            let words = text.split(whereSeparator: { $0.isWhitespace }).count
            return "\(stamp)\(head): [\(words) words]"
        }
        return stamp + body
    }

    public struct Snapshot: Sendable {
        public var appVersion: String
        public var build: String
        public var osVersion: String
        public var settings: [(String, String)]
        public var models: [(String, String)]
        public var permissions: [(String, String)]
        public var timings: [VoiceTurnTiming]
        public var lastError: String?
        public var recentLog: [String]

        public init(
            appVersion: String,
            build: String,
            osVersion: String,
            settings: [(String, String)],
            models: [(String, String)],
            permissions: [(String, String)],
            timings: [VoiceTurnTiming],
            lastError: String?,
            recentLog: [String]
        ) {
            self.appVersion = appVersion
            self.build = build
            self.osVersion = osVersion
            self.settings = settings
            self.models = models
            self.permissions = permissions
            self.timings = timings
            self.lastError = lastError
            self.recentLog = recentLog
        }
    }

    /// Renders a snapshot as plain text (pure, so the redaction is testable).
    public static func render(_ snapshot: Snapshot, logLineLimit: Int = 40, timingLimit: Int = 10) -> String {
        var out: [String] = []
        out.append("Benson diagnostics")
        out.append("Version: \(snapshot.appVersion) (\(snapshot.build))")
        out.append("macOS: \(snapshot.osVersion)")
        out.append("")

        func section(_ title: String, _ rows: [(String, String)]) {
            guard !rows.isEmpty else { return }
            out.append("\(title):")
            for (key, value) in rows {
                out.append("  \(key): \(value)")
            }
            out.append("")
        }
        section("Settings", snapshot.settings)
        section("Models", snapshot.models)
        section("Permissions", snapshot.permissions)

        out.append("Stage timings (ms after end of speech):")
        if snapshot.timings.isEmpty {
            out.append("  none recorded yet")
        } else {
            for stage in [StageTimingRecorder.Stage.commit, .sttDone, .firstToken, .firstAction, .done] {
                if let stats = StageTimingRecorder.percentiles(snapshot.timings, stage: stage) {
                    out.append("  \(stage.rawValue): p50 \(stats.p50), p95 \(stats.p95) (n=\(snapshot.timings.count))")
                }
            }
            for timing in snapshot.timings.suffix(max(0, timingLimit)) {
                out.append("  \(StageTimingRecorder.summaryLine(timing))")
            }
        }
        out.append("")

        if let lastError = snapshot.lastError, !lastError.isEmpty {
            out.append("Last problem: \(lastError)")
            out.append("")
        }

        out.append("Recent log (what was said or replied is shown as word counts):")
        let lines = snapshot.recentLog.suffix(max(0, logLineLimit))
        if lines.isEmpty {
            out.append("  empty")
        } else {
            for line in lines {
                out.append("  " + redactLogLine(line))
            }
        }
        return out.joined(separator: "\n") + "\n"
    }

    /// Pure provider setup/readiness summary for diagnostics (never exposes API keys or private custom URLs).
    public static func providerReadinessSummary(
        providerChoice: LLMProviderChoice,
        hasAnthropicKey: Bool,
        hasOpenAIKey: Bool,
        hasOpenRouterKey: Bool,
        hasCustomKey: Bool,
        openRouterModelID: String,
        customBaseURL: String,
        customModelID: String
    ) -> String {
        switch providerChoice {
        case .anthropic, .auto:
            return hasAnthropicKey ? "ready" : "missing key"
        case .openAI:
            return hasOpenAIKey ? "ready" : "missing key"
        case .openRouter:
            if !hasOpenRouterKey { return "missing key" }
            let model = openRouterModelID.trimmingCharacters(in: .whitespacesAndNewlines)
            return model.isEmpty ? "missing model" : "ready (\(model))"
        case .custom:
            let model = customModelID.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !model.isEmpty else { return "missing model" }
            let isLocal = CustomOpenAIClient.resolvedEndpointURL(from: customBaseURL)
                .map(CustomOpenAIClient.isLocalEndpoint) ?? false
            if hasCustomKey || isLocal {
                return isLocal ? "ready (local)" : "ready"
            }
            return "missing key"
        }
    }

    @MainActor
    public static func snapshot(from state: AppState) -> Snapshot {
        func onOff(_ value: Bool) -> String { value ? "on" : "off" }
        let info = Bundle.main.infoDictionary
        let version = (info?["CFBundleShortVersionString"] as? String) ?? "dev"
        let build = (info?["CFBundleVersion"] as? String) ?? "dev"
        let os = ProcessInfo.processInfo.operatingSystemVersion
        let lexicon = VoiceLexicon.active
        let providerSetup = providerReadinessSummary(
            providerChoice: state.providerChoice,
            hasAnthropicKey: state.hasAnthropicKey,
            hasOpenAIKey: state.hasOpenAIKey,
            hasOpenRouterKey: state.hasOpenRouterKey,
            hasCustomKey: state.hasCustomKey,
            openRouterModelID: state.openRouterModelID,
            customBaseURL: state.customBaseURL,
            customModelID: state.customModelID
        )

        // Never the endpoint URL or model ID of a custom provider: both can carry private hostnames.
        let settings: [(String, String)] = [
            ("provider", state.providerChoice.rawValue),
            ("provider setup", providerSetup),
            ("effort", state.reasoningEffort.rawValue),
            ("wake phrase words", "\(state.wakeWord.split(separator: " ").count)"),
            ("listening", onOff(state.isWakeListeningEnabled)),
            ("stt mode", state.sttMode.rawValue),
            ("voice reply", state.voiceReplyChoice.rawValue),
            ("voice reply engine", String(describing: DarianTTSPlayer.resolvedEngine(for: state.voiceReplyChoice))),
            ("barge-in", onOff(state.enableTTSBargeIn)),
            ("silero vad", onOff(state.useSileroVAD)),
            ("smart turn", onOff(state.useSmartTurn)),
            ("voice id", onOff(state.useSpeakerVerification)),
            ("echo cancellation", onOff(state.useSpeechEnhancement)),
            ("local addressee filter", onOff(state.useLocalAddresseeFilter)),
            ("wake word during media", onOff(state.requireWakeWordDuringMedia)),
            ("microphone", state.preferredInputDeviceUID.isEmpty ? "system default" : "pinned"),
            ("prefer built-in mic with bluetooth", onOff(state.preferBuiltInMicWithBluetooth)),
            ("pause when locked", onOff(state.pauseListeningWhenLocked)),
            ("push to talk", state.pushToTalkTrigger.rawValue),
            ("abort hotkey", state.abortHotkey.rawValue),
            ("command bar hotkey", state.notchBarHotkey.rawValue),
            ("pill placement", state.statusPillPlacement.rawValue),
            ("privacy shield", onOff(state.enablePrivacyShield)),
            ("confirm risky actions", onOff(state.requireVoiceConfirmation)),
            ("background mode", onOff(state.backgroundModeEnabled)),
            ("cdp", onOff(state.enableBrowserCDP)),
            ("chimes", onOff(state.enableChimes)),
            ("locale packs", lexicon.activeLanguages.isEmpty ? "none" : lexicon.activeLanguages.joined(separator: ",")),
            ("power", VoicePowerPolicy.current.summary)
        ]
        let models: [(String, String)] = [
            ("earlybird", state.isEarlybirdAvailable ? "bundled" : "missing"),
            ("parakeet", "\(state.parakeetModelChoice.rawValue) \(state.isParakeetInstalled ? "installed" : "not installed")\(state.isParakeetLoadedInRAM ? ", loaded" : "")"),
            ("silero vad", state.isSileroVADInstalled ? "installed" : "not installed"),
            ("smart turn", state.isSmartTurnInstalled ? "installed" : "not installed"),
            ("voice id", "\(state.isSpeakerModelInstalled ? "installed" : "not installed")\(state.isSpeakerEnrolled ? ", enrolled" : "")"),
            ("echo cancellation", state.isEnhancerModelInstalled ? "installed" : "not installed"),
            ("voice lexicon schema", "\(lexicon.lexicon.schemaVersion)")
        ]
        let permissions: [(String, String)] = [
            ("microphone", onOff(state.permissions.microphone)),
            ("accessibility", onOff(state.permissions.accessibility)),
            ("screen recording", onOff(state.permissions.screenRecording)),
            ("input monitoring", onOff(state.permissions.inputMonitoring)),
            ("event tap", InputInjector.shared.eventTapHealth.rawValue),
            ("microphone failure", state.micFailureNote == nil ? "none" : "yes")
        ]
        return Snapshot(
            appVersion: version,
            build: build,
            osVersion: "\(os.majorVersion).\(os.minorVersion).\(os.patchVersion)",
            settings: settings,
            models: models,
            permissions: permissions,
            timings: StageTimingRecorder.shared.recent(),
            lastError: state.lastErrorSummary,
            recentLog: state.recentLog
        )
    }

    /// Copies the report to the clipboard and returns it.
    @MainActor
    @discardableResult
    public static func copyToClipboard(from state: AppState) -> String {
        let text = render(snapshot(from: state))
        NSPasteboard.general.clearContents()
        _ = NSPasteboard.general.setString(text, forType: .string)
        return text
    }
}
