import Foundation
import XCTest
@testable import JarvisCore

/// Recovery reasoning on Anthropic models: when the tool is forced, when thinking can run, and how effort
/// changes without invalidating the prompt cache.
final class AgentCoreReasoningTests: XCTestCase {

    override func setUp() {
        super.setUp()
        AnthropicClient.resetRuntimeFlagsForTesting()
    }

    override func tearDown() {
        AnthropicClient.resetRuntimeFlagsForTesting()
        super.tearDown()
    }

    private func payload(
        _ messages: [ConversationMessage],
        model: String = "claude-haiku-5-5",
        tier: ModelTier = .vision,
        effort: ReasoningEffortLevel = .lowest,
        auto: Bool = false,
        base: String? = nil
    ) -> LLMRequestPayload {
        var p = LLMRequestPayload(
            systemPrompt: "sys",
            messages: messages,
            tier: tier,
            modelID: model,
            apiKey: "k",
            reasoningEffort: effort
        )
        p.toolChoiceAuto = auto
        p.topLevelEffortToken = base
        return p
    }

    private func toolChoiceType(_ body: [String: Any]) -> String? {
        (body["tool_choice"] as? [String: Any])?["type"] as? String
    }

    private func effort(_ body: [String: Any]) -> String? {
        (body["output_config"] as? [String: Any])?["effort"] as? String
    }

    // MARK: - Forced tool choice

    func testForcedToolChoiceIsNeverSentToModelsThatRejectIt() {
        for model in ["claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2", "claude-fable-5-1", "claude-mythos-5-2"] {
            XCTAssertTrue(TurnReasoningPolicy.rejectsForcedToolChoice(modelID: model), model)
            let body = AnthropicClient.shared.buildRequestBody(payload([ConversationMessage(role: .user, text: "hi")], model: model, tier: .deep))
            XCTAssertEqual(toolChoiceType(body), "auto", model)
            XCTAssertEqual((body["tool_choice"] as? [String: Any])?["disable_parallel_tool_use"] as? Bool, true)
            XCTAssertNil((body["tool_choice"] as? [String: Any])?["name"])
        }
        XCTAssertFalse(TurnReasoningPolicy.rejectsForcedToolChoice(modelID: "claude-haiku-5-5"))
        XCTAssertFalse(TurnReasoningPolicy.rejectsForcedToolChoice(modelID: "claude-opus-5"))
    }

    func testRoutineHaikuTurnsStayForcedAndFast() {
        let body = AnthropicClient.shared.buildRequestBody(payload([ConversationMessage(role: .user, text: "open notes")]))
        XCTAssertEqual(toolChoiceType(body), "tool")
        XCTAssertEqual((body["tool_choice"] as? [String: Any])?["name"] as? String, "execute_batch")
        XCTAssertEqual(effort(body), "low")
        XCTAssertEqual(body["max_tokens"] as? Int, 2048)
        XCTAssertNil(body["thinking"], "thinking is left at the model default so the cache never sees a config change")
        XCTAssertNil(AnthropicClient.betaHeaderValue(forBody: body))
    }

    func testStuckTurnsSwitchToAutoWithRoomForThinking() {
        var messages = [
            ConversationMessage(role: .user, text: "USER COMMAND: fix it"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "OBSERVATION: still open")
        ]
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium")
        let body = AnthropicClient.shared.buildRequestBody(payload(messages, effort: .medium, auto: true, base: "low"))
        XCTAssertEqual(toolChoiceType(body), "auto")
        XCTAssertEqual(effort(body), "low", "the top-level value stays at the session's base level")
        XCTAssertEqual(body["max_tokens"] as? Int, 8192, "thinking counts toward max_tokens")
    }

    func testFirstTurnEffortMarkerAppliesToTopLevelWithoutSystemMessage() throws {
        var messages = [ConversationMessage(role: .user, text: "USER COMMAND: fix it")]
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium")
        let reqPayload = payload(messages, effort: .medium, auto: true, base: "low")
        XCTAssertFalse(AnthropicClient.usesPerMessageEffort(reqPayload))
        let body = AnthropicClient.shared.buildRequestBody(reqPayload)
        let api = try XCTUnwrap(body["messages"] as? [[String: Any]])
        XCTAssertEqual(api.map { $0["role"] as? String }, ["user"])
        XCTAssertEqual(effort(body), "medium")
        XCTAssertEqual(toolChoiceType(body), "auto")
        XCTAssertEqual(body["max_tokens"] as? Int, 8192)
        XCTAssertNil(AnthropicClient.betaHeaderValue(forBody: body))
    }

    func testConfiguredMediumOrHigherEffortGetsThinkingFromTheFirstTurn() {
        XCTAssertFalse(TurnReasoningPolicy.effortAllowsThinking("low"))
        XCTAssertTrue(TurnReasoningPolicy.effortAllowsThinking("medium"))
        XCTAssertTrue(TurnReasoningPolicy.effortAllowsThinking("high"))
        XCTAssertTrue(TurnReasoningPolicy.effortAllowsThinking("max"))
        for level in [ReasoningEffortLevel.medium, .high, .max] {
            let body = AnthropicClient.shared.buildRequestBody(payload([ConversationMessage(role: .user, text: "hi")], effort: level))
            XCTAssertEqual(toolChoiceType(body), "auto", level.rawValue)
        }
        for level in [ReasoningEffortLevel.lowest, .low] {
            let body = AnthropicClient.shared.buildRequestBody(payload([ConversationMessage(role: .user, text: "hi")], effort: level))
            XCTAssertEqual(toolChoiceType(body), "tool", level.rawValue)
        }
        // The level in effect decides, not only the top-level value: a per-message boost also switches to auto.
        var boosted = [ConversationMessage(role: .user, text: "hi")]
        TurnReasoningPolicy.applyEffortMarker(to: &boosted, base: "low", desired: "medium")
        XCTAssertEqual(toolChoiceType(AnthropicClient.shared.buildRequestBody(payload(boosted, base: "low"))), "auto")
    }

    func testMaxTokensLeavesRoomOnlyWhenThinkingCanRun() {
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "low", thinkingPossible: false), 2048)
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "medium", thinkingPossible: false), 2048)
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "high", thinkingPossible: false), 4096)
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "low", thinkingPossible: true), 4096)
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "medium", thinkingPossible: true), 8192)
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "high", thinkingPossible: true), 16384)
        XCTAssertEqual(TurnReasoningPolicy.anthropicMaxTokens(effort: "max", thinkingPossible: true), 32000)
    }

    // MARK: - Per-message effort

    func testEffortMarkerIsSetOnlyWhenTheLevelChanges() {
        var messages = [
            ConversationMessage(role: .user, text: "turn 1"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "turn 2")
        ]
        // Same level as the base: nothing to mark.
        XCTAssertFalse(TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "low"))
        XCTAssertNil(messages[2].effortMarker)
        // Boost on turn 2.
        XCTAssertTrue(TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium"))
        XCTAssertEqual(messages[2].effortMarker, "medium")
        XCTAssertEqual(TurnReasoningPolicy.effortInEffect(messages: messages, base: "low"), "medium")
        // Turn 3 still boosted: the level in effect already matches, so no new marker.
        messages.append(ConversationMessage(role: .assistant, text: "Ran: key"))
        messages.append(ConversationMessage(role: .user, text: "turn 3"))
        XCTAssertFalse(TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium"))
        XCTAssertNil(messages[4].effortMarker)
        // Turn 4 drops back: a marker for the base level, earlier markers untouched.
        messages.append(ConversationMessage(role: .assistant, text: "Ran: key"))
        messages.append(ConversationMessage(role: .user, text: "turn 4"))
        XCTAssertTrue(TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "low"))
        XCTAssertEqual(messages[6].effortMarker, "low")
        XCTAssertEqual(messages[2].effortMarker, "medium")
    }

    func testEffortMessagesAreEmittedInPlaceWithTheBetaHeader() throws {
        var messages = [
            ConversationMessage(role: .user, text: "turn 1"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "turn 2")
        ]
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "high")
        let body = AnthropicClient.shared.buildRequestBody(payload(messages, effort: .high, auto: true, base: "low"))
        let api = try XCTUnwrap(body["messages"] as? [[String: Any]])
        // Mid-conversation system effort message is placed before the user turn so messages start and end with user.
        XCTAssertEqual(api.map { $0["role"] as? String }, ["user", "assistant", "system", "user"])
        let system = try XCTUnwrap(api[2])
        XCTAssertEqual((system["content"] as? [Any])?.count, 0, "an effort-only system message has empty content")
        XCTAssertEqual((system["output_config"] as? [String: String])?["effort"], "high")
        XCTAssertEqual(effort(body), "low")
        XCTAssertEqual(body["max_tokens"] as? Int, 16384, "sized for the level in effect, not the base")
        XCTAssertEqual(AnthropicClient.betaHeaderValue(forBody: body), "mid-conversation-output-config-2026-07-01")
        // The cache breakpoint stays on the last user message.
        let lastUser = try XCTUnwrap(api[3]["content"] as? [[String: Any]])
        XCTAssertNotNil(lastUser.last?["cache_control"])
    }

    func testRaisingAndLoweringEffortKeepsTheCachedPrefixByteIdentical() throws {
        // Turn 1 routine, turn 2 boosted, turn 3 back to base: every earlier message must serialize the same.
        func serializedMessages(_ msgs: [ConversationMessage], effort: ReasoningEffortLevel, auto: Bool) throws -> [String] {
            let body = AnthropicClient.shared.buildRequestBody(payload(msgs, effort: effort, auto: auto, base: "low"))
            let api = try XCTUnwrap(body["messages"] as? [[String: Any]])
            return try api.map { msg in
                var copy = msg
                // The breakpoint moves to the newest message by design; compare everything else.
                if var content = copy["content"] as? [[String: Any]] {
                    for i in content.indices { content[i]["cache_control"] = nil }
                    copy["content"] = content
                }
                return String(data: try JSONSerialization.data(withJSONObject: copy, options: [.sortedKeys]), encoding: .utf8) ?? ""
            }
        }
        var messages = [ConversationMessage(role: .user, text: "USER COMMAND: tidy the folder")]
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "low")
        let turn1 = try serializedMessages(messages, effort: .lowest, auto: false)

        messages.append(ConversationMessage(role: .assistant, text: "Ran: click (1,1)"))
        messages.append(ConversationMessage(role: .user, text: "OBSERVATION AFTER TURN 1:"))
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium")
        let turn2 = try serializedMessages(messages, effort: .medium, auto: true)

        messages.append(ConversationMessage(role: .assistant, text: "Ran: click (2,2)"))
        messages.append(ConversationMessage(role: .user, text: "OBSERVATION AFTER TURN 2:"))
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "low")
        let turn3 = try serializedMessages(messages, effort: .lowest, auto: true)

        XCTAssertEqual(Array(turn2.prefix(turn1.count)), turn1)
        XCTAssertEqual(Array(turn3.prefix(turn2.count)), turn2)
        XCTAssertEqual(turn3.count, 7, "three user turns, two assistant notes, and two effort messages")

        // The top-level effort never moves, which is what used to flush the message cache on every boost.
        for (msgs, eff) in [(messages, ReasoningEffortLevel.lowest), (messages, .medium), (messages, .high)] {
            let body = AnthropicClient.shared.buildRequestBody(payload(msgs, effort: eff, auto: true, base: "low"))
            XCTAssertEqual(effort(body), "low")
        }
    }

    func testPerMessageEffortFallsBackToTopLevelWhenUnavailable() throws {
        var messages = [
            ConversationMessage(role: .user, text: "turn 1"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "turn 2")
        ]
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium")
        let boosted = payload(messages, effort: .medium, auto: true, base: "low")
        XCTAssertTrue(AnthropicClient.usesPerMessageEffort(boosted))

        // After the API rejects it once, the turn's level goes back to the top-level value and no system message is sent.
        AnthropicClient.perMessageEffortDisabled = true
        XCTAssertFalse(AnthropicClient.usesPerMessageEffort(boosted))
        let body = AnthropicClient.shared.buildRequestBody(boosted)
        let api = try XCTUnwrap(body["messages"] as? [[String: Any]])
        XCTAssertEqual(api.map { $0["role"] as? String }, ["user", "assistant", "user"])
        XCTAssertEqual(effort(body), "medium")
        XCTAssertNil(AnthropicClient.betaHeaderValue(forBody: body))

        // A model outside the supported list never gets effort messages either.
        AnthropicClient.perMessageEffortDisabled = false
        XCTAssertFalse(TurnReasoningPolicy.supportsPerMessageEffort(modelID: "claude-haiku-4-5-20251001"))
        XCTAssertTrue(TurnReasoningPolicy.supportsPerMessageEffort(modelID: "claude-haiku-5-5"))
        XCTAssertTrue(TurnReasoningPolicy.supportsPerMessageEffort(modelID: "claude-sonnet-5-5"))
        XCTAssertTrue(TurnReasoningPolicy.supportsPerMessageEffort(modelID: "claude-opus-5"))
        XCTAssertFalse(TurnReasoningPolicy.supportsPerMessageEffort(modelID: "claude-opus-4-8"))
    }

    // MARK: - 400 fallbacks

    func testRejectedRequestShapesAreReshapedOneChangeAtATime() {
        let client = AnthropicClient.shared
        var tried: Set<String> = []

        // 1. A model that turns out to reject a forced call: retry with auto and remember it.
        let forced = payload([ConversationMessage(role: .user, text: "hi")], model: "claude-future-9")
        let rejectBody = #"{"type":"error","error":{"type":"invalid_request_error","message":"tool_choice: type \"tool\" and \"any\" are not supported for this model."}}"#
        guard case .retry(let autoOptions) = client.nextFallback(after: rejectBody, payload: forced, options: .init(), tried: &tried) else {
            return XCTFail("expected a retry with auto tool choice")
        }
        XCTAssertTrue(autoOptions.forceAutoToolChoice)
        XCTAssertTrue(AnthropicClient.modelRejectsForcedToolChoice("claude-future-9"), "the next request skips the failed attempt")
        XCTAssertEqual(toolChoiceType(client.buildRequestBody(forced)), "auto")

        // 2. Per-message effort rejected: retry with the level as the top-level value.
        tried = []
        var messages = [
            ConversationMessage(role: .user, text: "turn 1"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "turn 2")
        ]
        TurnReasoningPolicy.applyEffortMarker(to: &messages, base: "low", desired: "medium")
        let boosted = payload(messages, effort: .medium, auto: true, base: "low")
        let extraInputs = #"{"type":"error","error":{"type":"invalid_request_error","message":"messages.2.output_config: Extra inputs are not permitted"}}"#
        guard case .retry(let plainOptions) = client.nextFallback(after: extraInputs, payload: boosted, options: .init(), tried: &tried) else {
            return XCTFail("expected a retry without per-message effort")
        }
        XCTAssertFalse(plainOptions.perMessageEffort)
        let retryBody = client.buildRequestBody(boosted, options: plainOptions)
        XCTAssertEqual(effort(retryBody), "medium")
        XCTAssertEqual((retryBody["messages"] as? [[String: Any]])?.count, 3)

        // 3. `max` rejected: retry at `high`. Then nothing is left to try.
        tried = []
        let maxed = payload([ConversationMessage(role: .user, text: "hi")], effort: .max)
        guard case .retry(let highOptions) = client.nextFallback(after: "{}", payload: maxed, options: .init(), tried: &tried) else {
            return XCTFail("expected a retry at high effort")
        }
        XCTAssertEqual(highOptions.effortOverride, "high")
        if case .retry = client.nextFallback(after: "{}", payload: maxed, options: highOptions, tried: &tried) {
            XCTFail("no further fallback should remain")
        }
    }

    func testForcedToolThinkingFallbackAndMaxBeforeDroppingPerMessageEffort() {
        let client = AnthropicClient.shared
        let thinkingRejects = [
            "Thinking may not be enabled when tool_choice forces tool use.",
            "tool_choice cannot be used with adaptive thinking",
            "tool_choice is incompatible with thinking",
            "only auto tool_choice is allowed",
            "tool_choice type tool is unsupported"
        ]
        for msg in thinkingRejects {
            XCTAssertTrue(AnthropicClient.bodyRejectsForcedToolChoice(msg), msg)
        }

        // Max marker steps down to high BEFORE dropping perMessageEffort.
        var maxMsgs = [
            ConversationMessage(role: .user, text: "turn 1"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "turn 2")
        ]
        TurnReasoningPolicy.applyEffortMarker(to: &maxMsgs, base: "low", desired: "max")
        let maxBoosted = payload(maxMsgs, effort: .max, auto: true, base: "low")
        var tried: Set<String> = []
        let outputConfigErr = #"{"error":{"type":"invalid_request_error","message":"output_config effort max is not available"}}"#
        guard case .retry(let step1) = client.nextFallback(after: outputConfigErr, payload: maxBoosted, options: .init(), tried: &tried) else {
            return XCTFail("expected max -> high retry first")
        }
        XCTAssertEqual(step1.effortOverride, "high")
        XCTAssertTrue(step1.perMessageEffort)

        // Unrelated 400 body must NOT drop perMessageEffort and poison the global flag.
        var medMsgs = [
            ConversationMessage(role: .user, text: "turn 1"),
            ConversationMessage(role: .assistant, text: "Ran: click"),
            ConversationMessage(role: .user, text: "turn 2")
        ]
        TurnReasoningPolicy.applyEffortMarker(to: &medMsgs, base: "low", desired: "medium")
        let medBoosted = payload(medMsgs, effort: .medium, auto: true, base: "low")
        tried = []
        let unrelatedErr = #"{"error":{"type":"invalid_request_error","message":"image exceeds 5 MB maximum"}}"#
        if case .retry = client.nextFallback(after: unrelatedErr, payload: medBoosted, options: .init(), tried: &tried) {
            XCTFail("unrelated 400 should not drop perMessageEffort")
        }
    }

    // MARK: - Text-only replies and escalate_deep

    func testTextOnlyReplyGetsOneNudgeMidTask() {
        XCTAssertTrue(TurnReasoningPolicy.shouldNudgeForToolCall(repliedWithoutTool: true, turn: 3, nudgesSoFar: 0))
        XCTAssertFalse(TurnReasoningPolicy.shouldNudgeForToolCall(repliedWithoutTool: true, turn: 3, nudgesSoFar: 1), "the second one is the final answer")
        XCTAssertFalse(TurnReasoningPolicy.shouldNudgeForToolCall(repliedWithoutTool: true, turn: 1, nudgesSoFar: 0), "a first-turn text answer is an answer")
        XCTAssertFalse(TurnReasoningPolicy.shouldNudgeForToolCall(repliedWithoutTool: false, turn: 3, nudgesSoFar: 0))
    }

    func testEscalateDeepIsSkippedWhenTheRerunWouldBeIdentical() {
        XCTAssertFalse(TurnReasoningPolicy.shouldRerunForEscalation(modelChanges: false, effortChanges: false, thinkingChanges: false))
        XCTAssertTrue(TurnReasoningPolicy.shouldRerunForEscalation(modelChanges: true, effortChanges: false, thinkingChanges: false))
        XCTAssertTrue(TurnReasoningPolicy.shouldRerunForEscalation(modelChanges: false, effortChanges: true, thinkingChanges: false))
        XCTAssertTrue(TurnReasoningPolicy.shouldRerunForEscalation(modelChanges: false, effortChanges: false, thinkingChanges: true))
    }
}

/// Opt-in server-side web search on the Anthropic route.
final class AgentCoreServerSearchTests: XCTestCase {

    override func setUp() {
        super.setUp()
        AnthropicClient.resetRuntimeFlagsForTesting()
    }

    override func tearDown() {
        AnthropicClient.resetRuntimeFlagsForTesting()
        super.tearDown()
    }

    private func payload(search: Bool) -> LLMRequestPayload {
        var p = LLMRequestPayload(
            systemPrompt: "sys",
            messages: [ConversationMessage(role: .user, text: "USER COMMAND: what's the weather in NYC")],
            tier: .fast,
            modelID: "claude-haiku-5-5",
            apiKey: "k"
        )
        p.serverWebSearch = search
        return p
    }

    func testSearchToolIsOnlyOfferedWhenAskedAndNeverForcesTheBatchTool() throws {
        let off = AnthropicClient.shared.buildRequestBody(payload(search: false))
        XCTAssertEqual((off["tools"] as? [[String: Any]])?.count, 1)
        XCTAssertEqual((off["tool_choice"] as? [String: Any])?["type"] as? String, "tool")

        let on = AnthropicClient.shared.buildRequestBody(payload(search: true))
        let tools = try XCTUnwrap(on["tools"] as? [[String: Any]])
        XCTAssertEqual(tools.count, 2)
        XCTAssertEqual(tools[0]["name"] as? String, "execute_batch", "the cached batch tool stays first")
        XCTAssertEqual(tools[1]["type"] as? String, "web_search_20250305")
        XCTAssertEqual(tools[1]["name"] as? String, "web_search")
        XCTAssertEqual(tools[1]["max_uses"] as? Int, AnthropicClient.serverWebSearchMaxUses)
        // A forced tool call would make the search tool unreachable.
        XCTAssertEqual((on["tool_choice"] as? [String: Any])?["type"] as? String, "auto")
    }

    func testARejectedSearchToolIsDroppedForTheSession() {
        var tried: Set<String> = []
        let body = #"{"type":"error","error":{"type":"invalid_request_error","message":"Web search is not enabled for this organization."}}"#
        guard case .retry(let next) = AnthropicClient.shared.nextFallback(after: body, payload: payload(search: true), options: .init(), tried: &tried) else {
            return XCTFail("expected a retry without the search tool")
        }
        XCTAssertFalse(next.includeServerWebSearch)
        let retried = AnthropicClient.shared.buildRequestBody(payload(search: true), options: next)
        XCTAssertEqual((retried["tools"] as? [[String: Any]])?.count, 1)
        XCTAssertEqual((retried["tool_choice"] as? [String: Any])?["type"] as? String, "tool")

        AnthropicClient.serverWebSearchDisabled = true
        let later = AnthropicClient.shared.buildRequestBody(payload(search: true))
        XCTAssertEqual((later["tools"] as? [[String: Any]])?.count, 1, "later requests skip the failed attempt")
    }

    func testSearchResponseIsParsedWithoutMixingTheQueryIntoThePlan() throws {
        // Preamble, search, result, then the batch call: only the batch call is the plan.
        let withPlan = #"""
        {"content":[
          {"type":"text","text":"I'll look that up."},
          {"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"nyc weather"}},
          {"type":"web_search_tool_result","tool_use_id":"srvtoolu_1","content":[{"type":"web_search_result","url":"https://example.com","title":"Weather","encrypted_content":"abc"}]},
          {"type":"tool_use","id":"toolu_1","name":"execute_batch","input":{"ignore":false,"actions":[],"done":true,"need_screenshot":false,"escalate_deep":false,"say":"It is 41 F and cloudy in New York."}}
        ],"stop_reason":"tool_use","usage":{"input_tokens":6000,"output_tokens":120,"server_tool_use":{"web_search_requests":1}}}
        """#
        let parsed = try AnthropicClient.shared.parseMessagesAPIResponseDetailed(Data(withPlan.utf8), modelID: "claude-haiku-5-5")
        XCTAssertFalse(parsed.repliedWithoutTool)
        XCTAssertEqual(parsed.serverWebSearches, 1)
        XCTAssertEqual(parsed.plan.say, "It is 41 F and cloudy in New York.")
        // One search adds its published per-search price to the estimate.
        let tokensOnly = JarvisPrompts.estimateCostUSD(modelID: "claude-haiku-5-5", uncachedInput: 6000, cachedRead: 0, output: 120)
        XCTAssertEqual(try XCTUnwrap(parsed.usage).estimatedUSD, tokensOnly + AnthropicClient.serverWebSearchUSDPerSearch, accuracy: 1e-9)

        // A plain-text answer after a search: the preamble before the search is not part of it.
        let textAnswer = #"""
        {"content":[
          {"type":"text","text":"I'll look that up."},
          {"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"nyc weather"}},
          {"type":"web_search_tool_result","tool_use_id":"srvtoolu_1","content":[]},
          {"type":"text","text":"It is 41 F "},
          {"type":"text","text":"and cloudy."}
        ],"stop_reason":"end_turn"}
        """#
        let text = try AnthropicClient.shared.parseMessagesAPIResponseDetailed(Data(textAnswer.utf8), modelID: "claude-haiku-5-5")
        XCTAssertTrue(text.repliedWithoutTool)
        XCTAssertEqual(text.serverWebSearches, 1)
        XCTAssertEqual(text.plan.say, "It is 41 F and cloudy.")
    }

    func testAPausedSearchTurnWithNoPlanIsNotTreatedAsAnAnswer() {
        let paused = #"{"content":[{"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"x"}}],"stop_reason":"pause_turn"}"#
        XCTAssertThrowsError(try AnthropicClient.shared.parseMessagesAPIResponseDetailed(Data(paused.utf8), modelID: "claude-haiku-5-5")) { error in
            XCTAssertTrue(error is AnthropicClient.ServerSearchPausedError)
        }
    }
}
