import Foundation
import os

/// One voice or typed turn, timed stage by stage. Every stage is milliseconds after the moment
/// the user stopped speaking (or pressed Return for a typed command).
public struct VoiceTurnTiming: Codable, Equatable, Sendable {
    public var id: Int
    /// Wall-clock time of the end of speech.
    public var endedSpeakingAt: Date
    /// "wake", "open", "manual", "ptt" or "typed".
    public var source: String
    /// Words in the command. The text itself is never stored.
    public var wordCount: Int
    /// Speech-to-text path that produced the final transcript.
    public var sttBackend: String?
    /// Endpoint decided the utterance was over.
    public var commitMs: Int?
    /// Final transcript ready.
    public var sttDoneMs: Int?
    /// Command handed to the agent.
    public var dispatchMs: Int?
    /// The model request whose answer was used was sent (a speculative draft can go before dispatch).
    public var requestSentMs: Int?
    /// First streamed event of that request arrived (keep-alive comments do not count).
    public var firstEventMs: Int?
    /// First streamed model output.
    public var firstTokenMs: Int?
    /// First action started executing.
    public var firstActionMs: Int?
    /// Task finished.
    public var doneMs: Int?
}

/// Records per-stage timestamps for each turn (speech end, commit, STT done, first token, first
/// action, done) so latency claims can be checked instead of guessed. Thread-safe: the model
/// stream marks `firstToken` from a background thread.
public final class StageTimingRecorder: @unchecked Sendable {
    public static let shared = StageTimingRecorder(
        persistURL: FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Logs/Benson/stage-timings.jsonl")
    )

    public enum Stage: String, Sendable {
        case commit, sttDone, dispatch, firstToken, firstAction, done
    }

    public static let maxHistory = 50
    private static let maxPersistedLines = 200

    private struct State {
        var nextID = 1
        var active: VoiceTurnTiming?
        var activeStart: Double = 0
        var history: [VoiceTurnTiming] = []
    }

    private let state = OSAllocatedUnfairLock(initialState: State())
    private let persistURL: URL?
    private let now: @Sendable () -> Double
    private let writeQueue = DispatchQueue(label: "com.kenveroworks.benson.stagetimings", qos: .utility)

    public init(
        persistURL: URL? = nil,
        now: @escaping @Sendable () -> Double = { ProcessInfo.processInfo.systemUptime }
    ) {
        self.persistURL = persistURL
        self.now = now
    }

    /// Starts timing a turn. `silenceMsAlreadyElapsed` is how long ago speech actually ended, so
    /// the endpoint wait is part of the measurement rather than hidden before it.
    public func beginTurn(source: String, wordCount: Int, silenceMsAlreadyElapsed: Int = 0) {
        let t = now()
        let back = Double(max(0, silenceMsAlreadyElapsed)) / 1000.0
        state.withLock { st in
            let id = st.nextID
            st.nextID += 1
            st.activeStart = t - back
            st.active = VoiceTurnTiming(
                id: id,
                endedSpeakingAt: Date().addingTimeInterval(-back),
                source: source,
                wordCount: max(0, wordCount)
            )
        }
    }

    /// Records the first occurrence of `stage` for the active turn. Later marks of the same stage are ignored.
    public func mark(_ stage: Stage, backend: String? = nil, wordCount: Int? = nil) {
        let t = now()
        state.withLock { st in
            guard var turn = st.active else { return }
            let ms = max(0, Int(((t - st.activeStart) * 1000.0).rounded()))
            switch stage {
            case .commit: if turn.commitMs == nil { turn.commitMs = ms }
            case .sttDone: if turn.sttDoneMs == nil { turn.sttDoneMs = ms }
            case .dispatch: if turn.dispatchMs == nil { turn.dispatchMs = ms }
            case .firstToken: if turn.dispatchMs != nil, turn.firstTokenMs == nil { turn.firstTokenMs = ms }
            case .firstAction: if turn.dispatchMs != nil, turn.firstActionMs == nil { turn.firstActionMs = ms }
            case .done: if turn.dispatchMs != nil, turn.doneMs == nil { turn.doneMs = ms }
            }
            if let backend, turn.sttBackend == nil { turn.sttBackend = backend }
            if let wordCount { turn.wordCount = max(0, wordCount) }
            st.active = turn
        }
    }

    /// Milliseconds from the end of the active turn's speech to `uptime`, or nil when no turn is being timed.
    public func msSinceSpeechEnd(atUptime uptime: Double) -> Int? {
        state.withLock { st in
            guard st.active != nil else { return nil }
            return Int(((uptime - st.activeStart) * 1000.0).rounded())
        }
    }

    /// Places the model request whose answer the turn used on the turn's timeline (send and first streamed event).
    /// Only the first call per turn counts, so later agent turns never overwrite the first request.
    public func noteModelRequest(_ rec: LLMRequestRecord) {
        guard rec.startUptime > 0 else { return }
        state.withLock { st in
            guard var turn = st.active, turn.requestSentMs == nil else { return }
            func offset(_ ms: Int?) -> Int? {
                guard let ms else { return nil }
                return Int(((rec.startUptime + Double(ms) / 1000.0 - st.activeStart) * 1000.0).rounded())
            }
            turn.requestSentMs = offset(rec.sentMs)
            turn.firstEventMs = offset(rec.firstEventMs)
            st.active = turn
        }
    }

    /// True while a dispatched turn is waiting for its `done` mark.
    public var hasDispatchedTurn: Bool {
        state.withLock { $0.active?.dispatchMs != nil }
    }

    /// Drops a turn that never reached the agent (noise, empty transcript, rejected speaker).
    public func discardActiveTurn() {
        state.withLock { $0.active = nil }
    }

    /// Marks the turn done, moves it to history and returns it.
    @discardableResult
    public func finishTurn() -> VoiceTurnTiming? {
        mark(.done)
        let finished: VoiceTurnTiming? = state.withLock { st in
            guard let turn = st.active, turn.doneMs != nil else { return nil }
            st.active = nil
            st.history.append(turn)
            if st.history.count > Self.maxHistory {
                st.history.removeFirst(st.history.count - Self.maxHistory)
            }
            return turn
        }
        if let finished { persist(finished) }
        return finished
    }

    public func recent(_ limit: Int = StageTimingRecorder.maxHistory) -> [VoiceTurnTiming] {
        state.withLock { Array($0.history.suffix(max(0, limit))) }
    }

    public var latest: VoiceTurnTiming? {
        state.withLock { $0.history.last }
    }

    public func reset() {
        state.withLock { st in
            st.active = nil
            st.history.removeAll()
        }
    }

    // MARK: - Formatting

    private static func format(_ ms: Int?) -> String {
        guard let ms else { return "n/a" }
        return ms >= 1000 ? String(format: "%.1f s", Double(ms) / 1000.0) : "\(ms) ms"
    }

    /// "wake 5w: commit 460 ms, STT 560 ms (Parakeet), first token 1.0 s, first action 1.2 s, done 2.4 s"
    public static func summaryLine(_ t: VoiceTurnTiming) -> String {
        var parts: [String] = []
        if t.source != "typed" {
            parts.append("commit \(format(t.commitMs))")
            let backend = t.sttBackend.map { " (\($0))" } ?? ""
            parts.append("STT \(format(t.sttDoneMs))\(backend)")
        }
        if let sent = t.requestSentMs { parts.append("request \(format(max(0, sent)))") }
        if let byte = t.firstEventMs { parts.append("first event \(format(max(0, byte)))") }
        if let first = t.firstTokenMs { parts.append("first token \(format(first))") }
        if let action = t.firstActionMs { parts.append("first action \(format(action))") }
        parts.append("done \(format(t.doneMs))")
        return "\(t.source) \(t.wordCount)w: " + parts.joined(separator: ", ")
    }

    /// Median and 95th percentile of a stage across `turns`, for diagnostics.
    public static func percentiles(_ turns: [VoiceTurnTiming], stage: Stage) -> (p50: Int, p95: Int)? {
        let values: [Int] = turns.compactMap { t in
            switch stage {
            case .commit: return t.commitMs
            case .sttDone: return t.sttDoneMs
            case .dispatch: return t.dispatchMs
            case .firstToken: return t.firstTokenMs
            case .firstAction: return t.firstActionMs
            case .done: return t.doneMs
            }
        }.sorted()
        guard !values.isEmpty else { return nil }
        func pick(_ q: Double) -> Int {
            let idx = min(values.count - 1, max(0, Int((Double(values.count - 1) * q).rounded())))
            return values[idx]
        }
        return (pick(0.5), pick(0.95))
    }

    // MARK: - Persistence (JSON lines, owner-only)

    private func persist(_ turn: VoiceTurnTiming) {
        guard let persistURL else { return }
        writeQueue.async {
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            encoder.outputFormatting = [.sortedKeys]
            guard let data = try? encoder.encode(turn), let line = String(data: data, encoding: .utf8) else { return }
            let fm = FileManager.default
            let dir = persistURL.deletingLastPathComponent()
            try? fm.createDirectory(at: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            var lines: [String] = []
            if let existing = try? String(contentsOf: persistURL, encoding: .utf8) {
                lines = existing.split(whereSeparator: \.isNewline).map(String.init)
            }
            lines.append(line)
            if lines.count > Self.maxPersistedLines {
                lines.removeFirst(lines.count - Self.maxPersistedLines)
            }
            let content = lines.joined(separator: "\n") + "\n"
            try? Data(content.utf8).write(to: persistURL, options: [.atomic])
            try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: persistURL.path)
        }
    }
}
