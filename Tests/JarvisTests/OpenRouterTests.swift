import CoreGraphics
import Foundation
import XCTest
@testable import JarvisCore

final class OpenRouterTests: XCTestCase {
    func testCatalogIncludesInteractiveVisionToolsAndSearchesIDsAndNames() throws {
        let data = Data("""
        {"data":[
            {"id":"vendor/bright", "name":"Vision Plus", "architecture":{"input_modalities":["text","image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"vendor/bright", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"vendor/bright:batch", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"chat", "architecture":{"input_modalities":["text"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"draw", "architecture":{"input_modalities":["image"],"output_modalities":["image"]}, "supported_parameters":["tools"]},
            {"id":"vision", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":[]},
            {"id":"incomplete"}
        ]}
        """.utf8)
        let models = try OpenRouterCatalog.models(from: data)
        XCTAssertEqual(models.map(\.id), ["vendor/bright"])
        let model = try XCTUnwrap(models.first)
        XCTAssertTrue(model.matches("VISION"))
        XCTAssertTrue(model.matches("vendor/BRIGHT"))
        XCTAssertFalse(model.matches("other"))
    }

    func testOpenRouterNeedsItsOwnKey() {
        func needsSetup(routerKey: Bool, otherKeys: Bool) -> Bool {
            JarvisAppDelegate.needsSetup(
                providerChoice: .openRouter,
                hasAnthropicKey: otherKeys, hasOpenAIKey: otherKeys, hasCustomKey: otherKeys,
                hasOpenRouterKey: routerKey,
                customBaseURL: "http://localhost:11434/v1", customModelID: "local",
                hasAccessibility: true, hasScreenRecording: true
            )
        }

        XCTAssertTrue(needsSetup(routerKey: false, otherKeys: true))
        XCTAssertFalse(needsSetup(routerKey: true, otherKeys: false))
        XCTAssertNotEqual(KeychainStore.Account.openRouter, .custom)
        XCTAssertEqual(CustomOpenAIClient.resolvedEndpointURL(from: OpenRouterCatalog.baseURL)?.absoluteString,
                       "https://openrouter.ai/api/v1/chat/completions")
    }

    func testCatalogConstantsAndAnthropicMessagesRouting() {
        XCTAssertEqual(OpenRouterCatalog.defaultModel, "anthropic/claude-haiku-5.5")
        XCTAssertEqual(OpenRouterCatalog.appTitle, "Benson")
        XCTAssertEqual(OpenRouterCatalog.appReferer, "https://github.com/kenveroworks/benson")

        XCTAssertTrue(OpenRouterCatalog.usesAnthropicMessagesAPI(modelID: "anthropic/claude-haiku-5.5"))
        XCTAssertTrue(OpenRouterCatalog.usesAnthropicMessagesAPI(modelID: "  Anthropic/claude-sonnet-5.5 "))
        XCTAssertFalse(OpenRouterCatalog.usesAnthropicMessagesAPI(modelID: "openai/gpt-5"))
        XCTAssertFalse(OpenRouterCatalog.usesAnthropicMessagesAPI(modelID: "google/gemini-2.5-pro"))
        XCTAssertFalse(OpenRouterCatalog.usesAnthropicMessagesAPI(modelID: "claude-haiku-5-5"))
    }

    func testAnthropicClientOpenRouterEndpointHeadersAndServerSearchGate() throws {
        XCTAssertEqual(
            AnthropicClient.resolvedEndpointURL(from: nil)?.absoluteString,
            "https://api.anthropic.com/v1/messages"
        )
        XCTAssertEqual(
            AnthropicClient.resolvedEndpointURL(from: "   ")?.absoluteString,
            "https://api.anthropic.com/v1/messages"
        )
        XCTAssertEqual(
            AnthropicClient.resolvedEndpointURL(from: OpenRouterCatalog.baseURL)?.absoluteString,
            "https://openrouter.ai/api/v1/messages"
        )
        XCTAssertEqual(
            AnthropicClient.resolvedEndpointURL(from: "https://openrouter.ai/api/v1/messages/")?.absoluteString,
            "https://openrouter.ai/api/v1/messages"
        )
        XCTAssertNil(AnthropicClient.resolvedEndpointURL(from: "http://openrouter.ai/api/v1"))

        var routerPayload = LLMRequestPayload(
            systemPrompt: "sys",
            messages: [ConversationMessage(role: .user, text: "open notes")],
            tier: .vision,
            modelID: OpenRouterCatalog.defaultModel,
            apiKey: "or-test-key",
            customBaseURL: OpenRouterCatalog.baseURL
        )
        routerPayload.serverWebSearch = true
        let routerBody = AnthropicClient.shared.buildRequestBody(routerPayload)
        // Server-side Anthropic web_search is gated to direct api.anthropic.com only.
        let routerTools = try XCTUnwrap(routerBody["tools"] as? [[String: Any]])
        XCTAssertEqual(routerTools.count, 1)
        XCTAssertEqual(routerTools.first?["name"] as? String, "execute_batch")

        let routerReq = try AnthropicClient.shared.makeRequest(
            body: routerBody,
            apiKey: "or-test-key",
            customBaseURL: OpenRouterCatalog.baseURL,
            streaming: true
        )
        XCTAssertEqual(routerReq.url?.absoluteString, "https://openrouter.ai/api/v1/messages")
        XCTAssertEqual(routerReq.value(forHTTPHeaderField: "Authorization"), "Bearer or-test-key")
        XCTAssertNil(routerReq.value(forHTTPHeaderField: "x-api-key"))
        XCTAssertEqual(routerReq.value(forHTTPHeaderField: "anthropic-version"), "2023-06-01")
        XCTAssertEqual(routerReq.value(forHTTPHeaderField: "X-Title"), "Benson")
        XCTAssertEqual(routerReq.value(forHTTPHeaderField: "HTTP-Referer"), "https://github.com/kenveroworks/benson")
        XCTAssertEqual(routerReq.value(forHTTPHeaderField: "Accept"), "text/event-stream")

        let directReq = try AnthropicClient.shared.makeRequest(
            body: routerBody,
            apiKey: "ant-test-key",
            customBaseURL: nil,
            streaming: false
        )
        XCTAssertEqual(directReq.url?.absoluteString, "https://api.anthropic.com/v1/messages")
        XCTAssertEqual(directReq.value(forHTTPHeaderField: "x-api-key"), "ant-test-key")
        XCTAssertNil(directReq.value(forHTTPHeaderField: "Authorization"))
        XCTAssertEqual(directReq.value(forHTTPHeaderField: "anthropic-version"), "2023-06-01")
        XCTAssertNil(directReq.value(forHTTPHeaderField: "X-Title"))
        XCTAssertNil(directReq.value(forHTTPHeaderField: "HTTP-Referer"))
    }

    func testOpenRouterChatUsesReportedCostAndPreservesTokenCounts() throws {
        let endpoint = try XCTUnwrap(CustomOpenAIClient.resolvedEndpointURL(from: OpenRouterCatalog.baseURL))
        let model = "vendor/vision"
        func parse(_ cost: String, url: URL) throws -> LLMTokenUsage {
            let data = Data("""
            {"choices":[{"message":{"content":"Ready"}}],
             "usage":{"prompt_tokens":100,"prompt_tokens_details":{"cached_tokens":20},
                      "completion_tokens":10,"cost":\(cost)}}
            """.utf8)
            let response = try CustomOpenAIClient.shared.parseChatCompletionsResponse(data, modelID: model, endpointURL: url)
            return try XCTUnwrap(response.usage)
        }
        let usage = try parse("0.0123", url: endpoint)
        XCTAssertEqual(usage.estimatedUSD, 0.0123, accuracy: 1e-12)
        XCTAssertEqual(usage.inputTokens, 80)
        XCTAssertEqual(usage.cachedReadTokens, 20)
        XCTAssertEqual(usage.outputTokens, 10)
        XCTAssertEqual(try parse("0", url: endpoint).estimatedUSD, 0)
        let estimate = JarvisPrompts.estimateCostUSD(modelID: model, uncachedInput: 80, cachedRead: 20, output: 10)
        for invalid in ["-1", "null", "true", "false", "\"0.01\""] {
            XCTAssertEqual(try parse(invalid, url: endpoint).estimatedUSD, estimate)
        }
        let other = try XCTUnwrap(URL(string: "https://openrouter.ai.example.com/v1/chat/completions"))
        XCTAssertEqual(try parse("0.0123", url: other).estimatedUSD, estimate)
        XCTAssertNil(LLMTokenUsage.openRouterCost(in: ["cost": Double.infinity], endpointURL: endpoint))
    }

    func testOpenRouterMessagesUsesReportedTotalOnlyWhenAvailable() throws {
        let endpoint = try XCTUnwrap(AnthropicClient.resolvedEndpointURL(from: OpenRouterCatalog.baseURL))
        let model = "anthropic/claude-haiku-5.5"
        func parse(extra: String, url: URL?) throws -> LLMTokenUsage {
            let data = Data("""
            {"content":[{"type":"text","text":"Ready"}],
             "usage":{"input_tokens":100,"cache_read_input_tokens":20,"cache_creation_input_tokens":5,
                      "output_tokens":10\(extra)}}
            """.utf8)
            let response = try AnthropicClient.shared.parseMessagesAPIResponseDetailed(data, modelID: model, endpointURL: url)
            return try XCTUnwrap(response.usage)
        }
        let charge = ",\"cost\":0.0012"
        let usage = try parse(extra: charge, url: endpoint)
        XCTAssertEqual(usage.estimatedUSD, 0.0012, accuracy: 1e-12)
        XCTAssertEqual(usage.inputTokens, 105)
        XCTAssertEqual(usage.cachedReadTokens, 20)
        XCTAssertEqual(usage.cacheWriteTokens, 5)
        XCTAssertEqual(usage.outputTokens, 10)
        let estimate = JarvisPrompts.estimateCostUSD(modelID: model, uncachedInput: 100, cachedRead: 20, cacheWrite: 5, output: 10)
        XCTAssertEqual(try parse(extra: "", url: endpoint).estimatedUSD, estimate)
        XCTAssertEqual(try parse(extra: charge, url: nil).estimatedUSD, estimate)
    }

    func testCustomOpenAIClientSendsBensonAttributionHeaders() throws {
        let endpoint = try XCTUnwrap(CustomOpenAIClient.resolvedEndpointURL(from: OpenRouterCatalog.baseURL))
        let payload = LLMRequestPayload(
            systemPrompt: "sys",
            messages: [ConversationMessage(role: .user, text: "open notes")],
            tier: .vision,
            modelID: "openai/gpt-5",
            apiKey: "or-test-key",
            customBaseURL: OpenRouterCatalog.baseURL
        )
        for streaming in [false, true] {
            let req = try CustomOpenAIClient.shared.makeURLRequest(
                payload: payload,
                endpointURL: endpoint,
                streaming: streaming
            )
            XCTAssertEqual(req.value(forHTTPHeaderField: "Authorization"), "Bearer or-test-key")
            XCTAssertEqual(req.value(forHTTPHeaderField: "X-Title"), "Benson")
            XCTAssertEqual(req.value(forHTTPHeaderField: "HTTP-Referer"), "https://github.com/kenveroworks/benson")
        }
    }

    func testCatalogPricingAndChatModelFiltering() throws {
        let data = Data("""
        {"data":[
            {"id":"anthropic/claude-haiku-5.5","name":"Claude Haiku 5.5","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"],"pricing":{"prompt":"0.0000001","completion":"0.0000005"}},
            {"id":"openrouter/auto","name":"Auto Router","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"],"pricing":{"prompt":"-1","completion":"-1"}},
            {"id":"free/vision","name":"Free Vision","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"],"pricing":{"prompt":"0","completion":"0"}},
            {"id":"google/gemini-image","name":"Gemini Image","architecture":{"input_modalities":["text","image"],"output_modalities":["text","image"]},"supported_parameters":["tools"],"pricing":{"prompt":"0.0000003","completion":"0.00003","image":"0"}},
            {"id":"bfl/flux-pro","name":"Flux Pro","architecture":{"input_modalities":["text"],"output_modalities":["image"]},"supported_parameters":[],"pricing":{"image":"0.04"}},
            {"id":"bfl/flux-pro:batch","name":"Flux Batch","architecture":{"input_modalities":["text"],"output_modalities":["image"]},"supported_parameters":[],"pricing":{"image":"0.02"}}
        ]}
        """.utf8)
        let catalog = try OpenRouterCatalog.catalog(from: data)

        let haiku = try XCTUnwrap(catalog.chatModels.first(where: { $0.id == "anthropic/claude-haiku-5.5" }))
        XCTAssertEqual(haiku.chatPriceLabel, "$0.10/$0.50 /M")

        let autoRouter = try XCTUnwrap(catalog.chatModels.first(where: { $0.id == "openrouter/auto" }))
        XCTAssertNil(autoRouter.chatPriceLabel)

        let freeVision = try XCTUnwrap(catalog.chatModels.first(where: { $0.id == "free/vision" }))
        XCTAssertEqual(freeVision.chatPriceLabel, "Free")

        // Only models that see images, reply in text and call tools are listed; image-only models are not.
        XCTAssertEqual(
            catalog.chatModels.map(\.id),
            ["openrouter/auto", "anthropic/claude-haiku-5.5", "free/vision", "google/gemini-image"]
        )

        XCTAssertEqual(OpenRouterCatalog.deepModelID(for: "anthropic/claude-haiku-5.5", useDeepEscalation: false), "anthropic/claude-haiku-5.5")
        XCTAssertEqual(OpenRouterCatalog.deepModelID(for: "anthropic/claude-haiku-5.5", useDeepEscalation: true), "anthropic/claude-sonnet-5.5")
        XCTAssertEqual(OpenRouterCatalog.deepModelID(for: "openai/gpt-5", useDeepEscalation: true), "openai/gpt-5")
    }

    func testSchemaHasNoImageGeneration() throws {
        let schema = JarvisPrompts.executeBatchJSONSchema
        let props = try XCTUnwrap(schema["properties"] as? [String: Any])
        let actions = try XCTUnwrap(props["actions"] as? [String: Any])
        let items = try XCTUnwrap(actions["items"] as? [String: Any])
        let itemProps = try XCTUnwrap(items["properties"] as? [String: Any])
        let opEnum = try XCTUnwrap((itemProps["op"] as? [String: Any])?["enum"] as? [String])
        XCTAssertFalse(opEnum.contains("generate_image"))
        XCTAssertNil(itemProps["aspect_ratio"])
    }
}
