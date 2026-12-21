import Foundation
import os

/// Work the orchestrator did before a model request (accessibility, screenshot, encoding), carried in the
/// payload so the request's latency breakdown can show it next to the network timings. Local only.
public struct LLMPerceptionTiming: Codable, Equatable, Sendable {
    /// Agent turn within the task (1 = the user's command).
    public var turn: Int?
    /// Wall clock from the start of this turn's perception to the request being handed to the client.
    public var perceptionMs: Int?
    /// Screenshot capture, as reported by the capture engine (0 when a warm or reused frame was attached).
    public var captureMs: Int?
    /// JPEG encode of the attached screenshot.
    public var jpegEncodeMs: Int?
    /// Base64 encode of the attached screenshot.
    public var base64Ms: Int?
    /// Why no screenshot was attached when one normally would be (see `ScreenshotPolicy`).
    public var screenshotSkipped: String?
    /// Screenshots of earlier commands dropped from the history before this request.
    public var droppedHistoryImages: Int?
    /// Accessibility perception came from the warm pre-capture made while the user was still speaking.
    public var warm: Bool?
    /// The request was a speculative draft sent before the transcript was final.
    public var speculative: Bool?
    /// Accessibility elements listed in the prompt, and how many were captured.
    public var axShown: Int?
    public var axTotal: Int?

    public init(
        turn: Int? = nil,
        perceptionMs: Int? = nil,
        captureMs: Int? = nil,
        jpegEncodeMs: Int? = nil,
        base64Ms: Int? = nil,
        screenshotSkipped: String? = nil,
        droppedHistoryImages: Int? = nil,
        warm: Bool? = nil,
        speculative: Bool? = nil,
        axShown: Int? = nil,
        axTotal: Int? = nil
    ) {
        self.turn = turn
        self.perceptionMs = perceptionMs
        self.captureMs = captureMs
        self.jpegEncodeMs = jpegEncodeMs
        self.base64Ms = base64Ms
        self.screenshotSkipped = screenshotSkipped
        self.droppedHistoryImages = droppedHistoryImages
        self.warm = warm
        self.speculative = speculative
        self.axShown = axShown
        self.axTotal = axTotal
    }
}

/// How the model's `execute_batch` call arrived, for the per-model "valid tool call" rate.
public enum LLMToolCallOutcome: String, Codable, Sendable {
    /// Decoded as sent.
    case valid
    /// Decoded after a small local repair (see `ToolCallRepair`); no round trip spent.
    case repaired
    /// The model answered in plain text without calling the tool.
    case textOnly = "text_only"
    /// Could not be decoded even after repair.
    case invalid
}

/// One model request, timed from the moment the client started building it. Every `...Ms` field is
/// milliseconds after that start unless its comment says otherwise. Holds no prompt text, URLs or keys.
public struct LLMRequestRecord: Codable, Equatable, Sendable {
    public var at: Date
    /// "Anthropic", "OpenRouter", "Local" or the endpoint host.
    public var provider: String
    /// The upstream provider a router reported serving the request (OpenRouter: "Anthropic",
    /// "Amazon Bedrock", "Google"), when the response names one.
    public var upstream: String?
    /// "messages" (Anthropic Messages API) or "chat" (OpenAI-compatible Chat Completions).
    public var api: String
    public var model: String
    public var streaming: Bool
    /// 1 for the first try; higher when a 400 made the client reshape the request.
    public var attempt: Int
    public var status: Int?
    /// When the request was sent, in milliseconds after the end of the user's speech (voice and typed turns).
    public var sinceSpeechEndMs: Int?

    /// Building and serializing the request body.
    public var buildMs: Int?
    public var bodyBytes: Int?
    /// Base64 image bytes inside the body, and how many images.
    public var imageBytes: Int?
    public var imageCount: Int?
    public var messageCount: Int?

    /// "reused" or "new" connection, from the URL loading system's own metrics.
    public var connection: String?
    /// "h2", "h3" or "http/1.1".
    public var httpProtocol: String?
    public var dnsMs: Int?
    public var connectMs: Int?
    public var tlsMs: Int?
    /// Uploading the request (first to last byte sent). Durations, not offsets.
    public var uploadMs: Int?
    /// From the last byte sent to the first response byte. Duration, not offset.
    public var serverWaitMs: Int?

    /// Offsets after the start.
    public var sentMs: Int?
    public var headersMs: Int?
    /// First streamed SSE data event (keep-alive comments such as OpenRouter's do not count).
    public var firstEventMs: Int?
    /// First streamed tool-input or text delta: the model's first token.
    public var firstDeltaMs: Int?
    /// First complete action released for execution.
    public var firstActionMs: Int?
    public var totalMs: Int?

    public var inputTokens: Int?
    public var cachedReadTokens: Int?
    public var cacheWriteTokens: Int?
    public var outputTokens: Int?

    public var toolCall: LLMToolCallOutcome?
    public var repairs: [String]?
    /// Short error class, never the error body.
    public var error: String?
    public var perception: LLMPerceptionTiming?

    /// Monotonic uptime (seconds) of the start; used in-process to place the request on the voice-turn
    /// timeline. Not written to disk.
    public var startUptime: Double = 0

    enum CodingKeys: String, CodingKey {
        case at, provider, upstream, api, model, streaming, attempt, status, sinceSpeechEndMs
        case buildMs, bodyBytes, imageBytes, imageCount, messageCount
        case connection, httpProtocol, dnsMs, connectMs, tlsMs, uploadMs, serverWaitMs
        case sentMs, headersMs, firstEventMs, firstDeltaMs, firstActionMs, totalMs
        case inputTokens, cachedReadTokens, cacheWriteTokens, outputTokens
        case toolCall, repairs, error, perception
    }

    public init(
        at: Date = Date(),
        provider: String,
        api: String,
        model: String,
        streaming: Bool,
        attempt: Int = 1
    ) {
        self.at = at
        self.provider = provider
        self.api = api
        self.model = model
        self.streaming = streaming
        self.attempt = attempt
    }
}

/// Mutable, thread-safe timing for one request. The client creates it before building the body and marks
/// each stage; the streaming delegate marks headers and connection metrics from its own queue.
public final class LLMRequestTrace: @unchecked Sendable {
    private struct State {
        var record: LLMRequestRecord
        var finished = false
    }

    private let state: OSAllocatedUnfairLock<State>
    private let startUptime: Double
    private let now: @Sendable () -> Double

    public init(
        provider: String,
        api: String,
        model: String,
        streaming: Bool,
        attempt: Int = 1,
        perception: LLMPerceptionTiming? = nil,
        now: @escaping @Sendable () -> Double = { ProcessInfo.processInfo.systemUptime }
    ) {
        self.now = now
        let start = now()
        self.startUptime = start
        var rec = LLMRequestRecord(provider: provider, api: api, model: model, streaming: streaming, attempt: attempt)
        rec.perception = perception
        rec.startUptime = start
        rec.sinceSpeechEndMs = StageTimingRecorder.shared.msSinceSpeechEnd(atUptime: start)
        self.state = OSAllocatedUnfairLock(initialState: State(record: rec))
    }

    /// Convenience for a client: provider label from the endpoint, perception from the payload.
    public convenience init(payload: LLMRequestPayload, endpointURL: URL?, api: String, streaming: Bool, attempt: Int = 1) {
        self.init(
            provider: Self.providerLabel(for: endpointURL),
            api: api,
            model: payload.modelID,
            streaming: streaming,
            attempt: attempt,
            perception: payload.perception
        )
    }

    public static func providerLabel(for url: URL?) -> String {
        guard let host = url?.host?.lowercased(), !host.isEmpty else { return "unknown" }
        if host == "api.anthropic.com" { return "Anthropic" }
        if host == "openrouter.ai" || host.hasSuffix(".openrouter.ai") { return "OpenRouter" }
        if host == "api.openai.com" { return "OpenAI" }
        if host == "localhost" || host == "127.0.0.1" || host == "::1" { return "Local" }
        return host
    }

    /// Base64 image bytes and image count in a conversation (what the body will carry).
    public static func imageStats(_ messages: [ConversationMessage]) -> (bytes: Int, count: Int) {
        var bytes = 0
        var count = 0
        for msg in messages where msg.hasImage {
            count += 1
            if let b64 = msg.imageBase64 {
                bytes += b64.utf8.count
            } else if let jpeg = msg.imageJPEG {
                bytes += (jpeg.count + 2) / 3 * 4
            }
        }
        return (bytes, count)
    }

    private func offsetMs() -> Int {
        max(0, Int(((now() - startUptime) * 1000.0).rounded()))
    }

    public func markBuilt(bodyBytes: Int, messages: [ConversationMessage]) {
        let ms = offsetMs()
        let images = Self.imageStats(messages)
        state.withLock { st in
            st.record.buildMs = ms
            st.record.bodyBytes = bodyBytes
            st.record.imageBytes = images.bytes
            st.record.imageCount = images.count
            st.record.messageCount = messages.count
        }
    }

    public func markSent() {
        let ms = offsetMs()
        state.withLock { st in
            if st.record.sentMs == nil { st.record.sentMs = ms }
        }
    }

    public func markHeaders(status: Int) {
        let ms = offsetMs()
        state.withLock { st in
            if st.record.headersMs == nil { st.record.headersMs = ms }
            st.record.status = status
        }
    }

    public func markFirstEvent() {
        let ms = offsetMs()
        state.withLock { st in
            if st.record.firstEventMs == nil { st.record.firstEventMs = ms }
        }
    }

    public func markFirstDelta() {
        let ms = offsetMs()
        state.withLock { st in
            if st.record.firstDeltaMs == nil { st.record.firstDeltaMs = ms }
        }
    }

    public func markFirstAction() {
        let ms = offsetMs()
        state.withLock { st in
            if st.record.firstActionMs == nil { st.record.firstActionMs = ms }
            if st.record.firstDeltaMs == nil { st.record.firstDeltaMs = ms }
        }
    }

    public func setUsage(_ usage: LLMTokenUsage?) {
        guard let usage else { return }
        state.withLock { st in
            st.record.inputTokens = usage.inputTokens
            st.record.cachedReadTokens = usage.cachedReadTokens
            st.record.cacheWriteTokens = usage.cacheWriteTokens
            st.record.outputTokens = usage.outputTokens
        }
    }

    /// Records the upstream provider named in a streamed event or response body (first one wins).
    public func noteUpstream(in root: [String: Any]) {
        let name = (root["provider"] as? String) ?? ((root["message"] as? [String: Any])?["provider"] as? String)
        guard let name, !name.isEmpty else { return }
        let trimmed = String(name.prefix(40))
        state.withLock { st in
            if st.record.upstream == nil { st.record.upstream = trimmed }
        }
    }

    public func setToolCall(_ outcome: LLMToolCallOutcome, repairs: [String] = []) {
        state.withLock { st in
            st.record.toolCall = outcome
            st.record.repairs = repairs.isEmpty ? nil : repairs
        }
    }

    /// Connection facts from the URL loading system: reuse, protocol, DNS / TCP / TLS setup, upload time and
    /// the server's wait before the first response byte.
    public func recordMetrics(_ metrics: URLSessionTaskMetrics) {
        guard let tx = metrics.transactionMetrics.last(where: { $0.resourceFetchType == .networkLoad })
            ?? metrics.transactionMetrics.last else { return }
        func ms(_ a: Date?, _ b: Date?) -> Int? {
            guard let a, let b else { return nil }
            return max(0, Int((b.timeIntervalSince(a) * 1000.0).rounded()))
        }
        let reused = tx.isReusedConnection
        let proto = tx.networkProtocolName
        let dns = ms(tx.domainLookupStartDate, tx.domainLookupEndDate)
        let connect = ms(tx.connectStartDate, tx.connectEndDate)
        let tls = ms(tx.secureConnectionStartDate, tx.secureConnectionEndDate)
        let upload = ms(tx.requestStartDate, tx.requestEndDate)
        let wait = ms(tx.requestEndDate, tx.responseStartDate)
        state.withLock { st in
            st.record.connection = reused ? "reused" : "new"
            st.record.httpProtocol = proto
            st.record.dnsMs = reused ? nil : dns
            st.record.connectMs = reused ? nil : connect
            st.record.tlsMs = reused ? nil : tls
            st.record.uploadMs = upload
            st.record.serverWaitMs = wait
        }
    }

    public var record: LLMRequestRecord {
        state.withLock { $0.record }
    }

    /// Ends the trace once (later calls return the same record) and hands it to `LLMLatencyLog`.
    @discardableResult
    public func finish(error: Error? = nil, log: LLMLatencyLog = .shared) -> LLMRequestRecord {
        let ms = offsetMs()
        let errorClass = error.map(Self.errorClass)
        let (rec, first): (LLMRequestRecord, Bool) = state.withLock { st in
            if st.finished { return (st.record, false) }
            st.finished = true
            st.record.totalMs = ms
            if let errorClass { st.record.error = errorClass }
            return (st.record, true)
        }
        if first { log.record(rec) }
        return rec
    }

    static func errorClass(_ error: Error) -> String {
        if error is CancellationError { return "cancelled" }
        if let urlErr = error as? URLError {
            return urlErr.code == .cancelled ? "cancelled" : "network \(urlErr.code.rawValue)"
        }
        if let llmErr = error as? LLMClientError {
            switch llmErr {
            case .missingAPIKey: return "missing key"
            case .invalidEndpoint: return "invalid endpoint"
            case .invalidResponse: return "invalid response"
            case .httpError(let code, _): return "http \(code)"
            case .serverStreamError(let type, _): return "stream \(type)"
            case .refusal: return "refusal"
            }
        }
        return "error"
    }
}

/// Local-only log of model requests: `~/Library/Logs/Benson/llm-requests.jsonl` (owner-only, newest 500),
/// an in-memory ring for diagnostics, and per-model tool-call validity counts so models can be compared.
/// Nothing here leaves the Mac.
public final class LLMLatencyLog: @unchecked Sendable {
    public static let shared = LLMLatencyLog(
        persistURL: FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Logs/Benson/llm-requests.jsonl")
    )

    public struct ToolCallStats: Equatable, Sendable {
        public var valid = 0
        public var repaired = 0
        public var textOnly = 0
        public var invalid = 0
        public var total: Int { valid + repaired + textOnly + invalid }
        /// Share of calls that could be used without another round trip (valid or repaired).
        public var usableRate: Double? { total == 0 ? nil : Double(valid + repaired) / Double(total) }
    }

    public static let maxPersistedLines = 500
    private static let maxRecent = 200

    private struct State {
        var recent: [LLMRequestRecord] = []
        var toolCalls: [String: ToolCallStats] = [:]
        var persistedLinesEstimate: Int?
    }

    private let state = OSAllocatedUnfairLock(initialState: State())
    private let persistURL: URL?
    private let writeQueue = DispatchQueue(label: "com.kenveroworks.benson.llmrequests", qos: .utility)

    public init(persistURL: URL? = nil) {
        self.persistURL = persistURL
    }

    public func record(_ rec: LLMRequestRecord) {
        state.withLock { st in
            st.recent.append(rec)
            if st.recent.count > Self.maxRecent {
                st.recent.removeFirst(st.recent.count - Self.maxRecent)
            }
            if let outcome = rec.toolCall {
                var stats = st.toolCalls[rec.model.lowercased()] ?? ToolCallStats()
                switch outcome {
                case .valid: stats.valid += 1
                case .repaired: stats.repaired += 1
                case .textOnly: stats.textOnly += 1
                case .invalid: stats.invalid += 1
                }
                st.toolCalls[rec.model.lowercased()] = stats
            }
        }
        persist(rec)
    }

    public func recent(_ limit: Int = 50) -> [LLMRequestRecord] {
        state.withLock { Array($0.recent.suffix(max(0, limit))) }
    }

    public func toolCallStats(model: String) -> ToolCallStats {
        state.withLock { $0.toolCalls[model.lowercased()] ?? ToolCallStats() }
    }

    public func allToolCallStats() -> [String: ToolCallStats] {
        state.withLock { $0.toolCalls }
    }

    public func reset() {
        state.withLock { $0 = State() }
    }

    // MARK: - Formatting

    static func format(_ ms: Int?) -> String {
        guard let ms else { return "n/a" }
        return ms >= 1000 ? String(format: "%.2f s", Double(ms) / 1000.0) : "\(ms) ms"
    }

    static func kb(_ bytes: Int?) -> String {
        guard let bytes else { return "?" }
        return "\(max(0, Int((Double(bytes) / 1024.0).rounded()))) KB"
    }

    static func grouped(_ n: Int) -> String {
        let f = NumberFormatter()
        f.numberStyle = .decimal
        f.usesGroupingSeparator = true
        f.groupingSeparator = ","
        return f.string(from: NSNumber(value: n)) ?? "\(n)"
    }

    /// One activity-log line per used model request, for example:
    /// "Latency turn 1, OpenRouter anthropic/claude-haiku-5.5: prep 310 ms (screenshot 180 ms, encode 22 ms),
    ///  body 212 KB (1 image, 188 KB), reused h2, upload 120 ms, server 610 ms, first event 650 ms,
    ///  first token 1.02 s, first action 1.25 s, total 1.60 s; tokens 1,240 new + 3,100 cached, 85 out;
    ///  tool call valid (97% usable of 34)"
    public static func breakdownLine(_ r: LLMRequestRecord, stats: ToolCallStats? = nil) -> String {
        var head = "Latency"
        if let turn = r.perception?.turn { head += " turn \(turn)" }
        if r.perception?.speculative == true { head += " (early draft)" }
        head += ", \(r.provider) \(r.model)"
        if let upstream = r.upstream, upstream.lowercased() != r.provider.lowercased() { head += " via \(upstream)" }
        if r.attempt > 1 { head += " try \(r.attempt)" }

        var parts: [String] = []
        if let p = r.perception {
            var prep: [String] = []
            if let c = p.captureMs { prep.append("screenshot \(format(c))") }
            if let e = p.jpegEncodeMs { prep.append("encode \(format(e))") }
            if let reason = p.screenshotSkipped { prep.append("no screenshot: \(reason)") }
            if let dropped = p.droppedHistoryImages, dropped > 0 { prep.append("dropped \(dropped) old screenshot\(dropped == 1 ? "" : "s")") }
            if let shown = p.axShown, let total = p.axTotal, shown < total { prep.append("AX \(shown) of \(total)") }
            if p.warm == true { prep.append("warm") }
            if let perceptionMs = p.perceptionMs {
                parts.append("prep \(format(perceptionMs))" + (prep.isEmpty ? "" : " (\(prep.joined(separator: ", ")))"))
            } else if !prep.isEmpty {
                parts.append(prep.joined(separator: ", "))
            }
        }
        if let b = r.buildMs, b >= 5 { parts.append("build \(format(b))") }
        var body = "body \(kb(r.bodyBytes))"
        if let count = r.imageCount, count > 0 {
            body += " (\(count) image\(count == 1 ? "" : "s"), \(kb(r.imageBytes)))"
        }
        parts.append(body)
        if let conn = r.connection {
            var c = conn
            if let proto = r.httpProtocol { c += " \(proto)" }
            if conn == "new" {
                var setup: [String] = []
                if let t = r.connectMs { setup.append("tcp \(format(t))") }
                if let t = r.tlsMs { setup.append("tls \(format(t))") }
                if !setup.isEmpty { c += " (\(setup.joined(separator: ", ")))" }
            }
            parts.append(c)
        }
        if let u = r.uploadMs { parts.append("upload \(format(u))") }
        if let w = r.serverWaitMs { parts.append("server \(format(w))") }
        let sent = r.sentMs ?? 0
        func since(_ v: Int?) -> Int? { v.map { max(0, $0 - sent) } }
        if let e = since(r.firstEventMs), r.streaming {
            parts.append("first event \(format(e))")
        } else if let h = since(r.headersMs), r.streaming {
            parts.append("headers \(format(h))")
        }
        if let t = since(r.firstDeltaMs) { parts.append("first token \(format(t))") }
        if let a = since(r.firstActionMs) { parts.append("first action \(format(a))") }
        parts.append("total \(format(since(r.totalMs)))")

        var line = head + ": " + parts.joined(separator: ", ")
        if r.inputTokens != nil || r.outputTokens != nil {
            var tok = "tokens \(grouped(r.inputTokens ?? 0)) new"
            if let cached = r.cachedReadTokens, cached > 0 { tok += " + \(grouped(cached)) cached" }
            if let write = r.cacheWriteTokens, write > 0 { tok += " (\(grouped(write)) written to cache)" }
            tok += ", \(grouped(r.outputTokens ?? 0)) out"
            line += "; " + tok
        }
        if let outcome = r.toolCall {
            var tc = "tool call \(outcome.rawValue.replacingOccurrences(of: "_", with: " "))"
            if let repairs = r.repairs, !repairs.isEmpty { tc += " [\(repairs.joined(separator: ", "))]" }
            if let stats, stats.total >= 2, let rate = stats.usableRate {
                tc += " (\(Int((rate * 100).rounded()))% usable of \(stats.total))"
            }
            line += "; " + tc
        }
        if let err = r.error { line += "; error: \(err)" }
        return line
    }

    // MARK: - Persistence (JSON lines, owner-only)

    private func persist(_ rec: LLMRequestRecord) {
        guard let persistURL else { return }
        writeQueue.async { [weak self] in
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            encoder.outputFormatting = [.sortedKeys]
            guard let data = try? encoder.encode(rec), var line = String(data: data, encoding: .utf8) else { return }
            line += "\n"
            let fm = FileManager.default
            let dir = persistURL.deletingLastPathComponent()
            try? fm.createDirectory(at: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            let estimate: Int = self?.state.withLock { st in
                if st.persistedLinesEstimate == nil {
                    let existing = (try? String(contentsOf: persistURL, encoding: .utf8))?
                        .split(whereSeparator: \.isNewline).count ?? 0
                    st.persistedLinesEstimate = existing
                }
                st.persistedLinesEstimate = (st.persistedLinesEstimate ?? 0) + 1
                return st.persistedLinesEstimate ?? 0
            } ?? 0
            if fm.fileExists(atPath: persistURL.path), let handle = try? FileHandle(forWritingTo: persistURL) {
                _ = try? handle.seekToEnd()
                try? handle.write(contentsOf: Data(line.utf8))
                try? handle.close()
            } else {
                try? Data(line.utf8).write(to: persistURL, options: [.atomic])
            }
            try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: persistURL.path)
            // Trim in batches so the file stays small without rewriting it on every request.
            if estimate > Self.maxPersistedLines + 100,
               let all = try? String(contentsOf: persistURL, encoding: .utf8) {
                let lines = all.split(whereSeparator: \.isNewline).suffix(Self.maxPersistedLines)
                try? Data((lines.joined(separator: "\n") + "\n").utf8).write(to: persistURL, options: [.atomic])
                try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: persistURL.path)
                self?.state.withLock { $0.persistedLinesEstimate = lines.count }
            }
        }
    }
}
