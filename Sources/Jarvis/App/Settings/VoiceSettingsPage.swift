import Security
import SwiftUI

/// Wake phrase, speech recognition, spoken replies, microphone and the optional voice models.
struct VoiceSettingsPage: View {
    @ObservedObject var appState: AppState
    @EnvironmentObject private var navigator: SettingsNavigator

    private enum Field: Hashable {
        case wakeWord, groqKey
    }

    @FocusState private var focusedField: Field?
    @State private var showCustomWakeField = false
    @State private var customWakeWordDraft = ""
    @State private var inputDevices: [AudioInputDeviceInfo] = []
    @State private var groqKeyInput = ""
    @State private var groqStatusNote = ""

    var body: some View {
        SettingsForm(page: .voice) {
            wakePhraseSection
            speechSection
            repliesSection
            microphoneSection
            voiceIDSection

            SettingsAdvancedToggle(page: .voice)
            if navigator.isAdvancedExpanded(.voice) {
                speechEngineSection
                listeningSection
                detectionSection
                macAudioSection
            }
        }
        .onAppear {
            inputDevices = AudioInputDevices.availableInputs()
        }
        .onReceive(NotificationCenter.default.publisher(for: .bensonSettingsWindowClosed)) { _ in
            groqKeyInput = ""
            groqStatusNote = ""
        }
    }

    // MARK: - Wake phrase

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

    private var wakePhraseSection: some View {
        let presets = VoiceLexicon.active.wake.selectablePhrases
        let isCustom = showCustomWakeField || WakePhraseChoice.from(wakeWord: appState.wakeWord) == .custom
        return Section("Wake phrase") {
            Picker(selection: wakePhraseBinding) {
                ForEach(presets, id: \.self) { preset in
                    Text(WakePhraseChoice.displayName(forPreset: preset)).tag(WakePhraseChoice.preset(preset))
                }
                Text("Custom…").tag(WakePhraseChoice.custom)
            } label: {
                SettingLabel(title: "Wake phrase", detail: "\u{201C}Hey Benson\u{201D} is harder to trigger by accident than the name alone.")
            }
            .accessibilityLabel("Wake phrase")
            .settingAnchor(SettingsIndex.wakePhrase)

            if isCustom {
                SettingsRow(title: "Custom name", detail: "Pick a name of two or more syllables that you do not say often.") {
                    TextField("Custom wake name", text: $customWakeWordDraft, prompt: Text("for example: Athena"))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                        .multilineTextAlignment(.leading)
                        .frame(width: 180)
                        .focused($focusedField, equals: .wakeWord)
                        .accessibilityLabel("Custom wake name")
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
            }
        }
    }

    // MARK: - Speech recognition summary

    private var isLocalHybrid: Bool {
        appState.sttMode == .earlybird || appState.sttMode == .parakeet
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

    private var speechSection: some View {
        Section("Speech recognition") {
            if appState.isParakeetDownloading {
                VStack(alignment: .leading, spacing: 6) {
                    SettingLabel(
                        title: "Voice pack",
                        detail: appState.parakeetStatusNote.isEmpty ? "Downloading the voice pack…" : appState.parakeetStatusNote
                    )
                    if let fraction = appState.parakeetDownloadFraction {
                        ProgressView(value: fraction)
                            .controlSize(.small)
                            .accessibilityLabel("Voice pack download")
                    } else {
                        ProgressView().controlSize(.small)
                    }
                    Text("Benson already works with the lighter built-in engine and switches over when this finishes.")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .settingAnchor(SettingsIndex.voicePack)
            } else {
                SettingsRow(title: "Voice pack", detail: voicePackSummaryText, entry: SettingsIndex.voicePack) {
                    if isLocalHybrid && !appState.isParakeetInstalled {
                        Button("Download") {
                            ParakeetLocalSTT.shared.downloadModel()
                        }
                        .help("Download the high-accuracy voice pack (~630 MB, one time)")
                    } else {
                        SettingsStatusBadge(text: "Ready", systemImage: "checkmark", tint: .green)
                    }
                    Button("Options…") {
                        withAnimation(.snappy(duration: 0.22)) {
                            navigator.reveal(SettingsIndex.speechEngine)
                        }
                    }
                    .help("Speech engine options are under Show advanced")
                }
                if !appState.parakeetStatusNote.isEmpty && !appState.isParakeetInstalled {
                    SettingsNote(text: appState.parakeetStatusNote, systemImage: "exclamationmark.triangle.fill", tint: .orange)
                }
            }
        }
    }

    // MARK: - Replies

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

    private var replyVoiceDetail: String {
        if appState.voiceReplyChoice == .system {
            return "The macOS system voice. For a more natural sound, add an Enhanced or Premium voice in Accessibility > Spoken Content."
        }
        if appState.voiceReplyChoice != .off && DarianTTSPlayer.helperURL(for: appState.voiceReplyChoice) == nil {
            return "The \(appState.voiceReplyChoice.displayName) voice is not bundled in this build, so Benson speaks with the macOS system voice."
        }
        if appState.voiceReplyChoice == .off {
            return "Benson answers in a card only."
        }
        return "Benson reads its replies aloud with this voice."
    }

    /// What the barge-in toggle really does: only "stop" or the wake word interrupt, not any speech.
    private var bargeInSubtitle: String {
        if appState.voiceReplyChoice == .off {
            return "Turn on a reply voice first."
        }
        if DarianTTSPlayer.resolvedEngine(for: appState.voiceReplyChoice) == .systemVoice {
            return "Not available with the system voice, which mutes the mic while it speaks."
        }
        return "Say \u{201C}stop\u{201D} or the wake phrase to cut Benson off. Keeps the mic open with echo cancellation; other speech does not interrupt."
    }

    private var repliesSection: some View {
        Section("Replies") {
            LabeledContent {
                HStack(spacing: 8) {
                    if appState.voiceReplyChoice != .off {
                        Button {
                            DarianTTSPlayer.shared.speak(
                                "Ready whenever you need me.",
                                voice: appState.voiceReplyChoice
                            )
                        } label: {
                            Image(systemName: "speaker.wave.2.fill")
                        }
                        .help("Preview the \(appState.voiceReplyChoice.displayName) voice")
                        .accessibilityLabel("Preview voice")
                    }
                    Picker("Reply voice", selection: $appState.voiceReplyChoice) {
                        ForEach(selectableVoiceChoices) { choice in
                            Text(choice.displayName).tag(choice)
                        }
                    }
                    .labelsHidden()
                    .fixedSize()
                    .accessibilityLabel("Reply voice")
                }
            } label: {
                SettingLabel(title: "Reply voice", detail: replyVoiceDetail)
            }
            .settingAnchor(SettingsIndex.replyVoice)

            SettingsToggle(
                title: "Interrupt while speaking",
                detail: bargeInSubtitle,
                isOn: $appState.enableTTSBargeIn,
                entry: SettingsIndex.interruptWhileSpeaking
            )
            .disabled(appState.voiceReplyChoice == .off)

            SettingsToggle(
                title: "Sound chimes",
                detail: "Subtle sounds when Benson wakes, finishes a task or needs you to confirm.",
                isOn: $appState.enableChimes,
                entry: SettingsIndex.soundChimes
            )
        }
    }

    // MARK: - Microphone

    private var microphoneSection: some View {
        Section("Microphone") {
            LabeledContent {
                HStack(spacing: 8) {
                    Button {
                        inputDevices = AudioInputDevices.availableInputs()
                    } label: {
                        Image(systemName: "arrow.clockwise")
                    }
                    .help("Refresh the list of microphones")
                    .accessibilityLabel("Refresh microphones")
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
                    .fixedSize()
                    .accessibilityLabel("Microphone")
                }
            } label: {
                SettingLabel(title: "Microphone", detail: "The input Benson listens on.")
            }
            .settingAnchor(SettingsIndex.microphone)

            SettingsToggle(
                title: "Use built-in mic with Bluetooth headphones",
                detail: "Keeps AirPods in high-quality playback instead of call mode. Leave off if you use Benson away from the Mac or with the lid closed.",
                isOn: $appState.preferBuiltInMicWithBluetooth,
                entry: SettingsIndex.builtInMicWithBluetooth
            )
        }
    }

    // MARK: - Voice ID and echo cancellation

    private var speakerStatusIsWarning: Bool {
        let note = appState.speakerStatusNote.lowercased()
        return note.contains("failed") || note.contains("blocked") || note.contains("could not")
            || note.contains("requires") || note.contains("enable wake listening")
    }

    private var speakerVerifierSubtitle: String {
        if !SpeakerVerifierController.isSupportedOnThisOS {
            return "Requires macOS 15 or later."
        }
        if !appState.speakerStatusNote.isEmpty {
            return appState.speakerStatusNote
        }
        if appState.isSpeakerEnrollingPhrase {
            return "Listening (~2.8 s)… speak naturally in your normal voice."
        }
        if appState.isSpeakerEnrolled {
            return "Enrolled. Only acts on your voice. Stores a ~1 KB fingerprint on this Mac, never audio."
        }
        return "Only acts on your voice. Stores a ~1 KB fingerprint on this Mac, never audio."
    }

    private var enhancerStatusIsWarning: Bool {
        let note = appState.enhancerStatusNote.lowercased()
        return note.contains("failed") || note.contains("blocked") || note.contains("requires")
    }

    private var speechEnhancerSubtitle: String {
        if !SystemAudioLoopback.isSupported {
            return "Requires macOS 14.2 or later."
        }
        if !appState.enhancerStatusNote.isEmpty {
            return appState.enhancerStatusNote
        }
        return "Cancels loud media from the laptop speakers while it is on."
    }

    private var voiceIDSection: some View {
        Section {
            SettingsToggleWithAccessory(
                title: "Voice ID",
                detail: speakerVerifierSubtitle,
                detailTint: speakerStatusIsWarning ? .orange : nil,
                isOn: $appState.useSpeakerVerification,
                isToggleEnabled: SpeakerVerifierController.isSupportedOnThisOS,
                entry: SettingsIndex.voiceID
            ) {
                if SpeakerVerifierController.isSupportedOnThisOS {
                    speakerVerifierActionControl
                }
            }

            SettingsToggleWithAccessory(
                title: "Echo cancellation",
                detail: speechEnhancerSubtitle,
                detailTint: enhancerStatusIsWarning ? .orange : nil,
                isOn: $appState.useSpeechEnhancement,
                isToggleEnabled: SystemAudioLoopback.isSupported,
                entry: SettingsIndex.echoCancellation
            ) {
                if SystemAudioLoopback.isSupported && !appState.isEnhancerModelInstalled {
                    if appState.isEnhancerDownloading {
                        ProgressView().controlSize(.small)
                            .accessibilityLabel("Downloading echo cancellation model")
                    } else {
                        Button("Download (~19 MB)") {
                            SettingsActions.downloadEnhancerModel(appState)
                        }
                    }
                }
            }
        } header: {
            Text("Voice ID and echo cancellation (Beta)")
        }
    }

    @ViewBuilder
    private var speakerVerifierActionControl: some View {
        if !appState.isSpeakerModelInstalled {
            if appState.isSpeakerDownloading {
                ProgressView().controlSize(.small)
                    .accessibilityLabel("Downloading Voice ID model")
            } else {
                Button("Download (~8 MB)") {
                    SettingsActions.downloadSpeakerModel(appState)
                }
            }
        } else if !appState.isSpeakerEnrolled {
            if appState.isSpeakerEnrollingPhrase {
                ProgressView().controlSize(.small)
                    .accessibilityLabel("Recording phrase")
            } else {
                Button("Record Phrase (\(appState.speakerEnrollProgress)/\(SpeakerVerifierController.requiredEnrollmentPhrases))") {
                    SettingsActions.recordSpeakerEnrollmentPhrase(appState)
                }
            }
        } else {
            Button("Clear", role: .destructive) {
                SettingsActions.clearSpeakerProfile(appState)
            }
            .accessibilityLabel("Clear Voice ID profile")
        }
    }

    // MARK: - Advanced: speech engine

    private var speechEngineSection: some View {
        Section("Speech engine") {
            Picker(selection: $appState.sttMode) {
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
            } label: {
                SettingLabel(title: "Speech engine", detail: "What turns your voice into text.")
            }
            .settingAnchor(SettingsIndex.speechEngine)

            if appState.sttMode == .earlybird || appState.sttMode == .parakeet {
                let parakeetName = appState.parakeetModelChoice.shortName
                Picker(selection: $appState.parakeetModelChoice) {
                    ForEach(ParakeetModelChoice.allCases) { choice in
                        Text(choice.displayName).tag(choice)
                    }
                } label: {
                    SettingLabel(title: "Parakeet model", detail: "English (v2) is English only. Multilingual (Ultra) supports 25 languages.")
                }
                .pickerStyle(.segmented)
                .settingAnchor(SettingsIndex.parakeetModel)

                if appState.isParakeetDownloading {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(appState.parakeetStatusNote.isEmpty
                             ? "Installing \(parakeetName) (~630 MB)…"
                             : appState.parakeetStatusNote)
                            .font(.subheadline)
                            .foregroundStyle(.secondary)
                            .lineLimit(2)
                        if let fraction = appState.parakeetDownloadFraction {
                            ProgressView(value: fraction)
                                .controlSize(.small)
                                .accessibilityLabel("Voice pack download")
                        } else {
                            ProgressView().controlSize(.small)
                        }
                    }
                } else if appState.isParakeetInstalled {
                    SettingsRow(
                        title: "\(parakeetName) ready",
                        detail: "Refines every command on this Mac ($0). Stays loaded for 5 minutes after the session sleeps."
                    ) {
                        Button("Remove", role: .destructive) {
                            ParakeetLocalSTT.shared.removeDownloadedModel()
                        }
                        .accessibilityLabel("Remove \(parakeetName)")
                    }
                } else {
                    SettingsRow(
                        title: "Add \(parakeetName)",
                        detail: "Recommended: ~630 MB, $0, about 2.5x more accurate on casual speech."
                    ) {
                        Button("Download") {
                            ParakeetLocalSTT.shared.downloadModel()
                        }
                        .accessibilityLabel("Download \(parakeetName)")
                    }
                    if !appState.parakeetStatusNote.isEmpty {
                        SettingsNote(text: appState.parakeetStatusNote, systemImage: "exclamationmark.triangle.fill", tint: .orange)
                    }
                }
                if !appState.isEarlybirdAvailable {
                    SettingsNote(
                        text: "Earlybird weights are missing, so Apple Speech handles the live trigger.",
                        systemImage: "exclamationmark.triangle.fill",
                        tint: .orange
                    )
                }
            } else if appState.sttMode == .openAI {
                if !appState.hasOpenAIKey {
                    SettingsNote(
                        text: "Add an OpenAI API key in Model & Keys. The same key runs gpt-4o-mini-transcribe.",
                        systemImage: "exclamationmark.triangle.fill",
                        tint: .orange
                    )
                } else {
                    SettingsNote(text: "Uses gpt-4o-mini-transcribe (~$0.003/min). Only short command clips are sent.")
                }
            } else if appState.sttMode == .groq {
                SettingsKeyRow(
                    title: "Groq API key",
                    detail: groqStatusNote.isEmpty
                        ? "Uses whisper-large-v3-turbo (~150-300 ms, ~$0.04/hr). Only short command clips are sent."
                        : groqStatusNote,
                    detailTint: groqStatusNote.isEmpty ? nil : .orange,
                    placeholder: "gsk_...",
                    isSaved: appState.hasGroqKey,
                    input: $groqKeyInput,
                    focus: $focusedField,
                    field: .groqKey,
                    entry: SettingsIndex.groqKey,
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
            } else {
                SettingsNote(text: "Uses Apple's on-device speech recognition, which needs the Speech Recognition permission.")
            }
        }
    }

    // MARK: - Advanced: listening

    private var listeningSection: some View {
        Section("Listening") {
            SettingsToggle(
                title: "Ignore side conversation",
                detail: "Follow-ups that sound like talk with someone else are dropped on this Mac. No cloud key needed.",
                isOn: $appState.useLocalAddresseeFilter,
                entry: SettingsIndex.ignoreSideConversation
            )
            SettingsToggle(
                title: "Wake word while media plays",
                detail: "While another app plays through the speakers, follow-ups need the wake word. Detects playback, not loudness.",
                isOn: $appState.requireWakeWordDuringMedia,
                entry: SettingsIndex.wakeWordDuringMedia
            )
            SettingsToggle(
                title: "Pause when locked or asleep",
                detail: "Stops listening while the Mac is locked or the display is asleep.",
                isOn: $appState.pauseListeningWhenLocked,
                entry: SettingsIndex.pauseWhenLocked
            )
        }
    }

    // MARK: - Advanced: speech detection

    private var sileroVADSubtitle: String {
        if !appState.useSileroVAD {
            return "Off. Uses basic volume detection on this Mac."
        }
        if appState.isSileroVADLoaded {
            return "Silero VAD is on. Ignores keyboard clicks and background noise."
        }
        if appState.isSileroVADInstalled {
            return "Silero VAD is installed and starts when Benson listens."
        }
        return "Silero VAD is not downloaded yet, so basic detection is used."
    }

    private var smartTurnSubtitle: String {
        if !appState.smartTurnStatusNote.isEmpty {
            return appState.smartTurnStatusNote
        }
        if !appState.useSmartTurn {
            return "Off. An optional ~16 MB model that hears when you have finished a thought."
        }
        if appState.isSmartTurnLoaded {
            return "Smart Turn v3.2 is on. Waits longer mid-thought and replies faster when you are done."
        }
        if appState.isSmartTurnInstalled {
            return "Smart Turn v3.2 is installed and starts when Benson listens."
        }
        return "Not downloaded yet. Download it (~16 MB) to turn it on; timers are used until then."
    }

    private var detectionSection: some View {
        Section("Speech detection") {
            SettingsToggleWithAccessory(
                title: "Smart speech detection",
                detail: sileroVADSubtitle,
                isOn: $appState.useSileroVAD,
                entry: SettingsIndex.smartSpeechDetection
            ) {
                if appState.useSileroVAD && !appState.isSileroVADInstalled {
                    if appState.isSileroVADDownloading {
                        ProgressView().controlSize(.small)
                            .accessibilityLabel("Downloading speech detection model")
                    } else {
                        Button("Download (~2 MB)") {
                            SileroVADController.shared.downloadAndLoad()
                        }
                    }
                }
            }

            SettingsToggleWithAccessory(
                title: "Smart turn detection (Beta)",
                detail: smartTurnSubtitle,
                detailTint: appState.smartTurnStatusNote.hasPrefix("Download failed") ? .orange : nil,
                isOn: $appState.useSmartTurn,
                entry: SettingsIndex.smartTurn
            ) {
                if !appState.isSmartTurnInstalled {
                    if appState.isSmartTurnDownloading {
                        ProgressView().controlSize(.small)
                            .accessibilityLabel("Downloading smart turn model")
                    } else {
                        Button("Download (~16 MB)") {
                            SmartTurnController.shared.downloadAndLoad()
                        }
                    }
                }
            }
        }
    }

    // MARK: - Advanced: Mac audio

    private var macAudioSection: some View {
        Section("Mac audio") {
            SettingsToggle(
                title: "Remember recent Mac audio",
                detail: "Optional. Keeps a private buffer in memory only, cleared on sleep and transcribed only when you ask.",
                isOn: $appState.enableSystemAudioEar,
                entry: SettingsIndex.rememberMacAudio
            )
            if appState.enableSystemAudioEar {
                Picker(selection: $appState.systemAudioBufferSeconds) {
                    Text("30s").tag(30)
                    Text("60s").tag(60)
                    Text("90s").tag(90)
                    Text("120s").tag(120)
                    Text("180s").tag(180)
                } label: {
                    SettingLabel(title: "Buffer length", detail: "How much recent audio Benson keeps.")
                }
                .pickerStyle(.segmented)
                .accessibilityLabel("Buffer duration")
            }
        }
    }

    private func dismissFocus() {
        focusedField = nil
        SettingsActions.dismissFocus()
    }
}
