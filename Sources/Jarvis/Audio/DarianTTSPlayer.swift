import Accelerate
@preconcurrency import AVFoundation
import Darwin
import Foundation

/// Selectable voices for spoken replies: the macOS system voice (always available, zero download)
/// and the local Darian models (MIT-licensed standalone C++17 binaries, 24 kHz mono, 0 MB RAM when
/// idle). A Darian choice whose binary is not bundled falls back to the system voice.
public enum DarianVoiceChoice: String, CaseIterable, Identifiable, Codable, Sendable {
    case off = "off"
    case system = "system"
    case pico = "pico"
    case nano = "nano"
    case clear = "clear"

    public var id: String { rawValue }

    public var displayName: String {
        switch self {
        case .off: return "Off"
        case .system: return "System"
        case .pico: return "Pico"
        case .nano: return "Nano"
        case .clear: return "Clear"
        }
    }

    public var helperBinaryName: String? {
        switch self {
        case .off, .system: return nil
        case .pico: return "darian-pico"
        case .nano: return "darian-nano"
        case .clear: return "darian-clear"
        }
    }
}

/// Which engine actually speaks for a selected voice.
public enum ReplyVoiceEngine: Equatable, Sendable {
    case silent
    case systemVoice
    case darian(DarianVoiceChoice)
}

/// Bridges `AVAudioPlayerDelegate` completion cleanly without `@MainActor` isolation traps.
private final class AudioFinishBridge: NSObject, AVAudioPlayerDelegate, @unchecked Sendable {
    let onFinished: @Sendable () -> Void

    init(onFinished: @escaping @Sendable () -> Void) {
        self.onFinished = onFinished
    }

    func audioPlayerDidFinishPlaying(_ player: AVAudioPlayer, successfully flag: Bool) {
        onFinished()
    }

    func audioPlayerDecodeErrorDidOccur(_ player: AVAudioPlayer, error: Error?) {
        onFinished()
    }
}

/// Thread-safe, Sendable handle for terminating an active Darian synthesis subprocess on abort.
private final class ActiveProcessBox: @unchecked Sendable {
    private let lock = NSLock()
    private var proc: Process?
    private var cancelled = false

    func attach(_ p: Process) {
        let shouldKill: Bool = lock.withLock {
            if cancelled { return true }
            proc = p
            return false
        }
        if shouldKill && p.isRunning {
            p.terminate()
        }
    }

    func clear() {
        lock.withLock { proc = nil }
    }

    func terminate() {
        let p: Process? = lock.withLock {
            cancelled = true
            let current = proc
            proc = nil
            return current
        }
        if let p, p.isRunning {
            p.terminate()
        }
    }
}

/// Strictly ordered events emitted by the Darian `--raw` synthesis subprocess stream.
private enum DarianStreamEvent: Sendable {
    case chunk(Data)
    case finished(Bool)
}

/// Zero-idle-RAM, ultra-low-latency (~6–20 ms) native local TTS powered by MIT-licensed Darian C++17 binaries:
/// - Streams `--raw` 24 kHz mono PCM from bundled `Jarvis.app/Contents/Helpers/darian-{pico,nano,clear}`
///   incrementally via `AVAudioPlayerNode.scheduleBuffer` (with a ~30 ms jitter buffer)
/// - Routes through `WakeAndSTTManager.shared.sharedTTSPlayerNode` whenever VoiceProcessingIO AEC is active
///   so `AUVoiceIO` receives the exact far-end reference signal; uses a standalone `AVAudioEngine` (or `AVAudioPlayer`
///   fallback) otherwise and auto-stops CoreAudio when idle
/// - Automatically gates `WakeAndSTTManager` mic capture during playback (+360 ms reverb tail) so Jarvis never hears itself
@MainActor
public final class DarianTTSPlayer {
    public static let shared = DarianTTSPlayer()

    /// Canonical 24 kHz mono Float32 format shared with `WakeAndSTTManager.ttsPlaybackFormat`.
    public nonisolated static let playbackFormat = AVAudioFormat(standardFormatWithSampleRate: 24_000, channels: 1)!
    /// Initial ~30 ms jitter buffer (720 samples * 2 bytes/sample at 24 kHz Int16 mono) before calling `play()`.
    private nonisolated static let initialJitterBytes = 1_440

    private var activeSynthTask: Task<Void, Never>?
    private var unmuteTask: Task<Void, Never>?
    private var standaloneIdleStopTask: Task<Void, Never>?
    private var activeProcessBox: ActiveProcessBox?
    private var standaloneEngine: AVAudioEngine?
    private var standalonePlayer: AVAudioPlayerNode?
    private var activePlayerNode: AVAudioPlayerNode?
    private var activePlayerIsShared: Bool = false
    private var isStreamPlaying: Bool = false
    private var streamStartedPlayback: Bool = false
    private var streamEOFReached: Bool = false
    private var bufferedBytesBeforePlay: Int = 0
    private var scheduledBufferCount: Int = 0
    private var completedBufferCount: Int = 0
    private var pendingOddByte: UInt8?
    private var fallbackPCM: Data = Data()
    private var player: AVAudioPlayer?
    private var finishBridge: AudioFinishBridge?
    private var generation: Int = 0
    private var usingBargeInAEC: Bool = false

    // Sentence queue: a reply is spoken sentence by sentence, so speech can start while the rest
    // of the reply is still streaming in.
    private let systemVoice = SystemVoiceSpeaker()
    private var pendingSentences: [String] = []
    private var queueVoice: DarianVoiceChoice = .off
    private var isSentenceActive: Bool = false
    private var speechSessionActive: Bool = false
    private var replyChunker = StreamingSentenceChunker()
    private var isStreamingReply: Bool = false
    private var spokenCharsThisReply: Int = 0
    private var activeDarianSentence: String?
    /// Set when the Darian helper produced no audio, so the rest of the reply uses the system voice.
    private var forceSystemVoiceForReply: Bool = false
    /// Upper bound on characters spoken per reply, applied at sentence boundaries so a reply is
    /// never cut mid-sentence.
    public nonisolated static let maxSpokenCharsPerReply = 600

    public var isSpeaking: Bool {
        isStreamPlaying || (player?.isPlaying ?? false) || activeSynthTask != nil
            || systemVoice.isSpeaking || isSentenceActive || !pendingSentences.isEmpty
    }

    private init() {}

    /// Locate the compiled Darian helper binary inside `Benson.app/Contents/Helpers/` (plus repo dev path in DEBUG builds).
    public nonisolated static func helperURL(for voice: DarianVoiceChoice) -> URL? {
        guard let binName = voice.helperBinaryName else { return nil }
        let fm = FileManager.default
        var candidates: [URL] = [
            Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/\(binName)"),
            Bundle.main.bundleURL.appendingPathComponent("Contents/Resources/Darian/\(binName)")
        ]
        #if DEBUG
        candidates.append(
            URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
                .appendingPathComponent("Resources/Darian/\(binName)")
        )
        #endif
        for url in candidates {
            if fm.isExecutableFile(atPath: url.path) {
                return url
            }
        }
        return nil
    }

    /// True when `voice` can speak with its own engine (the system voice always can).
    public nonisolated static func isInstalled(_ voice: DarianVoiceChoice) -> Bool {
        voice == .off || voice == .system || helperURL(for: voice) != nil
    }

    /// The engine that will actually speak for `voice`: its Darian binary when bundled, otherwise
    /// the system voice, so a selected voice is never silent.
    public nonisolated static func resolvedEngine(
        for voice: DarianVoiceChoice,
        isDarianInstalled: (DarianVoiceChoice) -> Bool = { DarianTTSPlayer.helperURL(for: $0) != nil }
    ) -> ReplyVoiceEngine {
        switch voice {
        case .off: return .silent
        case .system: return .systemVoice
        case .pico, .nano, .clear: return isDarianInstalled(voice) ? .darian(voice) : .systemVoice
        }
    }

    /// The best voice to switch to for "voice on": the first bundled Darian voice, else the system voice.
    public nonisolated static func bestAvailableVoice(
        isDarianInstalled: (DarianVoiceChoice) -> Bool = { DarianTTSPlayer.helperURL(for: $0) != nil }
    ) -> DarianVoiceChoice {
        for candidate in [DarianVoiceChoice.clear, .nano, .pico] where isDarianInstalled(candidate) {
            return candidate
        }
        return .system
    }

    /// Splits a reply into cleaned sentences for the speech queue, stopping once the per-reply
    /// character budget is used up.
    public nonisolated static func speakableSentences(
        _ text: String,
        alreadySpokenChars: Int = 0
    ) -> [String] {
        var out: [String] = []
        var spoken = alreadySpokenChars
        for raw in StreamingSentenceChunker.splitSentences(text) {
            guard spoken < maxSpokenCharsPerReply else { break }
            let cleaned = sanitizeForSpeech(raw)
            guard !cleaned.isEmpty else { continue }
            out.append(cleaned)
            spoken += cleaned.count
        }
        return out
    }

    /// Speak a reply in the chosen voice, sentence by sentence (interrupts any prior speech cleanly).
    public func speak(_ text: String, voice: DarianVoiceChoice) {
        guard voice != .off else { return }
        let sentences = Self.speakableSentences(text)
        guard !sentences.isEmpty else { return }
        stop(unmuteImmediately: false)
        queueVoice = voice
        spokenCharsThisReply = sentences.reduce(0) { $0 + $1.count }
        pendingSentences = sentences
        startNextSentenceIfIdle()
    }

    /// Feed the reply text so far while it is still streaming. Each newly completed sentence is
    /// queued for speech right away.
    public func speakStreamingSnapshot(_ snapshot: String, voice: DarianVoiceChoice) {
        guard voice != .off else { return }
        if !isStreamingReply {
            stop(unmuteImmediately: false)
            isStreamingReply = true
            replyChunker.reset()
            spokenCharsThisReply = 0
            queueVoice = voice
        }
        enqueueRawSentences(replyChunker.feed(snapshot))
    }

    /// The reply is final: speak whatever has not been spoken yet. Without a stream in progress
    /// this is the same as `speak`.
    public func finishStreamingReply(_ finalText: String, voice: DarianVoiceChoice) {
        guard voice != .off else { return }
        guard isStreamingReply else {
            speak(finalText, voice: voice)
            return
        }
        isStreamingReply = false
        queueVoice = voice
        enqueueRawSentences(replyChunker.finish(finalText))
    }

    /// Ends a streaming reply without speaking the remainder (the final card was shown silently).
    public func endStreamingReplySilently() {
        isStreamingReply = false
        replyChunker.reset()
    }

    private func enqueueRawSentences(_ raw: [String]) {
        for sentence in raw {
            guard spokenCharsThisReply < Self.maxSpokenCharsPerReply else { break }
            let cleaned = Self.sanitizeForSpeech(sentence)
            guard !cleaned.isEmpty else { continue }
            spokenCharsThisReply += cleaned.count
            pendingSentences.append(cleaned)
        }
        startNextSentenceIfIdle()
    }

    private func startNextSentenceIfIdle() {
        guard !isSentenceActive, !pendingSentences.isEmpty else { return }
        let sentence = pendingSentences.removeFirst()
        let engine: ReplyVoiceEngine = forceSystemVoiceForReply ? .systemVoice : Self.resolvedEngine(for: queueVoice)
        switch engine {
        case .silent:
            pendingSentences.removeAll()
        case .systemVoice:
            // The system synthesizer plays outside Benson's audio graph, so echo cancellation has
            // no reference signal for it: the mic is always gated while it speaks.
            beginSpeechSession(allowBargeIn: false)
            isSentenceActive = true
            let gen = generation
            systemVoice.speak(sentence) { [weak self] in
                guard let self, self.generation == gen else { return }
                self.handleSentenceFinished(expectedGen: gen, didPlayAudio: true)
            }
        case .darian(let choice):
            guard let binaryURL = Self.helperURL(for: choice) else {
                pendingSentences.removeAll()
                return
            }
            beginSpeechSession(allowBargeIn: true)
            isSentenceActive = true
            activeDarianSentence = sentence
            startDarianSentence(sentence, binaryURL: binaryURL)
        }
    }

    /// Gates the microphone once per reply (not once per sentence, which would reset the
    /// recognizer between sentences).
    private func beginSpeechSession(allowBargeIn: Bool) {
        unmuteTask?.cancel()
        unmuteTask = nil
        guard !speechSessionActive else { return }
        speechSessionActive = true
        // C17d: Optional VoiceProcessingIO AEC barge-in (lets the user say "stop" over Benson),
        // otherwise hard-mute mic capture so Benson never hears its own voice.
        if allowBargeIn, AppState.shared.enableTTSBargeIn, WakeAndSTTManager.shared.setTTSBargeInActive(true) {
            usingBargeInAEC = true
        } else {
            usingBargeInAEC = false
            WakeAndSTTManager.shared.setOutputSpeechMuted(true)
        }
    }

    /// A sentence finished playing naturally: continue with the next one, or release the mic.
    private func handleSentenceFinished(expectedGen: Int, didPlayAudio: Bool) {
        guard generation == expectedGen else { return }
        isSentenceActive = false
        if !pendingSentences.isEmpty {
            startNextSentenceIfIdle()
            return
        }
        // Keep the mic gated 360 ms after audio finishes so speaker reverb dissipates without self-echo.
        scheduleUnmute(expectedGen: expectedGen, delayMs: didPlayAudio ? 360 : 0)
    }

    private func startDarianSentence(_ cleaned: String, binaryURL: URL) {
        generation += 1
        let gen = generation

        // Prefer WakeAndSTTManager's shared player node when AUVoiceIO AEC is active so echo cancellation
        // receives the exact far-end signal; otherwise stream through a standalone AVAudioEngine (or AVAudioPlayer fallback).
        if let sharedNode = WakeAndSTTManager.shared.sharedTTSPlayerNode {
            sharedNode.stop()
            sharedNode.volume = 0.92
            activePlayerNode = sharedNode
            activePlayerIsShared = true
        } else if let localNode = acquireStandalonePlayerNode() {
            activePlayerNode = localNode
            activePlayerIsShared = false
        } else {
            activePlayerNode = nil
            activePlayerIsShared = false
        }

        let procBox = ActiveProcessBox()
        activeProcessBox = procBox
        let eventStream = Self.synthesizeRawPCMStream(binaryURL: binaryURL, text: cleaned, processBox: procBox)

        activeSynthTask = Task { @MainActor [weak self] in
            guard let self else { return }
            defer {
                if self.generation == gen {
                    self.activeSynthTask = nil
                }
            }
            var sawFinished = false
            for await event in eventStream {
                if Task.isCancelled || self.generation != gen { return }
                switch event {
                case .chunk(let chunk):
                    self.handleStreamChunk(chunk, expectedGen: gen)
                case .finished(let ok):
                    sawFinished = true
                    self.handleStreamEOF(succeeded: ok, expectedGen: gen)
                }
            }
            if !sawFinished, !Task.isCancelled, self.generation == gen {
                self.handleStreamEOF(succeeded: false, expectedGen: gen)
            }
        }
    }

    public func stop(unmuteImmediately: Bool = true, skipEchoTail: Bool = false) {
        let wasAudiblyPlaying = isStreamPlaying || (activePlayerNode?.isPlaying ?? false) || (player?.isPlaying ?? false)
            || systemVoice.isSpeaking
        generation += 1
        let gen = generation
        pendingSentences.removeAll()
        isSentenceActive = false
        isStreamingReply = false
        activeDarianSentence = nil
        forceSystemVoiceForReply = false
        replyChunker.reset()
        systemVoice.stop()
        activeSynthTask?.cancel()
        activeSynthTask = nil
        unmuteTask?.cancel()
        unmuteTask = nil
        activeProcessBox?.terminate()
        activeProcessBox = nil
        if let node = activePlayerNode, node.engine != nil {
            node.stop()
        }
        let wasStandalone = !activePlayerIsShared && activePlayerNode != nil
        activePlayerNode = nil
        activePlayerIsShared = false
        isStreamPlaying = false
        streamStartedPlayback = false
        streamEOFReached = false
        bufferedBytesBeforePlay = 0
        scheduledBufferCount = 0
        completedBufferCount = 0
        pendingOddByte = nil
        fallbackPCM.removeAll(keepingCapacity: false)
        player?.stop()
        player = nil
        finishBridge = nil
        if wasStandalone {
            scheduleStandaloneEngineIdleStop()
        }
        if unmuteImmediately {
            // If we cut off active speaker audio without AEC barge-in, keep a tiny 140 ms tail gate so room echo doesn't trigger open-session STT.
            // Push-to-Talk skips this tail gate so the user's very first syllable is never clipped.
            let tailDelay: UInt64 = (wasAudiblyPlaying && !usingBargeInAEC && !skipEchoTail) ? 140 : 0
            scheduleUnmute(expectedGen: gen, delayMs: tailDelay)
        }
    }

    private func acquireStandalonePlayerNode() -> AVAudioPlayerNode? {
        standaloneIdleStopTask?.cancel()
        standaloneIdleStopTask = nil
        let eng: AVAudioEngine
        let node: AVAudioPlayerNode
        if let existingEng = standaloneEngine, let existingNode = standalonePlayer {
            eng = existingEng
            node = existingNode
        } else {
            eng = AVAudioEngine()
            node = AVAudioPlayerNode()
            eng.attach(node)
            eng.connect(node, to: eng.mainMixerNode, format: Self.playbackFormat)
            eng.connect(eng.mainMixerNode, to: eng.outputNode, format: nil)
            eng.mainMixerNode.outputVolume = 0.92
            standaloneEngine = eng
            standalonePlayer = node
        }
        if !eng.isRunning {
            do {
                eng.prepare()
                try eng.start()
            } catch {
                standaloneEngine = nil
                standalonePlayer = nil
                return nil
            }
        }
        node.stop()
        node.volume = 1.0
        return node
    }

    private func scheduleStandaloneEngineIdleStop() {
        standaloneIdleStopTask?.cancel()
        standaloneIdleStopTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: 1_500_000_000)
            guard !Task.isCancelled, let self, !self.isSpeaking else { return }
            self.standalonePlayer?.stop()
            if self.standaloneEngine?.isRunning == true {
                self.standaloneEngine?.stop()
            }
            self.standaloneIdleStopTask = nil
        }
    }

    private func handleStreamChunk(_ chunk: Data, expectedGen: Int) {
        guard generation == expectedGen, !chunk.isEmpty else { return }
        guard let node = activePlayerNode, let eng = node.engine, eng.isRunning else {
            // Standalone/shared AVAudioEngine unavailable or stopped mid-stream — buffer for AVAudioPlayer fallback.
            if activePlayerNode != nil {
                activePlayerNode = nil
                activePlayerIsShared = false
            }
            fallbackPCM.append(chunk)
            return
        }

        var aligned = Data()
        if let carry = pendingOddByte {
            aligned.reserveCapacity(1 + chunk.count)
            aligned.append(carry)
            pendingOddByte = nil
        }
        aligned.append(chunk)
        if aligned.count % 2 == 1 {
            pendingOddByte = aligned.removeLast()
        }
        guard let buffer = Self.makeFloatPCMBuffer(fromInt16LE: aligned) else { return }

        scheduledBufferCount += 1
        node.scheduleBuffer(buffer, completionCallbackType: .dataPlayedBack) { _ in
            Task { @MainActor in
                DarianTTSPlayer.shared.handleStreamBufferCompleted(expectedGen: expectedGen)
            }
        }
        bufferedBytesBeforePlay += aligned.count

        if !streamStartedPlayback {
            if bufferedBytesBeforePlay >= Self.initialJitterBytes {
                node.play()
                streamStartedPlayback = true
                isStreamPlaying = true
            }
        } else if !node.isPlaying {
            node.play()
        }
    }

    private func handleStreamBufferCompleted(expectedGen: Int) {
        guard generation == expectedGen else { return }
        completedBufferCount += 1
        if streamEOFReached && completedBufferCount >= scheduledBufferCount {
            handlePlaybackFinished(expectedGen: expectedGen)
        }
    }

    private func handleStreamEOF(succeeded: Bool, expectedGen: Int) {
        guard generation == expectedGen else { return }
        activeProcessBox = nil
        pendingOddByte = nil

        if let node = activePlayerNode, let eng = node.engine, eng.isRunning {
            streamEOFReached = true
            if !streamStartedPlayback && scheduledBufferCount > 0 {
                node.play()
                streamStartedPlayback = true
                isStreamPlaying = true
            }
            if scheduledBufferCount == 0 {
                handlePlaybackFinished(expectedGen: expectedGen, didPlayAudio: false)
            } else if completedBufferCount >= scheduledBufferCount {
                handlePlaybackFinished(expectedGen: expectedGen, didPlayAudio: true)
            }
            return
        }

        // Legacy buffered AVAudioPlayer fallback if AVAudioEngine was unavailable.
        let pcmData = fallbackPCM
        fallbackPCM.removeAll(keepingCapacity: false)
        guard succeeded, !pcmData.isEmpty else {
            handlePlaybackFinished(expectedGen: expectedGen, didPlayAudio: false)
            return
        }

        let wavData = Self.wrapPCM24kMonoInWAV(pcmData)
        do {
            let avPlayer = try AVAudioPlayer(data: wavData)
            let bridge = AudioFinishBridge {
                Task { @MainActor in
                    DarianTTSPlayer.shared.handlePlaybackFinished(expectedGen: expectedGen)
                }
            }
            avPlayer.delegate = bridge
            avPlayer.volume = 0.92
            avPlayer.prepareToPlay()
            self.finishBridge = bridge
            self.player = avPlayer
            if !avPlayer.play() {
                self.handlePlaybackFinished(expectedGen: expectedGen, didPlayAudio: false)
            }
        } catch {
            self.handlePlaybackFinished(expectedGen: expectedGen, didPlayAudio: false)
        }
    }

    private func handlePlaybackFinished(expectedGen: Int, didPlayAudio: Bool = true) {
        guard generation == expectedGen else { return }
        let wasStandalone = !activePlayerIsShared && activePlayerNode != nil
        activeSynthTask = nil
        if let node = activePlayerNode, node.engine != nil {
            node.stop()
        }
        activePlayerNode = nil
        activePlayerIsShared = false
        isStreamPlaying = false
        streamStartedPlayback = false
        streamEOFReached = false
        bufferedBytesBeforePlay = 0
        scheduledBufferCount = 0
        completedBufferCount = 0
        pendingOddByte = nil
        fallbackPCM.removeAll(keepingCapacity: false)
        player = nil
        finishBridge = nil
        if wasStandalone {
            scheduleStandaloneEngineIdleStop()
        }
        if !didPlayAudio, let failed = activeDarianSentence, !forceSystemVoiceForReply {
            // The Darian helper produced no audio: say this sentence, and the rest of the reply,
            // with the system voice so a selected voice is never silent.
            forceSystemVoiceForReply = true
            pendingSentences.insert(failed, at: 0)
            AppState.shared.appendLog("Darian voice produced no audio; using the system voice")
        }
        activeDarianSentence = nil
        handleSentenceFinished(expectedGen: expectedGen, didPlayAudio: didPlayAudio)
    }

    private func scheduleUnmute(expectedGen: Int, delayMs: UInt64) {
        unmuteTask?.cancel()
        if delayMs == 0 {
            speechSessionActive = false
            if usingBargeInAEC {
                usingBargeInAEC = false
                _ = WakeAndSTTManager.shared.setTTSBargeInActive(false)
            } else {
                WakeAndSTTManager.shared.setOutputSpeechMuted(false)
            }
            return
        }
        unmuteTask = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: delayMs * 1_000_000)
            guard !Task.isCancelled, let self, self.generation == expectedGen else { return }
            self.speechSessionActive = false
            if self.usingBargeInAEC {
                self.usingBargeInAEC = false
                _ = WakeAndSTTManager.shared.setTTSBargeInActive(false)
            } else {
                WakeAndSTTManager.shared.setOutputSpeechMuted(false)
            }
        }
    }

    // MARK: - Pure Helpers (Tested)

    private struct TTSRegex: @unchecked Sendable {
        let regex: NSRegularExpression
    }

    private nonisolated static let urlRegex: TTSRegex? = (try? NSRegularExpression(pattern: #"https?://\S+"#)).map(TTSRegex.init)

    /// Clean markdown, URLs, and raw error payloads so spoken output sounds natural and concise.
    public nonisolated static func sanitizeForSpeech(_ raw: String) -> String {
        var s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !s.isEmpty else { return "" }

        // Never read raw HTTP JSON error dumps aloud
        if s.lowercased().hasPrefix("api error:") {
            return "API error. Check your settings."
        }
        // Strip raw URLs
        if let rx = Self.urlRegex?.regex {
            s = rx.stringByReplacingMatches(in: s, range: NSRange(location: 0, length: (s as NSString).length), withTemplate: "")
        }
        // Strip markdown emphasis / code ticks / bullet symbols
        for token in ["**", "__", "`", "```", "•", "·"] {
            s = s.replacingOccurrences(of: token, with: " ")
        }
        s = s.replacingOccurrences(of: "\n", with: ". ")
        s = s.split(whereSeparator: { $0.isWhitespace }).joined(separator: " ")

        // Keep spoken replies crisp (<= 360 chars) so Jarvis stays snappy
        if s.count > 360 {
            let cut = String(s.prefix(350))
            if let lastPeriod = cut.lastIndex(of: ".") {
                s = String(cut[...lastPeriod])
            } else {
                s = cut + "."
            }
        }
        return s.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Prepend a standard 44-byte RIFF/WAVE header for 24 kHz mono 16-bit signed little-endian PCM.
    public nonisolated static func wrapPCM24kMonoInWAV(_ pcm: Data) -> Data {
        let sampleRate: UInt32 = 24_000
        let channels: UInt16 = 1
        let bitsPerSample: UInt16 = 16
        let byteRate: UInt32 = sampleRate * UInt32(channels) * UInt32(bitsPerSample / 8)
        let blockAlign: UInt16 = channels * (bitsPerSample / 8)
        let dataSize = UInt32(min(pcm.count, Int(UInt32.max - 44)))
        let riffSize = dataSize + 36

        var header = Data(capacity: 44 + pcm.count)
        header.append(contentsOf: "RIFF".utf8)
        header.appendLE(riffSize)
        header.append(contentsOf: "WAVE".utf8)
        header.append(contentsOf: "fmt ".utf8)
        header.appendLE(UInt32(16))        // PCM subchunk size
        header.appendLE(UInt16(1))         // AudioFormat = PCM
        header.appendLE(channels)
        header.appendLE(sampleRate)
        header.appendLE(byteRate)
        header.appendLE(blockAlign)
        header.appendLE(bitsPerSample)
        header.append(contentsOf: "data".utf8)
        header.appendLE(dataSize)
        header.append(pcm.prefix(Int(dataSize)))
        return header
    }

    /// Convert raw 24 kHz mono signed 16-bit little-endian PCM bytes into a standard Float32 `AVAudioPCMBuffer`.
    public nonisolated static func makeFloatPCMBuffer(fromInt16LE data: Data) -> AVAudioPCMBuffer? {
        let sampleStride = MemoryLayout<Int16>.size
        let sampleCount = data.count / sampleStride
        guard sampleCount > 0,
              let buffer = AVAudioPCMBuffer(pcmFormat: playbackFormat, frameCapacity: AVAudioFrameCount(sampleCount)),
              let dst = buffer.floatChannelData?[0] else {
            return nil
        }
        let byteCount = sampleCount * sampleStride
        var int16Samples = [Int16](repeating: 0, count: sampleCount)
        int16Samples.withUnsafeMutableBytes { rawDst in
            data.withUnsafeBytes { rawSrc in
                if let dstBase = rawDst.baseAddress, let srcBase = rawSrc.baseAddress {
                    _ = memcpy(dstBase, srcBase, byteCount)
                }
            }
        }
        var scale: Float = 1.0 / 32768.0
        var lo: Float = -1.0
        var hi: Float = 1.0
        let n = vDSP_Length(sampleCount)
        int16Samples.withUnsafeBufferPointer { srcBuf in
            guard let src = srcBuf.baseAddress else { return }
            vDSP_vflt16(src, 1, dst, 1, n)
            vDSP_vsmul(dst, 1, &scale, dst, 1, n)
            vDSP_vclip(dst, 1, &lo, &hi, dst, 1, n)
        }
        buffer.frameLength = AVAudioFrameCount(sampleCount)
        return buffer
    }

    private nonisolated static func synthesizeRawPCMStream(
        binaryURL: URL,
        text: String,
        processBox: ActiveProcessBox
    ) -> AsyncStream<DarianStreamEvent> {
        let (stream, cont) = AsyncStream<DarianStreamEvent>.makeStream(bufferingPolicy: .unbounded)
        DispatchQueue.global(qos: .userInitiated).async {
            let proc = Process()
            proc.executableURL = binaryURL
            // Pass text strictly after `--` (never via shell) to eliminate flag/command injection
            proc.arguments = ["--raw", "--", text]

            let outPipe = Pipe()
            let errPipe = Pipe()
            proc.standardOutput = outPipe
            proc.standardError = errPipe

            // Drain stderr asynchronously so it can never block pipe buffers
            errPipe.fileHandleForReading.readabilityHandler = { handle in
                let chunk = handle.availableData
                if chunk.isEmpty { handle.readabilityHandler = nil }
            }

            do {
                try proc.run()
                processBox.attach(proc)
            } catch {
                errPipe.fileHandleForReading.readabilityHandler = nil
                cont.yield(.finished(false))
                cont.finish()
                return
            }

            // Guard against hangs with an independent 8s watchdog (strictly Sendable via `processBox`)
            let watchdog = DispatchWorkItem {
                processBox.terminate()
            }
            DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 8.0, execute: watchdog)

            // Synchronous ordered read loop yielding PCM chunks incrementally as Darian emits them.
            let maxBytes = 2_880_000
            var totalBytes = 0
            let outHandle = outPipe.fileHandleForReading
            while true {
                let chunk = outHandle.availableData
                if chunk.isEmpty { break }
                let remaining = maxBytes - totalBytes
                if remaining > 0 {
                    let slice = chunk.count <= remaining ? chunk : Data(chunk.prefix(remaining))
                    totalBytes += slice.count
                    cont.yield(.chunk(slice))
                }
            }

            proc.waitUntilExit()
            watchdog.cancel()
            processBox.clear()
            errPipe.fileHandleForReading.readabilityHandler = nil

            cont.yield(.finished(proc.terminationStatus == 0 && totalBytes > 0))
            cont.finish()
        }
        return stream
    }
}

private extension Data {
    mutating func appendLE(_ value: UInt16) {
        var v = value.littleEndian
        Swift.withUnsafeBytes(of: &v) { append(contentsOf: $0) }
    }

    mutating func appendLE(_ value: UInt32) {
        var v = value.littleEndian
        Swift.withUnsafeBytes(of: &v) { append(contentsOf: $0) }
    }
}
