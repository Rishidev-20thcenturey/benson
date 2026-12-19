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

    public func prewarmConnection() {
        LLMNetworking.prewarmStream(url: Self.endpointURL)
    }

    /// Per-request switches the 400 fallbacks can flip without touching the payload.
    struct RequestOptions: Sendable {
        var effortOverride: String? = nil
        /// Emit effort-only `system` messages for `ConversationMessage.effortMarker` (needs the beta header).
        var perMessageEffort: Bool = true
        /// Use `tool_choice: auto` even if the payload asked for a forced call.
        var forceAutoToolChoice: Bool = false
    }

    private struct RuntimeFlags {
        var perMessageEffortDisabled = false
        var forcedToolChoiceRejectedModels: Set<String> = []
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

    /// The API says forced tool use is not supported for this model.
    static func bodyRejectsForcedToolChoice(_ body: String) -> Bool {
        let low = body.lowercased()
        return low.contains("tool_choice") && low.contains("not supported")
    }

    /// Whether this payload would be sent with per-message effort messages.
    public static func usesPerMessageEffort(_ payload: LLMRequestPayload) -> Bool {
        guard !perMessageEffortDisabled,
              TurnReasoningPolicy.supportsPerMessageEffort(modelID: payload.modelID) else {
            return false
        }
        return payload.messages.contains { $0.role == .user && !($0.effortMarker ?? "").isEmpty }
    }

    enum FallbackStep {
        case retry(RequestOptions)
        case giveUp
    }

    /// Decides the next request shape after a 400, one change at a time: `auto` tool choice for models that
    /// reject a forced call, then top-level effort instead of per-message effort, then `high` instead of `max`.
    func nextFallback(
        after body: String,
        payload: LLMRequestPayload,
        options: RequestOptions,
        tried: inout Set<String>
    ) -> FallbackStep {
        var next = options
        let usedAuto = options.forceAutoToolChoice || payload.toolChoiceAuto || Self.modelRejectsForcedToolChoice(payload.modelID)
        if !usedAuto, !tried.contains("auto"), Self.bodyRejectsForcedToolChoice(body) {
            tried.insert("auto")
            Self.rememberForcedToolChoiceRejected(payload.modelID)
            next.forceAutoToolChoice = true
            return .retry(next)
        }
        if options.perMessageEffort, Self.usesPerMessageEffort(payload), !tried.contains("perMessage") {
            tried.insert("perMessage")
            next.perMessageEffort = false
            return .retry(next)
        }
        let top = resolvedTopLevelEffort(payload, options: options)
        if top == "max", !tried.contains("max") {
            tried.insert("max")
            next.effortOverride = "high"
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
    }

    public func executePlan(_ payload: LLMRequestPayload) async throws -> LLMResponseResult {
        guard !payload.apiKey.isEmpty else { throw LLMClientError.missingAPIKey }

        let clock = ContinuousClock()
        let start = clock.now

        var options = RequestOptions()
        var tried: Set<String> = []
        var finalData = Data()
        while true {
            let (data, status) = try await sendMessagesRequest(payload: payload, options: options)
            if (200..<300).contains(status) {
                finalData = data
                noteSuccess(options: options, tried: tried)
                break
            }
            let errText = LLMNetworking.scrubErrorBody(String(decoding: data, as: UTF8.self), secretKey: payload.apiKey)
            if status == 400, case .retry(let next) = nextFallback(after: errText, payload: payload, options: options, tried: &tried) {
                options = next
                continue
            }
            throw LLMClientError.httpError(status, errText)
        }

        let parsed = try parseMessagesAPIResponseDetailed(finalData, modelID: payload.modelID)
        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        var result = LLMResponseResult(
            plan: parsed.plan,
            latencyMs: ms,
            modelUsed: payload.modelID,
            usage: parsed.usage
        )
        result.repliedWithoutTool = parsed.repliedWithoutTool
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
        while true {
            do {
                let result = try await streamMessagesRequest(
                    payload: payload,
                    options: options,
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
            }
        }
    }

    private func makeRequest(body: [String: Any], apiKey: String, streaming: Bool) throws -> URLRequest {
        var req = URLRequest(url: Self.endpointURL)
        req.httpMethod = "POST"
        req.assumesHTTP3Capable = true
        req.setValue(apiKey, forHTTPHeaderField: "x-api-key")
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
        start: ContinuousClock.Instant,
        clock: ContinuousClock,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void,
        onIgnoreKnown: @escaping @Sendable (Bool) -> Void
    ) async throws -> LLMResponseResult {
        var body = buildRequestBody(payload, options: options)
        body["stream"] = true
        let req = try makeRequest(body: body, apiKey: payload.apiKey, streaming: true)

        let (status, chunkStream) = try await LLMNetworking.streamData(for: req)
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
        var textBuffer = ""
        var uncachedIn = 0
        var cacheRead = 0
        var cacheWrite = 0
        var outputTokens = 0
        var sawUsage = false

        func handleSSEPayload(_ data: Data) throws {
            guard let event = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let eventType = event["type"] as? String else {
                return
            }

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
                if activeToolBlockIndex == nil,
                   let idx = (event["index"] as? NSNumber)?.intValue,
                   let block = event["content_block"] as? [String: Any],
                   (block["type"] as? String) == "tool_use" {
                    activeToolBlockIndex = idx
                }

            case "content_block_delta":
                if let delta = event["delta"] as? [String: Any],
                   let deltaType = delta["type"] as? String {
                    let blockIdx = (event["index"] as? NSNumber)?.intValue
                    if deltaType == "input_json_delta", let partial = delta["partial_json"] as? String {
                        if activeToolBlockIndex == nil || blockIdx == nil || blockIdx == activeToolBlockIndex {
                            toolJSONBuffer += partial
                            // Report `ignore` before any action in the same fragment is released.
                            if let ignoreFlag = ignoreScanner.feed(partial) {
                                onIgnoreKnown(ignoreFlag)
                            }
                            for step in scanner.feed(partial) {
                                onActionReady(step)
                            }
                            let sayDelta = sayScanner.feed(partial)
                            if !sayDelta.isEmpty {
                                onSayDelta(sayDelta)
                            }
                        }
                    } else if deltaType == "text_delta", let txt = delta["text"] as? String {
                        textBuffer += txt
                    }
                }

            case "message_delta":
                if let u = event["usage"] as? [String: Any] {
                    sawUsage = true
                    if let out = (u["output_tokens"] as? NSNumber)?.intValue {
                        outputTokens = out
                    }
                }
                if let delta = event["delta"] as? [String: Any] {
                    let stopReason = delta["stop_reason"] as? String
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
                try handleSSEPayload(data)
            }
        }
        for data in sseDecoder.finishDataPayloads() {
            try handleSSEPayload(data)
        }

        // Under `tool_choice: auto` the model may answer in text with no tool call: surface that to the caller
        // instead of treating it as a crash, so the loop can nudge once or accept it as the final reply.
        let plan: ModelPlanResponse
        var repliedWithoutTool = false
        if !toolJSONBuffer.isEmpty {
            plan = try JarvisPrompts.decodePlan(from: toolJSONBuffer)
        } else if !textBuffer.isEmpty {
            if let decoded = try? JarvisPrompts.decodePlan(from: textBuffer) {
                plan = decoded
            } else {
                plan = ModelPlanResponse(say: textBuffer, actions: [], done: true)
                repliedWithoutTool = true
            }
        } else {
            throw LLMClientError.invalidResponse("Empty Anthropic streaming response")
        }

        let usage: LLMTokenUsage? = sawUsage ? LLMTokenUsage(
            inputTokens: uncachedIn + cacheWrite,
            cachedReadTokens: cacheRead,
            cacheWriteTokens: cacheWrite,
            outputTokens: outputTokens,
            estimatedUSD: JarvisPrompts.estimateCostUSD(
                modelID: payload.modelID,
                uncachedInput: uncachedIn,
                cachedRead: cacheRead,
                cacheWrite: cacheWrite,
                output: outputTokens
            )
        ) : nil

        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        var result = LLMResponseResult(
            plan: plan,
            latencyMs: ms,
            modelUsed: payload.modelID,
            usage: usage
        )
        result.repliedWithoutTool = repliedWithoutTool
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
        options: RequestOptions
    ) async throws -> (data: Data, status: Int) {
        let body = buildRequestBody(payload, options: options)
        let req = try makeRequest(body: body, apiKey: payload.apiKey, streaming: false)
        let (data, response) = try await session.data(for: req)
        LLMRetryContext.record(response: response)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        return (data, status)
    }

    /// Top-level `output_config.effort` for this request. With per-message effort available it is the session's
    /// constant base level; otherwise it is this turn's level from the tier mapping.
    func resolvedTopLevelEffort(_ payload: LLMRequestPayload, options: RequestOptions) -> String {
        if let override = options.effortOverride { return override }
        let perMessageAvailable = options.perMessageEffort
            && !Self.perMessageEffortDisabled
            && TurnReasoningPolicy.supportsPerMessageEffort(modelID: payload.modelID)
        if perMessageAvailable, let base = payload.topLevelEffortToken, !base.isEmpty {
            return base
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
            // Per-message effort: an effort-only system message right after the user turn it applies from.
            // It stays at the same position on every later request, so the cached prefix is unchanged.
            if emitEffortMessages, msg.role == .user, let marker = msg.effortMarker, !marker.isEmpty {
                apiMessages.append([
                    "role": "system",
                    "content": [[String: Any]](),
                    "output_config": ["effort": marker]
                ])
                effortInEffect = marker
            }
        }

        let effort = resolvedTopLevelEffort(payload, options: options)
        // Never force the tool on a model that rejects it. `auto` also lets adaptive thinking run, so it is
        // used whenever the turn asked for it and whenever the effort in effect is Medium or higher: a user
        // who configured Medium, High or Max wants the thinking that a forced call would skip.
        let autoToolChoice = options.forceAutoToolChoice
            || payload.toolChoiceAuto
            || Self.modelRejectsForcedToolChoice(payload.modelID)
            || TurnReasoningPolicy.effortAllowsThinking(effortInEffect ?? effort)
        let maxTokens = TurnReasoningPolicy.anthropicMaxTokens(
            effort: effortInEffect ?? effort,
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
                    "text": payload.systemPrompt,
                    "cache_control": ["type": "ephemeral", "ttl": "1h"]
                ]
            ],
            "tools": [
                [
                    "name": "execute_batch",
                    "description": "Execute batched macOS/web actions, draw on screen, and reply concisely when done.",
                    "input_schema": JarvisPrompts.executeBatchJSONSchema
                ]
            ],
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
        modelID: String
    ) throws -> (plan: ModelPlanResponse, usage: LLMTokenUsage?, repliedWithoutTool: Bool) {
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

        let usage = Self.parseUsage(from: root, modelID: modelID)

        for block in content {
            if (block["type"] as? String) == "tool_use",
               let inputObj = block["input"] {
                let inputData = try JSONSerialization.data(withJSONObject: inputObj)
                let plan = try JarvisPrompts.decodePlan(from: inputData)
                return (plan, usage, false)
            }
        }

        // Thinking blocks are skipped: only a tool call or text carries the plan.
        for block in content {
            if (block["type"] as? String) == "text",
               let txt = block["text"] as? String, !txt.isEmpty {
                if let decoded = try? JarvisPrompts.decodePlan(from: txt) {
                    return (decoded, usage, false)
                }
                return (ModelPlanResponse(say: txt, actions: [], done: true), usage, true)
            }
        }

        if (root["stop_reason"] as? String) == "max_tokens" {
            throw LLMClientError.invalidResponse("Anthropic response truncated at max_tokens")
        }
        throw LLMClientError.invalidResponse("No tool_use or text block found")
    }

    private static func parseUsage(from root: [String: Any], modelID: String) -> LLMTokenUsage? {
        guard let u = root["usage"] as? [String: Any] else { return nil }
        let uncachedIn = (u["input_tokens"] as? NSNumber)?.intValue ?? 0
        let cacheRead = (u["cache_read_input_tokens"] as? NSNumber)?.intValue ?? 0
        let cacheWrite = (u["cache_creation_input_tokens"] as? NSNumber)?.intValue ?? 0
        let output = (u["output_tokens"] as? NSNumber)?.intValue ?? 0
        let usd = JarvisPrompts.estimateCostUSD(
            modelID: modelID,
            uncachedInput: uncachedIn,
            cachedRead: cacheRead,
            cacheWrite: cacheWrite,
            output: output
        )
        return LLMTokenUsage(
            inputTokens: uncachedIn + cacheWrite,
            cachedReadTokens: cacheRead,
            cacheWriteTokens: cacheWrite,
            outputTokens: output,
            estimatedUSD: usd
        )
    }
}
