import Foundation
import os

/// Anthropic Messages API client tuned for maximum speed & lowest cost:
/// - SSE streaming tool-call execution (`"stream": true`): fires `onActionReady` as each action JSON closes
/// - Zero-cost TLS 1.3 pre-warming (`prewarmConnection`) on speech onset
/// - Cached base64 images + multi-turn ephemeral prompt caching (90% cache read discount)
/// - Explicit `output_config.effort` tuning (`low` default on Haiku 5.5) with automatic `max -> high` fallback
/// - Forced `execute_batch` on routine turns; `tool_choice: auto` (so adaptive thinking can run) on stuck or deep
///   turns and always on models that reject a forced call; per-message effort so raising it keeps the cache
public final class AnthropicClient: JarvisLLMClient, @unchecked Sendable {
    public static let shared = AnthropicClient()

    /// Standard Anthropic ephemeral message-breakpoint prompt cache TTL (5 minutes).
    public nonisolated static let messageCacheTTLSeconds: TimeInterval = 300

    private static let endpointURL = URL(string: "https://api.anthropic.com/v1/messages")!
    private let session: URLSession = LLMNetworking.makeHardenedSession(requestTimeout: 30, resourceTimeout: 60)

    private init() {}

    /// Resolves the Messages API endpoint. Nil/empty targets direct Anthropic; non-empty requires HTTPS and appends `/messages` if missing.
    public static func resolvedEndpointURL(from customBaseURL: String?) -> URL? {
        let trimmed = (customBaseURL ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard !trimmed.isEmpty else { return endpointURL }
        let candidate = trimmed.hasSuffix("/messages") ? trimmed : "\(trimmed)/messages"
        guard let url = URL(string: candidate),
              url.scheme?.lowercased() == "https",
              let host = url.host?.trimmingCharacters(in: .whitespacesAndNewlines),
              !host.isEmpty else {
            return nil
        }
        return url
    }

    public func prewarmConnection(rawBaseURL: String? = nil) {
        guard let url = Self.resolvedEndpointURL(from: rawBaseURL) else { return }
        LLMNetworking.prewarmStream(url: url)
    }

    /// Per-request switches the 400 fallbacks can flip without touching the payload.
    struct RequestOptions: Sendable {
        var effortOverride: String? = nil
        /// Emit effort-only `system` messages for `ConversationMessage.effortMarker` (needs the beta header).
        var perMessageEffort: Bool = true
        /// Use `tool_choice: auto` even if the payload asked for a forced call.
        var forceAutoToolChoice: Bool = false
        /// Offer the server-side web search tool when the payload asked for it.
        var includeServerWebSearch: Bool = true
    }

    private struct RuntimeFlags {
        var perMessageEffortDisabled = false
        var serverWebSearchDisabled = false
        var forcedToolChoiceRejectedModels: Set<String> = []
    }

    /// Basic server-side web search (no dynamic filtering, so no code execution is involved).
    public static let serverWebSearchToolType = "web_search_20250305"
    public static let serverWebSearchMaxUses = 3
    /// Published price: 10 USD per 1,000 searches, on top of tokens.
    public static let serverWebSearchUSDPerSearch = 0.01

    /// True after the API refused the server-side web search tool once (for example the organization has it
    /// switched off). Later requests leave it out and the local search action is used instead.
    public static var serverWebSearchDisabled: Bool {
        get { runtimeFlags.withLock { $0.serverWebSearchDisabled } }
        set { runtimeFlags.withLock { $0.serverWebSearchDisabled = newValue } }
    }

    static func usesServerWebSearch(_ payload: LLMRequestPayload, options: RequestOptions) -> Bool {
        let isDirectAnthropic = (payload.customBaseURL?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
        return isDirectAnthropic && payload.serverWebSearch && options.includeServerWebSearch && !serverWebSearchDisabled
    }

    static func bodyRejectsServerWebSearch(_ body: String) -> Bool {
        let low = body.lowercased()
        return low.contains("web_search") || low.contains("web search")
    }

    /// Learned at runtime from 400 responses so a rejected request shape is never sent twice.
    private static let runtimeFlags = OSAllocatedUnfairLock(initialState: RuntimeFlags())

    /// True after the API rejected a per-message effort change once (for example the beta is unavailable).
    /// From then on effort changes go back to the top-level value.
    public static var perMessageEffortDisabled: Bool {
        get { runtimeFlags.withLock { $0.perMessageEffortDisabled } }
        set { runtimeFlags.withLock { $0.perMessageEffortDisabled = newValue } }
    }

    public static func modelRejectsForcedToolChoice(_ modelID: String) -> Bool {
        if TurnReasoningPolicy.rejectsForcedToolChoice(modelID: modelID) { return true }
        let key = modelID.lowercased()
        return runtimeFlags.withLock { $0.forcedToolChoiceRejectedModels.contains(key) }
    }

    static func rememberForcedToolChoiceRejected(_ modelID: String) {
        let key = modelID.lowercased()
        runtimeFlags.withLock { _ = $0.forcedToolChoiceRejectedModels.insert(key) }
    }

    static func resetRuntimeFlagsForTesting() {
        runtimeFlags.withLock { $0 = RuntimeFlags() }
    }

    /// The API says forced tool use is not supported for this model or incompatible with thinking.
    static func bodyRejectsForcedToolChoice(_ body: String) -> Bool {
        let low = body.lowercased()
        guard low.contains("tool_choice") || low.contains("forces tool use") else { return false }
        let cues = [
            "not supported",
            "may not be enabled",
            "forces tool use",
            "cannot be used",
            "incompatible",
            "only auto",
            "unsupported"
        ]
        return cues.contains { low.contains($0) }
    }

    /// True when the 400 body specifically rejects per-message effort / mid-conversation system output_config.
    static func bodyRejectsPerMessageEffort(_ body: String) -> Bool {
        let low = body.lowercased()
        return low.contains("output_config")
            || low.contains("mid-conversation")
            || low.contains("system")
            || low.contains("beta")
    }

    /// Whether this payload would emit at least one mid-conversation per-message effort system entry (`idx > 0`).
    public static func usesPerMessageEffort(_ payload: LLMRequestPayload) -> Bool {
        guard !perMessageEffortDisabled,
              TurnReasoningPolicy.supportsPerMessageEffort(modelID: payload.modelID) else {
            return false
        }
        let normalized = Self.normalizeAlternatingMessages(payload.messages)
        return normalized.enumerated().contains { idx, msg in
            idx > 0 && msg.role == .user && !(msg.effortMarker ?? "").isEmpty
        }
    }

    /// Effective effort level for the latest user turn after applying top-level effort and any active markers.
    func effectiveEffort(
        for payload: LLMRequestPayload,
        options: RequestOptions,
        normalizedMessages: [ConversationMessage]? = nil
    ) -> String {
        let top = resolvedTopLevelEffort(payload, options: options)
        let emitEffortMessages = options.perMessageEffort
            && !Self.perMessageEffortDisabled
            && TurnReasoningPolicy.supportsPerMessageEffort(modelID: payload.modelID)
        guard emitEffortMessages else { return top }
        let normalized = normalizedMessages ?? Self.normalizeAlternatingMessages(payload.messages)
        var inEffect: String? = nil
        for msg in normalized where msg.role == .user {
            if let marker = msg.effortMarker, !marker.isEmpty {
                inEffect = (options.effortOverride == "high" && marker.lowercased() == "max") ? "high" : marker
            }
        }
        return inEffect ?? top
    }

    /// Shared decision for whether `tool_choice` is `auto` instead of forced `execute_batch`.
    func resolvedAutoToolChoice(
        _ payload: LLMRequestPayload,
        options: RequestOptions,
        effortInEffect: String? = nil
    ) -> Bool {
        let activeEffort = effortInEffect ?? effectiveEffort(for: payload, options: options)
        return options.forceAutoToolChoice
            || payload.toolChoiceAuto
            || Self.usesServerWebSearch(payload, options: options)
            || Self.modelRejectsForcedToolChoice(payload.modelID)
            || TurnReasoningPolicy.effortAllowsThinking(activeEffort)
    }

    enum FallbackStep {
        case retry(RequestOptions)
        case giveUp
    }

    /// The provider stopped with `pause_turn` during server-side search and no plan was produced.
    struct ServerSearchPausedError: Error {
        let message = "Anthropic paused the turn during web search before a plan was produced"
    }

    /// Decides the next request shape after a 400, one change at a time: `auto` tool choice for models that
    /// reject a forced call, dropping rejected server web search, stepping `max` down to `high`, and only
    /// dropping per-message effort when the error body implicates it.
    func nextFallback(
        after body: String,
        payload: LLMRequestPayload,
        options: RequestOptions,
        tried: inout Set<String>
    ) -> FallbackStep {
        var next = options
        let usedAuto = resolvedAutoToolChoice(payload, options: options)
        if !usedAuto, !tried.contains("auto"), Self.bodyRejectsForcedToolChoice(body) {
            tried.insert("auto")
            Self.rememberForcedToolChoiceRejected(payload.modelID)
            next.forceAutoToolChoice = true
            return .retry(next)
        }
        if Self.usesServerWebSearch(payload, options: options), !tried.contains("search"), Self.bodyRejectsServerWebSearch(body) {
            tried.insert("search")
            next.includeServerWebSearch = false
            return .retry(next)
        }
        let top = resolvedTopLevelEffort(payload, options: options)
        let hasMaxMarker = options.perMessageEffort
            && Self.usesPerMessageEffort(payload)
            && payload.messages.contains { $0.role == .user && $0.effortMarker?.lowercased() == "max" }
        if (top == "max" || hasMaxMarker), !tried.contains("max") {
            tried.insert("max")
            next.effortOverride = "high"
            return .retry(next)
        }
        if options.perMessageEffort,
           Self.usesPerMessageEffort(payload),
           !tried.contains("perMessage"),
           Self.bodyRejectsPerMessageEffort(body) {
            tried.insert("perMessage")
            next.perMessageEffort = false
            return .retry(next)
        }
        return .giveUp
    }

    /// A request that only succeeded once per-message effort was dropped means the API will not take it:
    /// remember that so later turns skip the failed attempt.
    private func noteSuccess(options: RequestOptions, tried: Set<String>) {
        if tried.contains("perMessage"), !options.perMessageEffort {
            Self.perMessageEffortDisabled = true
        }
        if tried.contains("search"), !options.includeServerWebSearch {
            Self.serverWebSearchDisabled = true
        }
    }

    public func executePlan(_ payload: LLMRequestPayload) async throws -> LLMResponseResult {
        guard !payload.apiKey.isEmpty else { throw LLMClientError.missingAPIKey }

        let clock = ContinuousClock()
        let start = clock.now

        var options = RequestOptions()
        var tried: Set<String> = []
        var finalData = Data()
        let endpointURL = Self.resolvedEndpointURL(from: payload.customBaseURL)
        var attempt = 0
        var trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "messages", streaming: false)
        while true {
            attempt += 1
            if attempt > 1 {
                trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "messages", streaming: false, attempt: attempt)
            }
            let data: Data
            let status: Int
            do {
                (data, status) = try await sendMessagesRequest(payload: payload, options: options, trace: trace)
            } catch {
                trace.finish(error: error)
                throw error
            }
            if (200..<300).contains(status) {
                finalData = data
                noteSuccess(options: options, tried: tried)
                break
            }
            let errText = LLMNetworking.scrubErrorBody(String(decoding: data, as: UTF8.self), secretKey: payload.apiKey)
            trace.finish(error: LLMClientError.httpError(status, ""))
            if status == 400, case .retry(let next) = nextFallback(after: errText, payload: payload, options: options, tried: &tried) {
                options = next
                continue
            }
            throw LLMClientError.httpError(status, errText)
        }

        let parsed: (plan: ModelPlanResponse, usage: LLMTokenUsage?, repliedWithoutTool: Bool, serverWebSearches: Int)
        do {
            parsed = try parseMessagesAPIResponseDetailed(finalData, modelID: payload.modelID, endpointURL: endpointURL)
        } catch let pausedError as ServerSearchPausedError {
            trace.finish(error: LLMClientError.invalidResponse("paused"))
            guard Self.usesServerWebSearch(payload, options: options) else {
                throw LLMClientError.invalidResponse(pausedError.message)
            }
            var withoutSearch = options
            withoutSearch.includeServerWebSearch = false
            trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "messages", streaming: false, attempt: attempt + 1)
            let (data, status) = try await sendMessagesRequest(payload: payload, options: withoutSearch, trace: trace)
            guard (200..<300).contains(status) else {
                let errText = LLMNetworking.scrubErrorBody(String(decoding: data, as: UTF8.self), secretKey: payload.apiKey)
                trace.finish(error: LLMClientError.httpError(status, ""))
                throw LLMClientError.httpError(status, errText)
            }
            parsed = try parseMessagesAPIResponseDetailed(data, modelID: payload.modelID, endpointURL: endpointURL)
        } catch {
            trace.setToolCall(.invalid)
            trace.finish(error: error)
            throw error
        }
        trace.setUsage(parsed.usage)
        trace.setToolCall(parsed.repliedWithoutTool ? .textOnly : .valid)
        if !parsed.plan.actions.isEmpty { trace.markFirstAction() }
        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        var result = LLMResponseResult(
            plan: parsed.plan,
            latencyMs: ms,
            modelUsed: payload.modelID,
            usage: parsed.usage
        )
        result.repliedWithoutTool = parsed.repliedWithoutTool
        result.serverWebSearches = parsed.serverWebSearches
        result.trace = trace.finish()
        if parsed.serverWebSearches > 0 {
            payload.onServerSearchStarted?()
        }
        return result
    }

    public func executePlanStreaming(
        _ payload: LLMRequestPayload,
        onActionReady: @escaping @Sendable (ActionStep) -> Void
    ) async throws -> LLMResponseResult {
        try await executePlanStreaming(payload, onActionReady: onActionReady, onSayDelta: { _ in })
    }

    public func executePlanStreaming(
        _ payload: LLMRequestPayload,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void
    ) async throws -> LLMResponseResult {
        try await executePlanStreaming(payload, onActionReady: onActionReady, onSayDelta: onSayDelta, onIgnoreKnown: { _ in })
    }

    public func executePlanStreaming(
        _ payload: LLMRequestPayload,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void,
        onIgnoreKnown: @escaping @Sendable (Bool) -> Void
    ) async throws -> LLMResponseResult {
        guard !payload.apiKey.isEmpty else { throw LLMClientError.missingAPIKey }

        let clock = ContinuousClock()
        let start = clock.now

        var options = RequestOptions()
        var tried: Set<String> = []
        var attempt = 0
        while true {
            attempt += 1
            do {
                let result = try await streamMessagesRequest(
                    payload: payload,
                    options: options,
                    attempt: attempt,
                    start: start,
                    clock: clock,
                    onActionReady: onActionReady,
                    onSayDelta: onSayDelta,
                    onIgnoreKnown: onIgnoreKnown
                )
                noteSuccess(options: options, tried: tried)
                return result
            } catch LLMClientError.httpError(400, let errText) {
                // A 400 arrives before any event, so nothing has been emitted and the request is safe to reshape.
                if case .retry(let next) = nextFallback(after: errText, payload: payload, options: options, tried: &tried) {
                    options = next
                    continue
                }
                throw LLMClientError.httpError(400, errText)
            } catch let pausedError as ServerSearchPausedError {
                // A long server-side search paused the turn before the plan was written. Benson keeps no
                // provider content blocks to resume from, so the turn is redone once without the server tool
                // (the plan can still search through the local action). Nothing has been executed yet.
                guard Self.usesServerWebSearch(payload, options: options), !tried.contains("paused") else {
                    throw LLMClientError.invalidResponse(pausedError.message)
                }
                tried.insert("paused")
                options.includeServerWebSearch = false
                continue
            }
        }
    }

    func makeRequest(
        body: [String: Any],
        apiKey: String,
        customBaseURL: String? = nil,
        streaming: Bool
    ) throws -> URLRequest {
        guard let url = Self.resolvedEndpointURL(from: customBaseURL) else {
            throw LLMClientError.invalidEndpoint(customBaseURL ?? "(empty)")
        }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.assumesHTTP3Capable = true
        let isCustom = !(customBaseURL?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
        if isCustom {
            req.setValue("Bearer \(apiKey)", forHTTPHeaderField: "Authorization")
            req.setValue(OpenRouterCatalog.appTitle, forHTTPHeaderField: "X-Title")
            req.setValue(OpenRouterCatalog.appReferer, forHTTPHeaderField: "HTTP-Referer")
            // Sticky routing: keep this run's requests on the provider (Anthropic, Bedrock or Vertex) that holds
            // the prompt cache, from the first request on rather than only after a cache hit.
            if ProviderCachePolicy.isOpenRouter(url) {
                req.setValue(ProviderCachePolicy.openRouterSessionID, forHTTPHeaderField: ProviderCachePolicy.sessionHeaderName)
            }
        } else {
            req.setValue(apiKey, forHTTPHeaderField: "x-api-key")
        }
        req.setValue("2023-06-01", forHTTPHeaderField: "anthropic-version")
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if streaming {
            req.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        }
        if let beta = Self.betaHeaderValue(forBody: body) {
            req.setValue(beta, forHTTPHeaderField: "anthropic-beta")
        }
        req.httpBody = try LLMNetworking.serializeRequestBody(body)
        return req
    }

    /// Beta features a body needs: per-message effort whenever it carries an effort-only `system` message.
    public static func betaHeaderValue(forBody body: [String: Any]) -> String? {
        guard let messages = body["messages"] as? [[String: Any]] else { return nil }
        let hasEffortMessage = messages.contains { ($0["role"] as? String) == "system" && $0["output_config"] != nil }
        return hasEffortMessage ? TurnReasoningPolicy.perMessageEffortBeta : nil
    }

    private func streamMessagesRequest(
        payload: LLMRequestPayload,
        options: RequestOptions,
        attempt: Int = 1,
        start: ContinuousClock.Instant,
        clock: ContinuousClock,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void,
        onIgnoreKnown: @escaping @Sendable (Bool) -> Void
    ) async throws -> LLMResponseResult {
        let trace = LLMRequestTrace(
            payload: payload,
            endpointURL: Self.resolvedEndpointURL(from: payload.customBaseURL),
            api: "messages",
            streaming: true,
            attempt: attempt
        )
        do {
            var result = try await streamMessagesRequest(
                payload: payload,
                options: options,
                trace: trace,
                start: start,
                clock: clock,
                onActionReady: onActionReady,
                onSayDelta: onSayDelta,
                onIgnoreKnown: onIgnoreKnown
            )
            result.trace = trace.finish()
            return result
        } catch {
            trace.finish(error: error)
            throw error
        }
    }

    private func streamMessagesRequest(
        payload: LLMRequestPayload,
        options: RequestOptions,
        trace: LLMRequestTrace,
        start: ContinuousClock.Instant,
        clock: ContinuousClock,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void,
        onIgnoreKnown: @escaping @Sendable (Bool) -> Void
    ) async throws -> LLMResponseResult {
        var body = buildRequestBody(payload, options: options)
        body["stream"] = true
        let req = try makeRequest(body: body, apiKey: payload.apiKey, customBaseURL: payload.customBaseURL, streaming: true)
        trace.markBuilt(bodyBytes: req.httpBody?.count ?? 0, messages: payload.messages)

        let (status, chunkStream) = try await LLMNetworking.streamData(for: req, trace: trace)
        guard (200..<300).contains(status) else {
            let errBytes = await LLMNetworking.collectErrorBody(from: chunkStream, maxBytes: 4096)
            let errText = LLMNetworking.scrubErrorBody(String(decoding: errBytes, as: UTF8.self), secretKey: payload.apiKey)
            throw LLMClientError.httpError(status, errText)
        }

        var sseDecoder = SSELineDecoder()
        var scanner = StreamingActionScanner()
        var sayScanner = StreamingSayScanner()
        var ignoreScanner = StreamingIgnoreFlagScanner()
        var toolJSONBuffer = ""
        var activeToolBlockIndex: Int? = nil
        // Block types by index, so input for a server tool (web search) is never mistaken for the plan.
        var blockTypes: [Int: String] = [:]
        var serverSearches = 0
        var serverToolUseBlocks = 0
        var webSearchResultBlocks = 0
        var pausedTurn = false
        var textBuffer = ""
        var uncachedIn = 0
        var cacheRead = 0
        var cacheWrite = 0
        var outputTokens = 0
        var sawUsage = false
        var reportedUSD: Double?

        func handleSSEPayload(_ data: Data) throws {
            guard let event = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let eventType = event["type"] as? String else {
                return
            }

            if eventType == "message_start" { trace.noteUpstream(in: event) }
            switch eventType {
            case "message_start":
                if let message = event["message"] as? [String: Any],
                   let u = message["usage"] as? [String: Any] {
                    sawUsage = true
                    uncachedIn = (u["input_tokens"] as? NSNumber)?.intValue ?? uncachedIn
                    cacheRead = (u["cache_read_input_tokens"] as? NSNumber)?.intValue ?? cacheRead
                    cacheWrite = (u["cache_creation_input_tokens"] as? NSNumber)?.intValue ?? cacheWrite
                    outputTokens = (u["output_tokens"] as? NSNumber)?.intValue ?? outputTokens
                }

            case "content_block_start":
                if let idx = (event["index"] as? NSNumber)?.intValue,
                   let block = event["content_block"] as? [String: Any],
                   let blockType = block["type"] as? String {
                    blockTypes[idx] = blockType
                    if blockType == "tool_use", activeToolBlockIndex == nil {
                        activeToolBlockIndex = idx
                    } else if blockType == "server_tool_use" {
                        serverToolUseBlocks += 1
                        payload.onServerSearchStarted?()
                    } else if blockType == "web_search_tool_result" {
                        webSearchResultBlocks += 1
                        payload.onServerSearchStarted?()
                        // Text written before the search ("I'll look that up") is not part of the answer.
                        textBuffer = ""
                    }
                }

            case "content_block_delta":
                if let delta = event["delta"] as? [String: Any],
                   let deltaType = delta["type"] as? String {
                    let blockIdx = (event["index"] as? NSNumber)?.intValue
                    if deltaType == "input_json_delta", let partial = delta["partial_json"] as? String {
                        // Only the `execute_batch` call carries the plan. A `server_tool_use` block streams its
                        // own input (the search query) the same way and must be skipped.
                        let isPlanBlock = blockIdx.flatMap { blockTypes[$0] }.map { $0 == "tool_use" } ?? true
                        if isPlanBlock && (activeToolBlockIndex == nil || blockIdx == nil || blockIdx == activeToolBlockIndex) {
                            toolJSONBuffer += partial
                            if !partial.isEmpty { trace.markFirstDelta() }
                            // Report `ignore` before any action in the same fragment is released.
                            if let ignoreFlag = ignoreScanner.feed(partial) {
                                onIgnoreKnown(ignoreFlag)
                            }
                            for step in scanner.feed(partial) {
                                trace.markFirstAction()
                                onActionReady(step)
                            }
                            let sayDelta = sayScanner.feed(partial)
                            if !sayDelta.isEmpty {
                                onSayDelta(sayDelta)
                            }
                        }
                    } else if deltaType == "text_delta", let txt = delta["text"] as? String {
                        if !txt.isEmpty { trace.markFirstDelta() }
                        textBuffer += txt
                    }
                }

            case "message_delta":
                if let u = event["usage"] as? [String: Any] {
                    sawUsage = true
                    // Only a completed message's usage can represent the full charge.
                    reportedUSD = LLMTokenUsage.openRouterCost(in: u, endpointURL: req.url)
                    if let inp = (u["input_tokens"] as? NSNumber)?.intValue {
                        uncachedIn = inp
                    }
                    if let cr = (u["cache_read_input_tokens"] as? NSNumber)?.intValue {
                        cacheRead = cr
                    }
                    if let cw = (u["cache_creation_input_tokens"] as? NSNumber)?.intValue {
                        cacheWrite = cw
                    }
                    if let out = (u["output_tokens"] as? NSNumber)?.intValue {
                        outputTokens = out
                    }
                    if let serverUse = u["server_tool_use"] as? [String: Any],
                       let searches = (serverUse["web_search_requests"] as? NSNumber)?.intValue {
                        serverSearches = searches
                    }
                }
                if let delta = event["delta"] as? [String: Any] {
                    let stopReason = delta["stop_reason"] as? String
                    if stopReason == "pause_turn" {
                        pausedTurn = true
                    }
                    if stopReason == "max_tokens" {
                        throw LLMClientError.invalidResponse("Anthropic response truncated at max_tokens")
                    }
                    if stopReason == "refusal" {
                        let details = (delta["stop_details"] as? [String: Any]) ?? (event["stop_details"] as? [String: Any])
                        throw LLMClientError.refusal(Self.refusalExplanation(from: details))
                    }
                }

            case "error":
                let errDict = event["error"] as? [String: Any]
                let errType = (errDict?["type"] as? String) ?? "api_error"
                let msg = (errDict?["message"] as? String) ?? "Anthropic stream error"
                throw LLMClientError.serverStreamError(
                    type: errType,
                    message: LLMNetworking.scrubErrorBody(msg, secretKey: payload.apiKey)
                )

            default:
                break
            }
        }

        for try await chunk in chunkStream {
            if Task.isCancelled { throw CancellationError() }
            for data in sseDecoder.feedDataPayloads(chunk) {
                trace.markFirstEvent()
                try handleSSEPayload(data)
            }
        }
        for data in sseDecoder.finishDataPayloads() {
            try handleSSEPayload(data)
        }

        // A paused turn with no plan cannot be resumed here: let the caller redo it without server search.
        if pausedTurn && toolJSONBuffer.isEmpty {
            throw ServerSearchPausedError()
        }

        // Under `tool_choice: auto` the model may answer in text with no tool call: surface that to the caller
        // instead of treating it as a crash, so the loop can nudge once or accept it as the final reply.
        let plan: ModelPlanResponse
        var repliedWithoutTool = false
        if !toolJSONBuffer.isEmpty {
            do {
                let decoded = try JarvisPrompts.decodePlanDetailed(from: toolJSONBuffer)
                plan = decoded.plan
                trace.setToolCall(decoded.repairs.isEmpty ? .valid : .repaired, repairs: decoded.repairs)
            } catch {
                trace.setToolCall(.invalid)
                throw error
            }
        } else if !textBuffer.isEmpty {
            if let decoded = try? JarvisPrompts.decodePlanDetailed(from: textBuffer) {
                plan = decoded.plan
                trace.setToolCall(.repaired, repairs: ["plan sent as text"] + decoded.repairs)
            } else {
                plan = ModelPlanResponse(say: textBuffer, actions: [], done: true)
                repliedWithoutTool = true
                trace.setToolCall(.textOnly)
            }
        } else {
            throw LLMClientError.invalidResponse("Empty Anthropic streaming response")
        }
        let totalSearches = max(serverSearches, max(serverToolUseBlocks, webSearchResultBlocks))
        let usage: LLMTokenUsage? = sawUsage ? LLMTokenUsage(
            inputTokens: uncachedIn + cacheWrite,
            cachedReadTokens: cacheRead,
            cacheWriteTokens: cacheWrite,
            outputTokens: outputTokens,
            estimatedUSD: reportedUSD ?? JarvisPrompts.estimateCostUSD(
                modelID: payload.modelID,
                uncachedInput: uncachedIn,
                cachedRead: cacheRead,
                cacheWrite: cacheWrite,
                output: outputTokens
            ) + Double(totalSearches) * Self.serverWebSearchUSDPerSearch
        ) : nil

        trace.setUsage(usage)
        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        var result = LLMResponseResult(
            plan: plan,
            latencyMs: ms,
            modelUsed: payload.modelID,
            usage: usage
        )
        result.repliedWithoutTool = repliedWithoutTool
        result.serverWebSearches = totalSearches
        return result
    }

    static func refusalExplanation(from details: [String: Any]?) -> String {
        if let explanation = details?["explanation"] as? String, !explanation.isEmpty {
            return explanation
        }
        if let category = details?["category"] as? String, !category.isEmpty {
            return "Category: \(category)."
        }
        return ""
    }

    private func sendMessagesRequest(
        payload: LLMRequestPayload,
        options: RequestOptions,
        trace: LLMRequestTrace? = nil
    ) async throws -> (data: Data, status: Int) {
        let body = buildRequestBody(payload, options: options)
        let req = try makeRequest(body: body, apiKey: payload.apiKey, customBaseURL: payload.customBaseURL, streaming: false)
        trace?.markBuilt(bodyBytes: req.httpBody?.count ?? 0, messages: payload.messages)
        let (data, response) = try await LLMNetworking.tracedData(session: session, for: req, trace: trace)
        LLMRetryContext.record(response: response)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        return (data, status)
    }

    /// `execute_batch` always comes first so its cached definition is unaffected by the optional search tool.
    static func toolsArray(offerServerSearch: Bool, modelID: String = "") -> [[String: Any]] {
        var tools: [[String: Any]] = [
            [
                "name": "execute_batch",
                "description": ModelPromptProfiles.toolDescription(for: modelID),
                "input_schema": JarvisPrompts.executeBatchJSONSchema
            ]
        ]
        if offerServerSearch {
            tools.append([
                "type": serverWebSearchToolType,
                "name": "web_search",
                "max_uses": serverWebSearchMaxUses
            ])
        }
        return tools
    }

    /// Top-level `output_config.effort` for this request. With per-message effort available it is the first
    /// message's marker if set, else the session's constant base level; otherwise this turn's tier mapping.
    func resolvedTopLevelEffort(_ payload: LLMRequestPayload, options: RequestOptions) -> String {
        if let override = options.effortOverride { return override }
        let perMessageAvailable = options.perMessageEffort
            && !Self.perMessageEffortDisabled
            && TurnReasoningPolicy.supportsPerMessageEffort(modelID: payload.modelID)
        if perMessageAvailable {
            let normalized = Self.normalizeAlternatingMessages(payload.messages)
            if let first = normalized.first, first.role == .user, let marker = first.effortMarker, !marker.isEmpty {
                return marker
            }
            if let base = payload.topLevelEffortToken, !base.isEmpty {
                return base
            }
        }
        return payload.reasoningEffort.anthropicValue(modelID: payload.modelID, tier: payload.tier)
    }

    public func buildRequestBody(_ payload: LLMRequestPayload, effortOverride: String? = nil) -> [String: Any] {
        buildRequestBody(payload, options: RequestOptions(effortOverride: effortOverride))
    }

    func buildRequestBody(_ payload: LLMRequestPayload, options: RequestOptions) -> [String: Any] {
        let normalized = Self.normalizeAlternatingMessages(payload.messages)
        let cacheIdx = normalized.isEmpty ? -1 : normalized.count - 1
        let emitEffortMessages = options.perMessageEffort
            && !Self.perMessageEffortDisabled
            && TurnReasoningPolicy.supportsPerMessageEffort(modelID: payload.modelID)
        var effortInEffect: String? = nil

        var apiMessages: [[String: Any]] = []
        apiMessages.reserveCapacity(normalized.count)

        for (idx, msg) in normalized.enumerated() {
            // Per-message effort: emit an effort-only system message BEFORE `msg` only when `idx > 0`,
            // so `messages` always starts and ends with `user`. If `idx == 0` has a marker, it is applied
            // to top-level `output_config.effort` instead.
            if emitEffortMessages, msg.role == .user, let marker = msg.effortMarker, !marker.isEmpty {
                let effectiveMarker = (options.effortOverride == "high" && marker.lowercased() == "max") ? "high" : marker
                if idx > 0 {
                    apiMessages.append([
                        "role": "system",
                        "content": [[String: Any]](),
                        "output_config": ["effort": effectiveMarker]
                    ])
                }
                effortInEffect = effectiveMarker
            }

            // Order user blocks strictly as [text, image] so text prefixes cache cleanly across turns
            var blocks: [[String: Any]] = [
                [
                    "type": "text",
                    "text": msg.text
                ]
            ]
            if let b64 = msg.resolvedImageBase64() {
                blocks.append([
                    "type": "image",
                    "source": [
                        "type": "base64",
                        "media_type": "image/jpeg",
                        "data": b64
                    ]
                ])
            }
            if idx == cacheIdx {
                blocks[blocks.count - 1]["cache_control"] = ["type": "ephemeral"]
            }
            apiMessages.append([
                "role": msg.role.rawValue,
                "content": blocks
            ])
        }

        let effort = resolvedTopLevelEffort(payload, options: options)
        // Never force the tool on a model that rejects it. `auto` also lets adaptive thinking run, so it is
        // used whenever the turn asked for it and whenever the effort in effect is Medium or higher: a user
        // who configured Medium, High or Max wants the thinking that a forced call would skip.
        // The server-side web search tool can only be called when the tool is not forced.
        let offerServerSearch = Self.usesServerWebSearch(payload, options: options)
        let activeEffort = effortInEffect ?? effort
        let autoToolChoice = resolvedAutoToolChoice(payload, options: options, effortInEffect: activeEffort)
        let maxTokens = TurnReasoningPolicy.anthropicMaxTokens(
            effort: activeEffort,
            thinkingPossible: autoToolChoice
        )
        let toolChoice: [String: Any] = autoToolChoice
            ? ["type": "auto", "disable_parallel_tool_use": true]
            : ["type": "tool", "name": "execute_batch", "disable_parallel_tool_use": true]

        return [
            "model": payload.modelID,
            "max_tokens": maxTokens,
            "output_config": [
                "effort": effort
            ],
            "system": [
                [
                    "type": "text",
                    "text": ModelPromptProfiles.systemPrompt(payload.systemPrompt, for: payload.modelID),
                    "cache_control": ["type": "ephemeral", "ttl": "1h"]
                ]
            ],
            "tools": Self.toolsArray(offerServerSearch: offerServerSearch, modelID: payload.modelID),
            "tool_choice": toolChoice,
            "messages": apiMessages
        ]
    }

    /// Anthropic requires strictly alternating user/assistant messages starting with `user`.
    private static func normalizeAlternatingMessages(_ input: [ConversationMessage]) -> [ConversationMessage] {
        var result: [ConversationMessage] = []
        for msg in input {
            if result.isEmpty && msg.role == .assistant {
                continue
            }
            if let last = result.last, last.role == msg.role {
                var merged = last
                merged.text = last.text + "\n\n" + msg.text
                if msg.hasImage {
                    merged.imageJPEG = msg.imageJPEG
                    merged.imageBase64 = msg.imageBase64
                    merged.imageWidth = msg.imageWidth
                    merged.imageHeight = msg.imageHeight
                }
                merged.effortMarker = msg.effortMarker ?? last.effortMarker
                result[result.count - 1] = merged
            } else {
                result.append(msg)
            }
        }
        if result.isEmpty {
            result.append(ConversationMessage(role: .user, text: "Ready."))
        }
        return result
    }

    public func parseMessagesAPIOutput(_ data: Data) throws -> ModelPlanResponse {
        try parseMessagesAPIResponse(data, modelID: "claude-haiku-5-5").plan
    }

    public func parseMessagesAPIResponse(_ data: Data, modelID: String) throws -> (plan: ModelPlanResponse, usage: LLMTokenUsage?) {
        let detailed = try parseMessagesAPIResponseDetailed(data, modelID: modelID)
        return (detailed.plan, detailed.usage)
    }

    func parseMessagesAPIResponseDetailed(
        _ data: Data,
        modelID: String,
        endpointURL: URL? = nil
    ) throws -> (plan: ModelPlanResponse, usage: LLMTokenUsage?, repliedWithoutTool: Bool, serverWebSearches: Int) {
        guard let root = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw LLMClientError.invalidResponse("Missing content blocks in Anthropic response")
        }
        // A refusal is a normal 200 response, not an error status.
        if (root["stop_reason"] as? String) == "refusal" {
            throw LLMClientError.refusal(Self.refusalExplanation(from: root["stop_details"] as? [String: Any]))
        }
        guard let content = root["content"] as? [[String: Any]] else {
            throw LLMClientError.invalidResponse("Missing content blocks in Anthropic response")
        }

        let usageSearches = (((root["usage"] as? [String: Any])?["server_tool_use"] as? [String: Any])?["web_search_requests"] as? NSNumber)?.intValue ?? 0
        let serverToolBlocks = content.filter { ($0["type"] as? String) == "server_tool_use" }.count
        let searchResultBlocks = content.filter { ($0["type"] as? String) == "web_search_tool_result" }.count
        let serverWebSearches = max(usageSearches, max(serverToolBlocks, searchResultBlocks))

        let usage = Self.parseUsage(from: root, modelID: modelID, serverWebSearches: serverWebSearches, endpointURL: endpointURL)

        for block in content {
            if (block["type"] as? String) == "tool_use",
               let inputObj = block["input"] {
                let inputData = try JSONSerialization.data(withJSONObject: inputObj)
                let plan = try JarvisPrompts.decodePlan(from: inputData)
                return (plan, usage, false, serverWebSearches)
            }
        }

        // Thinking blocks are skipped: only a tool call or text carries the plan. With server-side search the
        // answer is the text after the last search result (text before it is the "I'll look that up" preamble).
        let lastResultIndex = content.lastIndex { ($0["type"] as? String) == "web_search_tool_result" }
        let answerBlocks = lastResultIndex.map { Array(content[($0 + 1)...]) } ?? content
        let answerText = answerBlocks
            .filter { ($0["type"] as? String) == "text" }
            .compactMap { $0["text"] as? String }
            .joined()
        if !answerText.isEmpty {
            if let decoded = try? JarvisPrompts.decodePlan(from: answerText) {
                return (decoded, usage, false, serverWebSearches)
            }
            return (ModelPlanResponse(say: answerText, actions: [], done: true), usage, true, serverWebSearches)
        }
        if (root["stop_reason"] as? String) == "pause_turn" {
            throw ServerSearchPausedError()
        }

        if (root["stop_reason"] as? String) == "max_tokens" {
            throw LLMClientError.invalidResponse("Anthropic response truncated at max_tokens")
        }
        throw LLMClientError.invalidResponse("No tool_use or text block found")
    }

    private static func parseUsage(from root: [String: Any], modelID: String, serverWebSearches: Int, endpointURL: URL?) -> LLMTokenUsage? {
        guard let u = root["usage"] as? [String: Any] else { return nil }
        let uncachedIn = (u["input_tokens"] as? NSNumber)?.intValue ?? 0
        let cacheRead = (u["cache_read_input_tokens"] as? NSNumber)?.intValue ?? 0
        let cacheWrite = (u["cache_creation_input_tokens"] as? NSNumber)?.intValue ?? 0
        let output = (u["output_tokens"] as? NSNumber)?.intValue ?? 0
        let usageSearches = ((u["server_tool_use"] as? [String: Any])?["web_search_requests"] as? NSNumber)?.intValue ?? 0
        let searches = max(usageSearches, serverWebSearches)
        let usd = LLMTokenUsage.openRouterCost(in: u, endpointURL: endpointURL) ?? JarvisPrompts.estimateCostUSD(
            modelID: modelID,
            uncachedInput: uncachedIn,
            cachedRead: cacheRead,
            cacheWrite: cacheWrite,
            output: output
        ) + Double(searches) * serverWebSearchUSDPerSearch
        return LLMTokenUsage(
            inputTokens: uncachedIn + cacheWrite,
            cachedReadTokens: cacheRead,
            cacheWriteTokens: cacheWrite,
            outputTokens: output,
            estimatedUSD: usd
        )
    }
}
