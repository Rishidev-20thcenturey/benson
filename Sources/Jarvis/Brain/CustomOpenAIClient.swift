import Foundation

/// Universal OpenAI-compatible Chat Completions client (`/chat/completions`):
/// - SSE streaming tool calls (`"stream": true`) with cached per-(host, model) capability negotiation
/// - Zero-cost TLS pre-warming + cached base64 images
/// - Works out-of-the-box with OpenRouter, Google Gemini OpenAI-compat, Groq, Cerebras, & local
///   Ollama / LM Studio / MLX / oMLX servers (a saved API key is attached over plain HTTP for
///   loopback-only endpoints, e.g. `omlx serve --api-key ...` on 127.0.0.1)
public final class CustomOpenAIClient: JarvisLLMClient, @unchecked Sendable {
    public static let shared = CustomOpenAIClient()

    private struct EndpointCapabilities: Sendable {
        var forceToolChoice: Bool = true
        var includeReasoningEffort: Bool = true
        var includeThinkingToggle: Bool = true
        var supportsStreaming: Bool = true
        /// OpenRouter `reasoning: {effort: "none"}` at the Lowest effort. Dropped on its own after a 400, so a
        /// model whose reasoning is mandatory keeps a forced tool call.
        var allowsReasoningOff: Bool = true
    }

    private let session: URLSession = LLMNetworking.makeHardenedSession(requestTimeout: 35, resourceTimeout: 70)
    private let capLock = NSLock()
    private var capabilities: [String: EndpointCapabilities] = [:]

    private init() {}

    public func prewarmConnection(rawBaseURL: String?) {
        guard let url = Self.resolvedEndpointURL(from: rawBaseURL),
              url.scheme?.lowercased() == "https" else { return }
        LLMNetworking.prewarmStream(url: url)
    }

    public static func resolvedEndpointURL(from rawBaseURL: String?) -> URL? {
        let trimmed = (rawBaseURL ?? "")
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard !trimmed.isEmpty else { return nil }
        if trimmed.hasSuffix("/chat/completions") {
            return URL(string: trimmed)
        }
        return URL(string: "\(trimmed)/chat/completions")
    }

    public static func isLocalEndpoint(_ url: URL) -> Bool {
        guard let host = url.host?.lowercased() else { return false }
        return host == "localhost" || host == "127.0.0.1" || host == "::1"
    }

    public static func validateEndpointSecurity(_ url: URL) throws {
        guard let scheme = url.scheme?.lowercased(),
              let host = url.host?.trimmingCharacters(in: .whitespacesAndNewlines),
              !host.isEmpty else {
            throw LLMClientError.invalidEndpoint(url.absoluteString)
        }
        if scheme == "https" { return }
        if scheme == "http" && isLocalEndpoint(url) { return }
        throw LLMClientError.invalidEndpoint("HTTPS is required for non-local Custom endpoints to protect your API key")
    }

    /// True when the saved API key should be attached as a `Bearer` header for this endpoint.
    /// Keys are always sent over HTTPS. They are also sent over plain HTTP to loopback endpoints
    /// (localhost / 127.0.0.1 / ::1), where traffic never leaves the machine, so keyed local servers
    /// such as `omlx serve --api-key ...` (default `http://127.0.0.1:8000/v1`) authenticate.
    /// Non-local HTTP endpoints are rejected outright by `validateEndpointSecurity`, so a key can
    /// never travel in plaintext across a network. The key check in Settings follows the same rule.
    public static func shouldAttachBearerKey(_ apiKey: String, scheme: String?, isLocal: Bool) -> Bool {
        guard !apiKey.isEmpty, let scheme = scheme?.lowercased() else { return false }
        return scheme == "https" || (isLocal && scheme == "http")
    }

    /// OpenAI-compatible `/models` URL for a base URL such as `http://127.0.0.1:8000/v1`
    /// (oMLX / LM Studio / Ollama `/v1` / mlx servers). Accepts a full `/chat/completions` URL too.
    public static func modelsURL(from rawBaseURL: String?) -> URL? {
        guard let trimmed = rawBaseURL?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty else { return nil }
        let stripped = trimmed.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        let suffix = "/chat/completions"
        let base = stripped.hasSuffix(suffix) ? String(stripped.dropLast(suffix.count)) : stripped
        guard !base.isEmpty else { return nil }
        return URL(string: "\(base)/models")
    }

    public static let ollamaBaseURL = "http://localhost:11434/v1"

    /// Which server Settings' "Detect Models" should probe. A blank Base URL, or the untouched
    /// default (OpenRouter, which has its own tab and model picker), falls back to Ollama so one
    /// click still finds a local Ollama. `isFallback` means the user did not point Benson at this
    /// server, so the saved key must not be sent to it.
    public static func modelDetectionTarget(configuredBaseURL: String?) -> (baseURL: String, isFallback: Bool) {
        let trimmed = (configuredBaseURL ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty { return (ollamaBaseURL, true) }
        if let host = URL(string: trimmed)?.host?.lowercased(),
           host == "openrouter.ai" || host.hasSuffix(".openrouter.ai") {
            return (ollamaBaseURL, true)
        }
        return (trimmed, false)
    }

    /// Guidance for a 401/403 from a local endpoint, where the usual cause is a server started with
    /// an API key (oMLX `--api-key`, LM Studio, llama.cpp) and no matching key saved in Benson.
    /// Cloud endpoints get no hint: their own error body already says what is wrong, and their key
    /// may live on a different Settings tab.
    public static func authenticationFailureHint(status: Int, isLocal: Bool) -> String? {
        guard isLocal, status == 401 || status == 403 else { return nil }
        return "Authentication failed (HTTP \(status)). If this local server requires an API key (for example oMLX started with --api-key), save the matching key in Settings → Advanced → API Key."
    }

    /// Sanitized error body, plus the hint above for a 401/403 from a local endpoint.
    public static func describeHTTPFailure(status: Int, body: String, isLocal: Bool) -> String {
        guard let hint = authenticationFailureHint(status: status, isLocal: isLocal) else { return body }
        return body.isEmpty ? hint : "\(hint)\n\(body)"
    }

    private func capKey(url: URL, modelID: String) -> String {
        "\(url.host?.lowercased() ?? "")|\(modelID.lowercased())"
    }

    public func executePlan(_ payload: LLMRequestPayload) async throws -> LLMResponseResult {
        guard let endpointURL = Self.resolvedEndpointURL(from: payload.customBaseURL) else {
            throw LLMClientError.invalidEndpoint(payload.customBaseURL ?? "(empty)")
        }
        try Self.validateEndpointSecurity(endpointURL)
        let isLocal = Self.isLocalEndpoint(endpointURL)
        if !isLocal && payload.apiKey.isEmpty {
            throw LLMClientError.missingAPIKey
        }

        let clock = ContinuousClock()
        let start = clock.now
        let key = capKey(url: endpointURL, modelID: payload.modelID)
        var caps = capLock.withLock { capabilities[key] ?? EndpointCapabilities() }
        var trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "chat", streaming: false)
        var data: Data
        var status: Int
        do {
            (data, status) = try await sendRequest(
                payload: payload,
                endpointURL: endpointURL,
                forceToolChoice: caps.forceToolChoice,
                includeReasoningEffort: caps.includeReasoningEffort,
                includeThinkingToggle: caps.includeThinkingToggle,
                isLocal: isLocal,
                disableReasoning: OpenRouterReasoning.disablesReasoning(payload: payload, endpointURL: endpointURL, allowed: caps.allowsReasoningOff && caps.includeReasoningEffort),
                trace: trace
            )
            if (status == 400 || status == 422),
               OpenRouterReasoning.disablesReasoning(payload: payload, endpointURL: endpointURL, allowed: caps.allowsReasoningOff && caps.includeReasoningEffort) {
                trace.finish(error: LLMClientError.httpError(status, ""))
                caps.allowsReasoningOff = false
                capLock.withLock {
                    var c = capabilities[key] ?? EndpointCapabilities()
                    c.allowsReasoningOff = false
                    capabilities[key] = c
                }
                trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "chat", streaming: false, attempt: 2)
                (data, status) = try await sendRequest(
                    payload: payload,
                    endpointURL: endpointURL,
                    forceToolChoice: caps.forceToolChoice,
                    includeReasoningEffort: caps.includeReasoningEffort,
                    includeThinkingToggle: caps.includeThinkingToggle,
                    isLocal: isLocal,
                    disableReasoning: false,
                    trace: trace
                )
            }
        } catch {
            trace.finish(error: error)
            throw error
        }

        let finalData: Data
        if (status == 400 || status == 422) && (caps.forceToolChoice || caps.includeReasoningEffort || caps.includeThinkingToggle) {
            capLock.withLock {
                var c = capabilities[key] ?? EndpointCapabilities()
                c.forceToolChoice = false
                c.includeReasoningEffort = false
                c.includeThinkingToggle = false
                capabilities[key] = c
            }
            trace.finish(error: LLMClientError.httpError(status, ""))
            trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "chat", streaming: false, attempt: trace.record.attempt + 1)
            let retry: (data: Data, status: Int)
            do {
                retry = try await sendRequest(
                    payload: payload,
                    endpointURL: endpointURL,
                    forceToolChoice: false,
                    includeReasoningEffort: false,
                    includeThinkingToggle: false,
                    isLocal: isLocal,
                    trace: trace
                )
            } catch {
                trace.finish(error: error)
                throw error
            }
            guard (200..<300).contains(retry.status) else {
                let errText = LLMNetworking.scrubErrorBody(String(decoding: retry.data, as: UTF8.self), secretKey: payload.apiKey)
                let err = LLMClientError.httpError(retry.status, Self.describeHTTPFailure(status: retry.status, body: errText, isLocal: isLocal))
                trace.finish(error: err)
                throw err
            }
            finalData = retry.data
        } else if (200..<300).contains(status) {
            finalData = data
        } else {
            let errText = LLMNetworking.scrubErrorBody(String(decoding: data, as: UTF8.self), secretKey: payload.apiKey)
            let err = LLMClientError.httpError(status, Self.describeHTTPFailure(status: status, body: errText, isLocal: isLocal))
            trace.finish(error: err)
            throw err
        }

        let parsed: (plan: ModelPlanResponse, usage: LLMTokenUsage?, outcome: LLMToolCallOutcome, repairs: [String])
        do {
            parsed = try parseChatCompletionsResponseDetailed(
                finalData,
                modelID: payload.modelID,
                isLocalEndpoint: isLocal,
                endpointURL: endpointURL
            )
        } catch {
            trace.setToolCall(.invalid)
            trace.finish(error: error)
            throw error
        }
        trace.setUsage(parsed.usage)
        trace.setToolCall(parsed.outcome, repairs: parsed.repairs)
        if !parsed.plan.actions.isEmpty { trace.markFirstAction() }
        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        var result = LLMResponseResult(
            plan: parsed.plan,
            latencyMs: ms,
            modelUsed: payload.modelID,
            usage: parsed.usage
        )
        result.repliedWithoutTool = parsed.outcome == .textOnly
        result.trace = trace.finish()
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
        guard let endpointURL = Self.resolvedEndpointURL(from: payload.customBaseURL) else {
            throw LLMClientError.invalidEndpoint(payload.customBaseURL ?? "(empty)")
        }
        try Self.validateEndpointSecurity(endpointURL)
        let isLocal = Self.isLocalEndpoint(endpointURL)
        if !isLocal && payload.apiKey.isEmpty {
            throw LLMClientError.missingAPIKey
        }

        let key = capKey(url: endpointURL, modelID: payload.modelID)
        let caps = capLock.withLock { capabilities[key] ?? EndpointCapabilities() }
        guard caps.supportsStreaming else {
            return try await executePlan(payload)
        }

        let clock = ContinuousClock()
        let start = clock.now

        func makeStreamingRequest(for c: EndpointCapabilities, trace: LLMRequestTrace) throws -> URLRequest {
            let req = try makeURLRequest(
                payload: payload,
                endpointURL: endpointURL,
                forceToolChoice: c.forceToolChoice,
                includeReasoningEffort: c.includeReasoningEffort,
                includeThinkingToggle: c.includeThinkingToggle,
                isLocal: isLocal,
                streaming: true,
                disableReasoning: OpenRouterReasoning.disablesReasoning(
                    payload: payload,
                    endpointURL: endpointURL,
                    allowed: c.allowsReasoningOff && c.includeReasoningEffort
                )
            )
            trace.markBuilt(bodyBytes: req.httpBody?.count ?? 0, messages: payload.messages)
            return req
        }

        var activeCaps = caps
        var trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "chat", streaming: true)
        var status: Int
        var chunkStream: AsyncThrowingStream<Data, Error>
        do {
            let initialReq = try makeStreamingRequest(for: activeCaps, trace: trace)
            (status, chunkStream) = try await LLMNetworking.streamData(for: initialReq, trace: trace)
            // A model whose reasoning cannot be switched off rejects `effort: "none"`: drop only that, once.
            if (status == 400 || status == 422),
               OpenRouterReasoning.disablesReasoning(payload: payload, endpointURL: endpointURL, allowed: activeCaps.allowsReasoningOff && activeCaps.includeReasoningEffort) {
                _ = await LLMNetworking.collectErrorBody(from: chunkStream, maxBytes: 4096)
                trace.finish(error: LLMClientError.httpError(status, ""))
                activeCaps.allowsReasoningOff = false
                capLock.withLock {
                    var c = capabilities[key] ?? EndpointCapabilities()
                    c.allowsReasoningOff = false
                    capabilities[key] = c
                }
                trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "chat", streaming: true, attempt: 2)
                let retryReq = try makeStreamingRequest(for: activeCaps, trace: trace)
                (status, chunkStream) = try await LLMNetworking.streamData(for: retryReq, trace: trace)
            }
        } catch {
            trace.finish(error: error)
            throw error
        }
        if (status == 400 || status == 422) && (activeCaps.forceToolChoice || activeCaps.includeReasoningEffort || activeCaps.includeThinkingToggle) {
            _ = await LLMNetworking.collectErrorBody(from: chunkStream, maxBytes: 4096)
            trace.finish(error: LLMClientError.httpError(status, ""))
            let relaxed = EndpointCapabilities(
                forceToolChoice: false,
                includeReasoningEffort: false,
                includeThinkingToggle: false,
                supportsStreaming: true,
                allowsReasoningOff: false
            )
            capLock.withLock {
                capabilities[key] = relaxed
            }
            activeCaps = relaxed
            trace = LLMRequestTrace(payload: payload, endpointURL: endpointURL, api: "chat", streaming: true, attempt: trace.record.attempt + 1)
            do {
                let retryReq = try makeStreamingRequest(for: activeCaps, trace: trace)
                (status, chunkStream) = try await LLMNetworking.streamData(for: retryReq, trace: trace)
            } catch {
                trace.finish(error: error)
                throw error
            }
        }
        if status == 400 || status == 422 {
            _ = await LLMNetworking.collectErrorBody(from: chunkStream, maxBytes: 4096)
            trace.finish(error: LLMClientError.httpError(status, ""))
            // Stripped streaming request still rejected -> remember endpoint prefers non-streaming and retry once
            capLock.withLock {
                capabilities[key] = EndpointCapabilities(
                    forceToolChoice: false,
                    includeReasoningEffort: false,
                    includeThinkingToggle: false,
                    supportsStreaming: false,
                    allowsReasoningOff: false
                )
            }
            return try await executePlan(payload)
        }
        guard (200..<300).contains(status) else {
            let errBytes = await LLMNetworking.collectErrorBody(from: chunkStream, maxBytes: 4096)
            let errText = LLMNetworking.scrubErrorBody(String(decoding: errBytes, as: UTF8.self), secretKey: payload.apiKey)
            let err = LLMClientError.httpError(status, Self.describeHTTPFailure(status: status, body: errText, isLocal: isLocal))
            trace.finish(error: err)
            throw err
        }
        let activeTrace = trace

        var sseDecoder = SSELineDecoder()
        var scanner = StreamingActionScanner()
        var sayScanner = StreamingSayScanner()
        var ignoreScanner = StreamingIgnoreFlagScanner()
        var argBuffer = ""
        var textBuffer = ""
        var usage: LLMTokenUsage?

        func handleSSEPayload(_ data: Data) throws {
            guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                return
            }

            if let streamErr = Self.parseStreamError(from: root, secretKey: payload.apiKey) {
                throw streamErr
            }
            activeTrace.noteUpstream(in: root)

            if let u = Self.parseUsage(from: root, modelID: payload.modelID, isLocalEndpoint: isLocal, endpointURL: endpointURL) {
                usage = u
            }

            if let choices = root["choices"] as? [[String: Any]],
               let delta = choices.first?["delta"] as? [String: Any] {
                if let toolCalls = delta["tool_calls"] as? [[String: Any]] {
                    for tc in toolCalls {
                        let tcIdx = (tc["index"] as? NSNumber)?.intValue ?? 0
                        guard tcIdx == 0 else { continue }
                        if let fn = tc["function"] as? [String: Any],
                           let argChunk = fn["arguments"] as? String {
                            argBuffer += argChunk
                            if !argChunk.isEmpty { activeTrace.markFirstDelta() }
                            if let ignoreFlag = ignoreScanner.feed(argChunk) {
                                onIgnoreKnown(ignoreFlag)
                            }
                            for step in scanner.feed(argChunk) {
                                activeTrace.markFirstAction()
                                onActionReady(step)
                            }
                            let sayDelta = sayScanner.feed(argChunk)
                            if !sayDelta.isEmpty {
                                onSayDelta(sayDelta)
                            }
                        }
                    }
                }
                if let contentChunk = delta["content"] as? String {
                    if !contentChunk.isEmpty { activeTrace.markFirstDelta() }
                    textBuffer += contentChunk
                }
            }
        }

        do {
            for try await chunk in chunkStream {
                if Task.isCancelled { throw CancellationError() }
                for data in sseDecoder.feedDataPayloads(chunk) {
                    activeTrace.markFirstEvent()
                    try handleSSEPayload(data)
                }
            }
            for data in sseDecoder.finishDataPayloads() {
                try handleSSEPayload(data)
            }
        } catch {
            activeTrace.setUsage(usage)
            activeTrace.finish(error: error)
            throw error
        }
        activeTrace.setUsage(usage)

        let plan: ModelPlanResponse
        var repliedWithoutTool = false
        if !argBuffer.isEmpty {
            do {
                let decoded = try JarvisPrompts.decodePlanDetailed(from: argBuffer)
                plan = decoded.plan
                activeTrace.setToolCall(decoded.repairs.isEmpty ? .valid : .repaired, repairs: decoded.repairs)
            } catch {
                activeTrace.setToolCall(.invalid)
                activeTrace.finish(error: error)
                throw error
            }
        } else if !textBuffer.isEmpty {
            if let decoded = try? JarvisPrompts.decodePlanDetailed(from: textBuffer) {
                plan = decoded.plan
                activeTrace.setToolCall(.repaired, repairs: ["plan sent as text"] + decoded.repairs)
            } else {
                plan = ModelPlanResponse(say: textBuffer, actions: [], done: true)
                repliedWithoutTool = true
                activeTrace.setToolCall(.textOnly)
            }
        } else {
            activeTrace.finish(error: LLMClientError.invalidResponse("empty stream"))
            capLock.withLock {
                var c = capabilities[key] ?? EndpointCapabilities()
                c.supportsStreaming = false
                capabilities[key] = c
            }
            return try await executePlan(payload)
        }

        let elapsed = start.duration(to: clock.now)
        let ms = Int(Double(elapsed.components.seconds) * 1000.0 + Double(elapsed.components.attoseconds) / 1e15)

        var result = LLMResponseResult(
            plan: plan,
            latencyMs: ms,
            modelUsed: payload.modelID,
            usage: usage
        )
        result.repliedWithoutTool = repliedWithoutTool
        result.trace = activeTrace.finish()
        return result
    }

    static func parseStreamError(from root: [String: Any], secretKey: String) -> LLMClientError? {
        guard let errObj = root["error"] as? [String: Any] else { return nil }
        let rawMsg = (errObj["message"] as? String) ?? "Custom provider stream error"
        let cleanedMsg = LLMNetworking.scrubErrorBody(rawMsg, secretKey: secretKey)
        let rawType = (errObj["type"] as? String)?.lowercased() ?? ""
        let rawCodeStr = (errObj["code"] as? String)?.lowercased() ?? ""
        let rawCodeInt = (errObj["code"] as? NSNumber)?.intValue
        let lowMsg = cleanedMsg.lowercased()

        let errType: String
        if rawCodeInt == 401 || rawType == "authentication_error" || rawCodeStr == "invalid_api_key" {
            errType = "authentication_error"
        } else if rawCodeInt == 402 || rawType == "billing_error" || rawCodeStr == "insufficient_quota"
            || LLMRetryPolicy.bodySaysDoNotRetry(cleanedMsg) {
            errType = "billing_error"
        } else if rawCodeInt == 403 || rawType == "permission_error" {
            errType = "permission_error"
        } else if rawCodeInt == 429 || rawType == "rate_limit_error" || rawCodeStr.contains("rate_limit") {
            errType = "rate_limit_error"
        } else if rawCodeInt == 503 || rawCodeInt == 529 || rawType == "overloaded_error" || lowMsg.contains("overloaded") {
            errType = "overloaded_error"
        } else if rawCodeInt == 408 || rawCodeInt == 504 || rawType == "timeout_error" || rawCodeStr.contains("timeout") {
            errType = "timeout_error"
        } else if rawCodeInt == 400 || rawCodeInt == 422 || rawType == "invalid_request_error" {
            errType = "invalid_request_error"
        } else if let code = rawCodeInt, code >= 500 {
            errType = "api_error"
        } else if !rawType.isEmpty {
            errType = rawType
        } else if !rawCodeStr.isEmpty {
            errType = rawCodeStr
        } else {
            errType = "api_error"
        }
        return .serverStreamError(type: errType, message: cleanedMsg)
    }

    func makeURLRequest(
        payload: LLMRequestPayload,
        endpointURL: URL,
        forceToolChoice: Bool = true,
        includeReasoningEffort: Bool = true,
        includeThinkingToggle: Bool = true,
        isLocal: Bool = false,
        streaming: Bool = false,
        disableReasoning: Bool = false
    ) throws -> URLRequest {
        var body = buildRequestBody(
            payload,
            forceToolChoice: forceToolChoice,
            includeReasoningEffort: includeReasoningEffort,
            includeThinkingToggle: includeThinkingToggle,
            isLocal: isLocal,
            endpointURL: endpointURL,
            disableReasoning: disableReasoning
        )
        if streaming {
            body["stream"] = true
        }
        var req = URLRequest(url: endpointURL)
        req.httpMethod = "POST"
        req.assumesHTTP3Capable = (endpointURL.scheme?.lowercased() == "https")
        if Self.shouldAttachBearerKey(payload.apiKey, scheme: endpointURL.scheme, isLocal: isLocal) {
            req.setValue("Bearer \(payload.apiKey)", forHTTPHeaderField: "Authorization")
        }
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if streaming {
            req.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        }
        req.setValue(OpenRouterCatalog.appTitle, forHTTPHeaderField: "X-Title")
        req.setValue(OpenRouterCatalog.appReferer, forHTTPHeaderField: "HTTP-Referer")
        if ProviderCachePolicy.isOpenRouter(endpointURL) {
            req.setValue(ProviderCachePolicy.openRouterSessionID, forHTTPHeaderField: ProviderCachePolicy.sessionHeaderName)
        }
        req.httpBody = try LLMNetworking.serializeRequestBody(body)
        return req
    }

    private func sendRequest(
        payload: LLMRequestPayload,
        endpointURL: URL,
        forceToolChoice: Bool,
        includeReasoningEffort: Bool,
        includeThinkingToggle: Bool,
        isLocal: Bool,
        disableReasoning: Bool = false,
        trace: LLMRequestTrace? = nil
    ) async throws -> (data: Data, status: Int) {
        let req = try makeURLRequest(
            payload: payload,
            endpointURL: endpointURL,
            forceToolChoice: forceToolChoice,
            includeReasoningEffort: includeReasoningEffort,
            includeThinkingToggle: includeThinkingToggle,
            isLocal: isLocal,
            streaming: false,
            disableReasoning: disableReasoning
        )
        trace?.markBuilt(bodyBytes: req.httpBody?.count ?? 0, messages: payload.messages)

        let (data, response) = try await LLMNetworking.tracedData(session: session, for: req, trace: trace)
        LLMRetryContext.record(response: response)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        return (data, status)
    }

    /// `endpointURL` decides provider-specific additions (OpenRouter prompt-cache breakpoints); without it the
    /// body is the plain OpenAI-compatible shape that local servers expect.
    public func buildRequestBody(
        _ payload: LLMRequestPayload,
        forceToolChoice: Bool = true,
        includeReasoningEffort: Bool = true,
        includeThinkingToggle: Bool = true,
        isLocal: Bool = false,
        endpointURL: URL? = nil,
        disableReasoning: Bool = false
    ) -> [String: Any] {
        var apiMessages: [[String: Any]] = [
            [
                "role": "system",
                "content": ModelPromptProfiles.systemPrompt(payload.systemPrompt, for: payload.modelID)
            ]
        ]

        for msg in payload.messages {
            if msg.role == .assistant {
                apiMessages.append([
                    "role": "assistant",
                    "content": msg.text
                ])
            } else if let b64 = msg.resolvedImageBase64() {
                let parts: [[String: Any]] = [
                    ["type": "text", "text": msg.text],
                    [
                        "type": "image_url",
                        "image_url": [
                            "url": "data:image/jpeg;base64,\(b64)"
                        ]
                    ]
                ]
                apiMessages.append([
                    "role": "user",
                    "content": parts
                ])
            } else {
                apiMessages.append([
                    "role": "user",
                    "content": msg.text
                ])
            }
        }

        apiMessages = ProviderCachePolicy.applyChatBreakpoints(
            ProviderCachePolicy.chatBreakpoints(endpointURL: endpointURL, modelID: payload.modelID),
            to: apiMessages,
            modelID: payload.modelID
        )

        let toolChoice: Any
        if forceToolChoice {
            let fnChoice: [String: Any] = ["type": "function", "function": ["name": "execute_batch"]]
            toolChoice = fnChoice
        } else {
            toolChoice = "auto"
        }

        var body: [String: Any] = [
            "model": payload.modelID,
            "messages": apiMessages,
            "max_tokens": (payload.reasoningEffort == .high || payload.reasoningEffort == .max) ? 4096 : 2048,
            "tools": [
                [
                    "type": "function",
                    "function": [
                        "name": "execute_batch",
                        "description": ModelPromptProfiles.toolDescription(for: payload.modelID),
                        "parameters": JarvisPrompts.executeBatchJSONSchema
                    ]
                ]
            ],
            "tool_choice": toolChoice
        ]
        if includeReasoningEffort, let effort = payload.reasoningEffort.customOpenAIValue(isLocal: isLocal) {
            body["reasoning_effort"] = effort
        }
        if disableReasoning {
            body["reasoning"] = OpenRouterReasoning.offValue
        }
        if includeThinkingToggle && payload.reasoningEffort == .lowest && ModelCoordinateSpace.supportsThinkingToggle(modelID: payload.modelID) {
            body["chat_template_kwargs"] = ["enable_thinking": false]
        }
        return body
    }

    public func parseChatCompletionsResponse(
        _ data: Data,
        modelID: String,
        isLocalEndpoint: Bool = false,
        endpointURL: URL? = nil
    ) throws -> (plan: ModelPlanResponse, usage: LLMTokenUsage?) {
        let detailed = try parseChatCompletionsResponseDetailed(
            data,
            modelID: modelID,
            isLocalEndpoint: isLocalEndpoint,
            endpointURL: endpointURL
        )
        return (detailed.plan, detailed.usage)
    }

    /// Like `parseChatCompletionsResponse`, plus how the tool call arrived (for the per-model validity rate).
    func parseChatCompletionsResponseDetailed(
        _ data: Data,
        modelID: String,
        isLocalEndpoint: Bool = false,
        endpointURL: URL? = nil
    ) throws -> (plan: ModelPlanResponse, usage: LLMTokenUsage?, outcome: LLMToolCallOutcome, repairs: [String]) {
        guard let root = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let choices = root["choices"] as? [[String: Any]],
              let message = choices.first?["message"] as? [String: Any] else {
            throw LLMClientError.invalidResponse("Missing choices[0].message in Chat Completions response")
        }

        let usage = Self.parseUsage(from: root, modelID: modelID, isLocalEndpoint: isLocalEndpoint, endpointURL: endpointURL)

        if let toolCalls = message["tool_calls"] as? [[String: Any]] {
            for tc in toolCalls {
                if let fn = tc["function"] as? [String: Any] {
                    if let argStr = fn["arguments"] as? String {
                        let decoded = try JarvisPrompts.decodePlanDetailed(from: argStr)
                        return (decoded.plan, usage, decoded.repairs.isEmpty ? .valid : .repaired, decoded.repairs)
                    }
                    if let argDict = fn["arguments"] as? [String: Any] {
                        let d = try JSONSerialization.data(withJSONObject: argDict)
                        let decoded = try JarvisPrompts.decodePlanDetailed(from: d)
                        return (decoded.plan, usage, decoded.repairs.isEmpty ? .valid : .repaired, decoded.repairs)
                    }
                }
            }
        }

        if let content = message["content"] as? String, !content.isEmpty {
            if let decoded = try? JarvisPrompts.decodePlanDetailed(from: content) {
                return (decoded.plan, usage, .repaired, ["plan sent as text"] + decoded.repairs)
            }
            return (ModelPlanResponse(say: content, actions: [], done: true), usage, .textOnly, [])
        }

        throw LLMClientError.invalidResponse("No tool_calls or content found in Chat Completions response")
    }

    private static func parseUsage(
        from root: [String: Any],
        modelID: String,
        isLocalEndpoint: Bool,
        endpointURL: URL?
    ) -> LLMTokenUsage? {
        guard let u = root["usage"] as? [String: Any] else { return nil }
        let totalIn = (u["prompt_tokens"] as? NSNumber)?.intValue ?? 0
        let details = u["prompt_tokens_details"] as? [String: Any]
        let cachedRead = (details?["cached_tokens"] as? NSNumber)?.intValue ?? 0
        let cacheWrite = (details?["cache_write_tokens"] as? NSNumber)?.intValue ?? 0
        let uncachedIn = max(0, totalIn - cachedRead)
        let output = (u["completion_tokens"] as? NSNumber)?.intValue ?? 0
        let usd = LLMTokenUsage.openRouterCost(in: u, endpointURL: endpointURL) ?? JarvisPrompts.estimateCostUSD(
            modelID: modelID,
            uncachedInput: uncachedIn,
            cachedRead: cachedRead,
            output: output,
            isLocalEndpoint: isLocalEndpoint
        )
        return LLMTokenUsage(
            inputTokens: uncachedIn,
            cachedReadTokens: cachedRead,
            cacheWriteTokens: cacheWrite,
            outputTokens: output,
            estimatedUSD: usd
        )
    }
}
