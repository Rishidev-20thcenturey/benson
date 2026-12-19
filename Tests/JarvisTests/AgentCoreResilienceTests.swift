import Foundation
import os
import XCTest
@testable import JarvisCore

/// Scripted provider client: each call pops the next outcome. Runs fully offline.
private final class ScriptedClient: JarvisLLMClient, @unchecked Sendable {
    enum Outcome {
        case fail(Error)
        case succeed(model: String)
        /// Emit one action through the streaming callback, then fail.
        case emitThenFail(Error)
        /// Emit the ignore flag through the streaming callback, then fail.
        case emitIgnoreThenFail(Bool, Error)
    }

    private let lock = OSAllocatedUnfairLock(initialState: [Outcome]())
    private let calls = OSAllocatedUnfairLock(initialState: 0)
    private let payloads = OSAllocatedUnfairLock(initialState: [LLMRequestPayload]())

    init(_ outcomes: [Outcome]) {
        lock.withLock { $0 = outcomes }
    }

    var callCount: Int { calls.withLock { $0 } }
    var lastPayload: LLMRequestPayload? { payloads.withLock { $0.last } }

    private func next() -> Outcome {
        calls.withLock { $0 += 1 }
        return lock.withLock { $0.isEmpty ? .succeed(model: "exhausted") : $0.removeFirst() }
    }

    func executePlan(_ payload: LLMRequestPayload) async throws -> LLMResponseResult {
        payloads.withLock { $0.append(payload) }
        switch next() {
        case .fail(let error), .emitThenFail(let error), .emitIgnoreThenFail(_, let error):
            throw error
        case .succeed(let model):
            return LLMResponseResult(plan: ModelPlanResponse(), latencyMs: 1, modelUsed: model)
        }
    }

    func executePlanStreaming(
        _ payload: LLMRequestPayload,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void
    ) async throws -> LLMResponseResult {
        try await executePlanStreaming(
            payload,
            onActionReady: onActionReady,
            onSayDelta: onSayDelta,
            onIgnoreKnown: { _ in }
        )
    }

    func executePlanStreaming(
        _ payload: LLMRequestPayload,
        onActionReady: @escaping @Sendable (ActionStep) -> Void,
        onSayDelta: @escaping @Sendable (String) -> Void,
        onIgnoreKnown: @escaping @Sendable (Bool) -> Void
    ) async throws -> LLMResponseResult {
        payloads.withLock { $0.append(payload) }
        switch next() {
        case .fail(let error):
            throw error
        case .emitThenFail(let error):
            onActionReady(ActionStep(op: "click", x: 1, y: 1))
            throw error
        case .emitIgnoreThenFail(let flag, let error):
            onIgnoreKnown(flag)
            throw error
        case .succeed(let model):
            return LLMResponseResult(plan: ModelPlanResponse(), latencyMs: 1, modelUsed: model)
        }
    }
}

private final class SleepLog: @unchecked Sendable {
    private let lock = OSAllocatedUnfairLock(initialState: [Double]())
    func record(_ s: Double) { lock.withLock { $0.append(s) } }
    var delays: [Double] { lock.withLock { $0 } }
}

final class AgentCoreResilienceTests: XCTestCase {

    private let overloaded = LLMClientError.httpError(529, #"{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"#)
    private let rateLimited = LLMClientError.httpError(429, #"{"type":"error","error":{"type":"rate_limit_error","message":"Slow down"}}"#)
    private let badKey = LLMClientError.httpError(401, #"{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}"#)

    private func payload() -> LLMRequestPayload {
        LLMRequestPayload(
            systemPrompt: "sys",
            messages: [ConversationMessage(role: .user, text: "USER COMMAND: open notes")],
            tier: .vision,
            modelID: "claude-haiku-5-5",
            apiKey: "primary-key"
        )
    }

    override func setUp() {
        super.setUp()
        ResilientLLMClient.resetOverloadMemory()
    }

    // MARK: - Hints and policy

    func testRetryAfterParsing() {
        XCTAssertEqual(LLMRetryPolicy.parseRetryAfter("3"), 3)
        XCTAssertEqual(LLMRetryPolicy.parseRetryAfter(" 1.5 "), 1.5)
        XCTAssertNil(LLMRetryPolicy.parseRetryAfter("-2"))
        XCTAssertNil(LLMRetryPolicy.parseRetryAfter(""))
        XCTAssertNil(LLMRetryPolicy.parseRetryAfter(nil))
        XCTAssertNil(LLMRetryPolicy.parseRetryAfter("soon"))
        // An HTTP date in the past clamps to zero rather than going negative.
        XCTAssertEqual(LLMRetryPolicy.parseRetryAfter("Wed, 21 Oct 2015 07:28:00 GMT"), 0)
    }

    func testRetryHintReadsHeadersCaseInsensitively() {
        let hint = LLMRetryHint(headers: ["Retry-After": "4", "X-Should-Retry": "false", "content-type": "application/json"])
        XCTAssertEqual(hint.retryAfterSeconds, 4)
        XCTAssertEqual(hint.shouldRetry, false)
        XCTAssertTrue(LLMRetryHint(headers: ["content-type": "text/plain"]).isEmpty)
        XCTAssertEqual(LLMRetryHint(headers: ["retry-after-ms": "250"]).retryAfterSeconds, 0.25)
    }

    func testTransientClassification() {
        for status in [408, 409, 429, 500, 502, 503, 529] {
            XCTAssertTrue(LLMRetryPolicy.isTransient(LLMClientError.httpError(status, "{}")), "status \(status)")
        }
        for status in [400, 401, 402, 403, 404, 413] {
            XCTAssertFalse(LLMRetryPolicy.isTransient(LLMClientError.httpError(status, "{}")), "status \(status)")
        }
        // A spend-cap 429 keeps failing until billing changes, so it is never retried.
        let spendCap = LLMClientError.httpError(429, #"{"error":{"type":"rate_limit_error","details":{"error_code":"enforced_spend_limit_reached"}}}"#)
        XCTAssertFalse(LLMRetryPolicy.isTransient(spendCap))
        XCTAssertFalse(LLMRetryPolicy.isTransient(LLMClientError.httpError(429, #"{"error":{"code":"insufficient_quota"}}"#)))
        // The provider's own verdict wins over the status code.
        XCTAssertFalse(LLMRetryPolicy.isTransient(LLMClientError.httpError(500, "{}"), hint: LLMRetryHint(shouldRetry: false)))
        XCTAssertTrue(LLMRetryPolicy.isTransient(LLMClientError.httpError(400, "{}"), hint: LLMRetryHint(shouldRetry: true)))
        // Dropped connections retry; a cancel never does.
        XCTAssertTrue(LLMRetryPolicy.isTransient(URLError(.networkConnectionLost)))
        XCTAssertTrue(LLMRetryPolicy.isTransient(URLError(.timedOut)))
        XCTAssertFalse(LLMRetryPolicy.isTransient(URLError(.cancelled)))
        XCTAssertFalse(LLMRetryPolicy.isTransient(CancellationError()))
        XCTAssertTrue(LLMRetryPolicy.isTransient(LLMClientError.serverStreamError(type: "overloaded_error", message: "")))
        XCTAssertFalse(LLMRetryPolicy.isTransient(LLMClientError.serverStreamError(type: "invalid_request_error", message: "")))
        XCTAssertFalse(LLMRetryPolicy.isTransient(LLMClientError.refusal("")))
        XCTAssertFalse(LLMRetryPolicy.isTransient(LLMClientError.missingAPIKey))
    }

    func testRetryDecisionHonorsLimitsHeadersAndEmittedOutput() {
        XCTAssertEqual(LLMRetryPolicy.decision(for: overloaded, attempt: 0, hint: nil, emittedOutput: false, jitter: 0.5), .retry(afterSeconds: 0.5))
        XCTAssertEqual(LLMRetryPolicy.decision(for: overloaded, attempt: 1, hint: nil, emittedOutput: false, jitter: 0.5), .retry(afterSeconds: 1.0))
        // Two retries at most (three attempts in all).
        XCTAssertEqual(LLMRetryPolicy.decision(for: overloaded, attempt: 2, hint: nil, emittedOutput: false), .fail)
        // Once an action or reply fragment has streamed out, the request is never repeated.
        XCTAssertEqual(LLMRetryPolicy.decision(for: overloaded, attempt: 0, hint: nil, emittedOutput: true), .fail)
        // retry-after is followed when short and refused when it would hang the user.
        XCTAssertEqual(
            LLMRetryPolicy.decision(for: rateLimited, attempt: 0, hint: LLMRetryHint(retryAfterSeconds: 3), emittedOutput: false),
            .retry(afterSeconds: 3)
        )
        XCTAssertEqual(
            LLMRetryPolicy.decision(for: rateLimited, attempt: 0, hint: LLMRetryHint(retryAfterSeconds: 45), emittedOutput: false),
            .fail
        )
        XCTAssertEqual(LLMRetryPolicy.decision(for: badKey, attempt: 0, hint: nil, emittedOutput: false), .fail)
    }

    // MARK: - Retry loop

    func testStreamingRetriesTwiceThenSucceeds() async throws {
        let request = payload()
        let client = ScriptedClient([.fail(overloaded), .fail(URLError(.networkConnectionLost)), .succeed(model: "ok")])
        let sleeps = SleepLog()
        let result = try await LLMRetryPolicy.runStreaming(
            onActionReady: { _ in },
            onSayDelta: { _ in },
            sleeper: { sleeps.record($0) }
        ) { onA, onS in
            try await client.executePlanStreaming(request, onActionReady: onA, onSayDelta: onS)
        }
        XCTAssertEqual(result.modelUsed, "ok")
        XCTAssertEqual(client.callCount, 3)
        XCTAssertEqual(sleeps.delays.count, 2)
    }

    func testStreamingGivesUpAfterTwoRetries() async {
        let request = payload()
        let client = ScriptedClient([.fail(overloaded), .fail(overloaded), .fail(overloaded), .succeed(model: "never")])
        do {
            _ = try await LLMRetryPolicy.runStreaming(onActionReady: { _ in }, onSayDelta: { _ in }, sleeper: { _ in }) { onA, onS in
                try await client.executePlanStreaming(request, onActionReady: onA, onSayDelta: onS)
            }
            XCTFail("expected the third failure to surface")
        } catch {
            XCTAssertEqual(client.callCount, 3)
        }
    }

    func testNoRetryOnceAnActionWasEmitted() async {
        let request = payload()
        let client = ScriptedClient([.emitThenFail(URLError(.networkConnectionLost)), .succeed(model: "never")])
        let seen = OSAllocatedUnfairLock(initialState: 0)
        do {
            _ = try await LLMRetryPolicy.runStreaming(
                onActionReady: { _ in seen.withLock { $0 += 1 } },
                onSayDelta: { _ in },
                sleeper: { _ in }
            ) { onA, onS in
                try await client.executePlanStreaming(request, onActionReady: onA, onSayDelta: onS)
            }
            XCTFail("a request that already ran an action must not be repeated")
        } catch {
            XCTAssertEqual(client.callCount, 1)
            XCTAssertEqual(seen.withLock { $0 }, 1)
        }
    }

    func testNonTransientErrorsAreNotRetried() async {
        let request = payload()
        let client = ScriptedClient([.fail(badKey), .succeed(model: "never")])
        do {
            _ = try await LLMRetryPolicy.run(sleeper: { _ in }) {
                try await client.executePlan(request)
            }
            XCTFail("expected failure")
        } catch {
            XCTAssertEqual(client.callCount, 1)
        }
    }

    // MARK: - Overload failover

    func testOverloadFailsOverToFallbackAndSkipsPrimaryDuringCooldown() async throws {
        let primary = ScriptedClient([.fail(overloaded), .fail(overloaded), .fail(overloaded)])
        let backup = ScriptedClient([.succeed(model: "backup-1"), .succeed(model: "backup-2")])
        let target = LLMFallbackTarget(
            label: "OpenAI",
            client: backup,
            apiKey: "backup-key",
            customBaseURL: nil,
            fastModel: "gpt-6-luna",
            visionModel: "gpt-6-luna",
            deepModel: "gpt-6-luna"
        )
        let client = ResilientLLMClient(primary: primary, primaryLabel: "Anthropic", fallback: target, sleeper: { _ in })

        let first = try await client.executePlanStreaming(payload(), onActionReady: { _ in }, onSayDelta: { _ in })
        XCTAssertEqual(first.modelUsed, "backup-1")
        XCTAssertEqual(primary.callCount, 3, "primary gets its two retries first")
        XCTAssertEqual(backup.lastPayload?.apiKey, "backup-key", "the conversation is re-addressed to the fallback provider")
        XCTAssertEqual(backup.lastPayload?.modelID, "gpt-6-luna")
        XCTAssertEqual(backup.lastPayload?.messages.count, 1)

        let second = try await client.executePlanStreaming(payload(), onActionReady: { _ in }, onSayDelta: { _ in })
        XCTAssertEqual(second.modelUsed, "backup-2")
        XCTAssertEqual(primary.callCount, 3, "the overloaded provider is skipped while it cools down")
    }

    func testNoFailoverAfterAnActionRanOrForOtherErrors() async {
        let backup = ScriptedClient([.succeed(model: "backup")])
        let target = LLMFallbackTarget(label: "OpenAI", client: backup, apiKey: "k", customBaseURL: nil, fastModel: "m", visionModel: "m", deepModel: "m")

        let emitting = ScriptedClient([.emitThenFail(overloaded)])
        let a = ResilientLLMClient(primary: emitting, primaryLabel: "Anthropic", fallback: target, sleeper: { _ in })
        do {
            _ = try await a.executePlanStreaming(payload(), onActionReady: { _ in }, onSayDelta: { _ in })
            XCTFail("expected failure")
        } catch {}
        XCTAssertEqual(backup.callCount, 0, "never hop providers after an action already ran")

        let rejecting = ScriptedClient([.fail(badKey)])
        let b = ResilientLLMClient(primary: rejecting, primaryLabel: "Anthropic", fallback: target, sleeper: { _ in })
        do {
            _ = try await b.executePlanStreaming(payload(), onActionReady: { _ in }, onSayDelta: { _ in })
            XCTFail("expected failure")
        } catch {}
        XCTAssertEqual(backup.callCount, 0, "a rejected key is the user's to fix, not a reason to switch providers")
    }

    // MARK: - Plain-language errors

    func testErrorsMapToPlainLanguageWithTheRightAction() {
        let key = LLMErrorClassifier.present(badKey, provider: "Anthropic")
        XCTAssertEqual(key.kind, .invalidKey)
        XCTAssertEqual(key.action, .openSettings)
        XCTAssertTrue(key.message.contains("Anthropic rejected your API key"))

        let missing = LLMErrorClassifier.present(LLMClientError.missingAPIKey, provider: "Anthropic")
        XCTAssertEqual(missing.kind, .missingKey)
        XCTAssertEqual(missing.actionLabel, "Add Key")

        let rate = LLMErrorClassifier.present(rateLimited, provider: "OpenAI")
        XCTAssertEqual(rate.kind, .rateLimited)
        XCTAssertEqual(rate.actionLabel, "Retry")
        XCTAssertEqual(rate.action, .retry)

        let over = LLMErrorClassifier.present(overloaded, provider: "Anthropic", actionsAlreadyRan: true)
        XCTAssertEqual(over.kind, .overloaded)
        XCTAssertEqual(over.actionLabel, "Continue", "a half-finished task is resumed, not repeated")

        let spend = LLMErrorClassifier.present(
            LLMClientError.httpError(429, #"{"error":{"type":"rate_limit_error","details":{"error_code":"enforced_spend_limit_reached"}}}"#),
            provider: "Anthropic"
        )
        XCTAssertEqual(spend.kind, .billing)

        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(402, "{}")), .billing)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(403, "{}")), .permission)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(404, "{}")), .modelNotFound)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(413, "{}")), .requestTooLarge)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(500, "{}")), .serverError)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(504, "{}")), .timeout)
        XCTAssertEqual(LLMErrorClassifier.kind(of: URLError(.notConnectedToInternet)), .offline)
        XCTAssertEqual(LLMErrorClassifier.kind(of: URLError(.cannotFindHost)), .network)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.serverStreamError(type: "overloaded_error", message: "x")), .overloaded)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.invalidResponse("Anthropic response truncated at max_tokens")), .truncated)
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.invalidResponse("Empty Anthropic streaming response")), .invalidOutput)
        let decodeErr = DecodingError.dataCorrupted(.init(codingPath: [], debugDescription: "bad json"))
        XCTAssertEqual(LLMErrorClassifier.kind(of: decodeErr), .invalidOutput)
        let decodeShown = LLMErrorClassifier.present(decodeErr, provider: "Anthropic", actionsAlreadyRan: true)
        XCTAssertEqual(decodeShown.message, "The model sent a reply Benson could not read. Try again.")
        XCTAssertEqual(decodeShown.actionLabel, "Continue")
        XCTAssertEqual(LLMErrorClassifier.kind(of: NSError(domain: NSCocoaErrorDomain, code: 3840)), .invalidOutput)

        let bad = LLMErrorClassifier.present(
            LLMClientError.httpError(400, #"{"type":"error","error":{"type":"invalid_request_error","message":"messages.3: bad block"}}"#),
            provider: "Anthropic"
        )
        XCTAssertEqual(bad.kind, .badRequest)
        XCTAssertTrue(bad.message.contains("messages.3: bad block"))
        XCTAssertEqual(bad.action, .newSession)

        // No raw HTTP status or JSON leaks into what the user reads.
        for p in [key, missing, rate, over, spend] {
            XCTAssertFalse(p.message.contains("HTTP"))
            XCTAssertFalse(p.message.contains("{"))
            XCTAssertFalse(p.message.contains("\u{2014}"), "no em dashes in UI text")
        }
    }

    func testRefusalIsReportedAsADeclineNotACrash() throws {
        let body = #"{"role":"assistant","content":[{"type":"text","text":"Hello.."}],"stop_reason":"refusal","stop_details":{"type":"refusal","category":"cyber","explanation":"This request was declined because it could enable cyber harm."}}"#
        XCTAssertThrowsError(try AnthropicClient.shared.parseMessagesAPIResponse(Data(body.utf8), modelID: "claude-haiku-5-5")) { error in
            guard case LLMClientError.refusal(let explanation) = error else {
                return XCTFail("expected a refusal, got \(error)")
            }
            XCTAssertTrue(explanation.contains("declined"))
            let shown = LLMErrorClassifier.present(error, provider: "Anthropic")
            XCTAssertEqual(shown.kind, .refusal)
            XCTAssertNil(shown.action)
            XCTAssertTrue(shown.message.hasPrefix("Anthropic declined this request."))
        }
        // stop_details can be present with null fields: still a refusal, with our own wording.
        let bare = #"{"content":[],"stop_reason":"refusal","stop_details":{"type":"refusal","category":null,"explanation":null}}"#
        XCTAssertThrowsError(try AnthropicClient.shared.parseMessagesAPIResponse(Data(bare.utf8), modelID: "claude-haiku-5-5")) { error in
            guard case LLMClientError.refusal(let explanation) = error else { return XCTFail("expected refusal") }
            XCTAssertEqual(explanation, "")
        }
    }

    func testTextOnlyReplyIsFlaggedAndThinkingBlocksAreSkipped() throws {
        let textOnly = #"{"content":[{"type":"thinking","thinking":"","signature":"abc"},{"type":"text","text":"I will click the button next."}],"stop_reason":"end_turn"}"#
        let parsed = try AnthropicClient.shared.parseMessagesAPIResponseDetailed(Data(textOnly.utf8), modelID: "claude-haiku-5-5")
        XCTAssertTrue(parsed.repliedWithoutTool)
        XCTAssertEqual(parsed.plan.say, "I will click the button next.")
        XCTAssertTrue(parsed.plan.actions.isEmpty)

        let withTool = #"{"content":[{"type":"thinking","thinking":"","signature":"abc"},{"type":"text","text":"Clicking."},{"type":"tool_use","id":"t1","name":"execute_batch","input":{"actions":[{"op":"key","key":"return"}],"done":false,"need_screenshot":false,"escalate_deep":false}}],"stop_reason":"tool_use"}"#
        let toolParsed = try AnthropicClient.shared.parseMessagesAPIResponseDetailed(Data(withTool.utf8), modelID: "claude-haiku-5-5")
        XCTAssertFalse(toolParsed.repliedWithoutTool)
        XCTAssertEqual(toolParsed.plan.actions.first?.op, "key")
    }

    func testNoRetryOrFailoverOnceIgnoreFlagWasEmitted() async {
        let request = payload()
        let primary = ScriptedClient([.emitIgnoreThenFail(true, overloaded), .succeed(model: "never")])
        let backup = ScriptedClient([.succeed(model: "backup-never")])
        let target = LLMFallbackTarget(
            label: "OpenAI",
            client: backup,
            apiKey: "k",
            customBaseURL: nil,
            fastModel: "m",
            visionModel: "m",
            deepModel: "m"
        )
        let resilient = ResilientLLMClient(primary: primary, primaryLabel: "Anthropic", fallback: target, sleeper: { _ in })
        let gate = OpenMicActionGate(open: false)
        do {
            _ = try await resilient.executePlanStreaming(
                request,
                onActionReady: { _ in },
                onSayDelta: { _ in },
                onIgnoreKnown: { flag in
                    if flag { gate.seal() }
                }
            )
            XCTFail("expected error after onIgnoreKnown fired")
        } catch {
            XCTAssertEqual(primary.callCount, 1, "must not retry attempt 2 after onIgnoreKnown mutated caller gate")
            XCTAssertEqual(backup.callCount, 0, "must not failover after onIgnoreKnown mutated caller gate")
        }
    }

    func testOpenAIMaxOutputTokensScalesWithEffort() {
        XCTAssertEqual(OpenAIClient.maxOutputTokens(forEffort: "none"), 4096)
        XCTAssertEqual(OpenAIClient.maxOutputTokens(forEffort: "low"), 4096)
        XCTAssertEqual(OpenAIClient.maxOutputTokens(forEffort: "medium"), 8192)
        XCTAssertEqual(OpenAIClient.maxOutputTokens(forEffort: "high"), 16384)
        XCTAssertEqual(OpenAIClient.maxOutputTokens(forEffort: "xhigh"), 32000)

        let msg = [ConversationMessage(role: .user, text: "plan")]
        for (level, expected) in [
            (ReasoningEffortLevel.lowest, 4096),
            (.low, 4096),
            (.medium, 8192),
            (.high, 16384),
            (.max, 32000)
        ] {
            let req = LLMRequestPayload(
                systemPrompt: "sys",
                messages: msg,
                tier: .vision,
                modelID: "gpt-6.1-terra",
                apiKey: "k",
                reasoningEffort: level
            )
            let body = OpenAIClient.shared.buildRequestBody(req)
            XCTAssertEqual(body["max_output_tokens"] as? Int, expected, level.rawValue)
        }
    }

    func testOpenAIStreamErrorsClassifyAsServerStreamError() {
        var acc = ResponsesStreamAccumulator()
        let failedEvent = #"{"type":"response.failed","response":{"error":{"code":"server_error","message":"Internal server error"}}}"#
        XCTAssertThrowsError(
            try acc.handleEvent(
                Data(failedEvent.utf8),
                modelID: "gpt-6-luna",
                secretKey: "sk-secret",
                fastMode: false,
                onActionReady: { _ in },
                onSayDelta: { _ in }
            )
        ) { error in
            guard case LLMClientError.serverStreamError(let type, let message) = error else {
                return XCTFail("expected serverStreamError, got \(error)")
            }
            XCTAssertEqual(type, "api_error")
            XCTAssertTrue(message.contains("Internal server error"))
            XCTAssertTrue(LLMRetryPolicy.isTransient(error))
            XCTAssertEqual(LLMErrorClassifier.kind(of: error), .serverError)
        }

        var accOverloaded = ResponsesStreamAccumulator()
        let overloadedEvent = #"{"type":"response.failed","response":{"error":{"code":"server_error","message":"Upstream overloaded"}}}"#
        XCTAssertThrowsError(
            try accOverloaded.handleEvent(
                Data(overloadedEvent.utf8),
                modelID: "gpt-6-luna",
                secretKey: "sk-secret",
                fastMode: false,
                onActionReady: { _ in },
                onSayDelta: { _ in }
            )
        ) { error in
            guard case LLMClientError.serverStreamError(let type, _) = error else {
                return XCTFail("expected serverStreamError, got \(error)")
            }
            XCTAssertEqual(type, "overloaded_error")
            XCTAssertTrue(LLMRetryPolicy.isTransient(error))
            XCTAssertEqual(LLMErrorClassifier.kind(of: error), .overloaded)
        }

        var acc2 = ResponsesStreamAccumulator()
        let quotaEvent = #"{"type":"error","error":{"type":"insufficient_quota","code":"insufficient_quota","message":"You exceeded your current quota"}}"#
        XCTAssertThrowsError(
            try acc2.handleEvent(
                Data(quotaEvent.utf8),
                modelID: "gpt-6-luna",
                secretKey: "sk-secret",
                fastMode: false,
                onActionReady: { _ in },
                onSayDelta: { _ in }
            )
        ) { error in
            guard case LLMClientError.serverStreamError(let type, _) = error else {
                return XCTFail("expected serverStreamError, got \(error)")
            }
            XCTAssertEqual(type, "billing_error")
            XCTAssertFalse(LLMRetryPolicy.isTransient(error))
            XCTAssertEqual(LLMErrorClassifier.kind(of: error), .billing)
        }
    }

    func testOpenAIRefusalMappingNonStreamingAndStreaming() throws {
        // Non-streaming message with refusal content part
        let partRefusal = #"{"output":[{"type":"message","role":"assistant","content":[{"type":"refusal","refusal":"I cannot assist with that."}]}]}"#
        XCTAssertThrowsError(try OpenAIClient.shared.parseResponsesAPIResponse(Data(partRefusal.utf8), modelID: "gpt-6-luna")) { error in
            guard case LLMClientError.refusal(let msg) = error else {
                return XCTFail("expected refusal, got \(error)")
            }
            XCTAssertEqual(msg, "I cannot assist with that.")
        }

        // Non-streaming top-level refusal output item
        let itemRefusal = #"{"output":[{"type":"refusal","refusal":"Policy refusal."}]}"#
        XCTAssertThrowsError(try OpenAIClient.shared.parseResponsesAPIResponse(Data(itemRefusal.utf8), modelID: "gpt-6-luna")) { error in
            guard case LLMClientError.refusal(let msg) = error else {
                return XCTFail("expected refusal, got \(error)")
            }
            XCTAssertEqual(msg, "Policy refusal.")
        }

        // Streaming refusal events
        var acc = ResponsesStreamAccumulator()
        try acc.handleEvent(
            Data(#"{"type":"response.refusal.delta","delta":"Sorry, "}"#.utf8),
            modelID: "gpt-6-luna",
            secretKey: "k",
            fastMode: false,
            onActionReady: { _ in },
            onSayDelta: { _ in }
        )
        try acc.handleEvent(
            Data(#"{"type":"response.refusal.done","refusal":"Sorry, I cannot do that."}"#.utf8),
            modelID: "gpt-6-luna",
            secretKey: "k",
            fastMode: false,
            onActionReady: { _ in },
            onSayDelta: { _ in }
        )
        try acc.handleEvent(
            Data(#"{"type":"response.completed","response":{"id":"resp_1","output":[]}}"#.utf8),
            modelID: "gpt-6-luna",
            secretKey: "k",
            fastMode: false,
            onActionReady: { _ in },
            onSayDelta: { _ in }
        )
        XCTAssertThrowsError(try acc.finalize(using: OpenAIClient.shared, modelID: "gpt-6-luna", fastMode: false)) { error in
            guard case LLMClientError.refusal(let msg) = error else {
                return XCTFail("expected refusal, got \(error)")
            }
            XCTAssertEqual(msg, "Sorry, I cannot do that.")
        }
    }

    func testCustomOpenAIStreamErrorClassification() throws {
        let rateLimitRoot: [String: Any] = ["error": ["code": 429, "message": "Rate limit exceeded"]]
        let rateErr = try XCTUnwrap(CustomOpenAIClient.parseStreamError(from: rateLimitRoot, secretKey: "k"))
        guard case LLMClientError.serverStreamError(let rateType, _) = rateErr else {
            return XCTFail("expected serverStreamError")
        }
        XCTAssertEqual(rateType, "rate_limit_error")
        XCTAssertTrue(LLMRetryPolicy.isTransient(rateErr))
        XCTAssertEqual(LLMErrorClassifier.kind(of: rateErr), .rateLimited)

        let billingRoot: [String: Any] = ["error": ["code": 402, "message": "Insufficient credits"]]
        let billingErr = try XCTUnwrap(CustomOpenAIClient.parseStreamError(from: billingRoot, secretKey: "k"))
        XCTAssertFalse(LLMRetryPolicy.isTransient(billingErr))
        XCTAssertEqual(LLMErrorClassifier.kind(of: billingErr), .billing)

        let overloadedRoot: [String: Any] = ["error": ["code": 503, "message": "Provider overloaded"]]
        let overloadedErr = try XCTUnwrap(CustomOpenAIClient.parseStreamError(from: overloadedRoot, secretKey: "k"))
        XCTAssertTrue(LLMRetryPolicy.isTransient(overloadedErr))
        XCTAssertEqual(LLMErrorClassifier.kind(of: overloadedErr), .overloaded)
    }
}
