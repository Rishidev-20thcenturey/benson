import Foundation
import XCTest
@testable import JarvisCore

/// Key handling for Local / Custom endpoints: where a saved key may be sent, and what the user is
/// told when a server turns a request away.
final class CustomEndpointAuthTests: XCTestCase {

    func testKeyCheckFollowsTheChatClientRule() throws {
        // HTTPS anywhere, and plain HTTP to this Mac (a keyed local server such as oMLX).
        let cloud = try XCTUnwrap(APIKeyValidator.makeRequest(provider: .custom(baseURL: "https://api.groq.com/openai/v1"), key: " k "))
        XCTAssertEqual(cloud.url?.absoluteString, "https://api.groq.com/openai/v1/models")
        XCTAssertEqual(cloud.value(forHTTPHeaderField: "Authorization"), "Bearer k")

        let local = try XCTUnwrap(APIKeyValidator.makeRequest(provider: .custom(baseURL: "http://127.0.0.1:8000/v1/"), key: "omlx-key"))
        XCTAssertEqual(local.url?.absoluteString, "http://127.0.0.1:8000/v1/models")
        XCTAssertEqual(local.value(forHTTPHeaderField: "Authorization"), "Bearer omlx-key")

        // A full chat URL still resolves to the models list.
        let full = try XCTUnwrap(APIKeyValidator.makeRequest(provider: .custom(baseURL: "http://localhost:1234/v1/chat/completions"), key: "k"))
        XCTAssertEqual(full.url?.absoluteString, "http://localhost:1234/v1/models")

        // Never in plaintext to another machine, not even to check the key.
        XCTAssertNil(APIKeyValidator.makeRequest(provider: .custom(baseURL: "http://192.168.1.50:8000/v1"), key: "k"))
        XCTAssertNil(APIKeyValidator.makeRequest(provider: .custom(baseURL: "http://example.com/v1"), key: "k"))
        XCTAssertNil(APIKeyValidator.makeRequest(provider: .custom(baseURL: "ftp://localhost/v1"), key: "k"))
    }

    func testChatRequestSendsKeyToLoopbackButNotWithoutOne() throws {
        let endpoint = try XCTUnwrap(CustomOpenAIClient.resolvedEndpointURL(from: "http://127.0.0.1:8000/v1"))
        func request(key: String) throws -> URLRequest {
            try CustomOpenAIClient.shared.makeURLRequest(
                payload: LLMRequestPayload(
                    systemPrompt: "sys",
                    messages: [ConversationMessage(role: .user, text: "open notes")],
                    tier: .vision,
                    modelID: "local-model",
                    apiKey: key,
                    customBaseURL: "http://127.0.0.1:8000/v1"
                ),
                endpointURL: endpoint,
                isLocal: CustomOpenAIClient.isLocalEndpoint(endpoint)
            )
        }
        XCTAssertEqual(try request(key: "omlx-key").value(forHTTPHeaderField: "Authorization"), "Bearer omlx-key")
        XCTAssertNil(try request(key: "").value(forHTTPHeaderField: "Authorization"))
    }

    func testDetectModelsLooksForOllamaUnlessAServerIsSet() {
        // Blank, or the untouched OpenRouter default: look for Ollama, and send it no key.
        for untouched in [nil, "", "   ", "https://openrouter.ai/api/v1", "https://OpenRouter.ai/api/v1/"] {
            let target = CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: untouched)
            XCTAssertEqual(target.baseURL, "http://localhost:11434/v1", "\(untouched ?? "nil")")
            XCTAssertTrue(target.isFallback, "\(untouched ?? "nil")")
        }
        // A server the user set is probed as given.
        for configured in ["http://127.0.0.1:8000/v1", "http://localhost:1234/v1", "https://ai-gateway.vercel.sh/v1"] {
            let target = CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: " \(configured) ")
            XCTAssertEqual(target.baseURL, configured)
            XCTAssertFalse(target.isFallback, configured)
        }
        // A lookalike host is not the OpenRouter default.
        XCTAssertFalse(CustomOpenAIClient.modelDetectionTarget(configuredBaseURL: "https://notopenrouter.ai/v1").isFallback)
    }

    func testAuthHintIsOnlyAddedForLocalServers() {
        // A cloud provider's own error body is left alone: its key may live on another Settings tab.
        XCTAssertNil(CustomOpenAIClient.authenticationFailureHint(status: 401, isLocal: false))
        XCTAssertEqual(CustomOpenAIClient.describeHTTPFailure(status: 401, body: "{\"error\":\"bad key\"}", isLocal: false), "{\"error\":\"bad key\"}")
        XCTAssertEqual(CustomOpenAIClient.describeHTTPFailure(status: 403, body: "", isLocal: false), "")

        // The hint never hides the server's JSON from the error classifier.
        let described = CustomOpenAIClient.describeHTTPFailure(
            status: 401,
            body: "{\"error\":{\"message\":\"API key required\",\"type\":\"authentication_error\"}}",
            isLocal: true
        )
        XCTAssertEqual(LLMErrorClassifier.parseErrorBody(described).message, "API key required")
        XCTAssertEqual(LLMErrorClassifier.kind(of: LLMClientError.httpError(401, described)), .invalidKey)
        XCTAssertFalse(described.contains("\u{2014}"))
    }

    func testRejectedCustomEndpointMessageCoversAMissingKey() throws {
        // Raw path and classified path both say a key may be needed, since a keyless request to a
        // keyed local server is not "your key was rejected".
        let raw = try XCTUnwrap(ErrorPresenter.present(rawReply: "API error: API HTTP 401: API key required", provider: .custom))
        XCTAssertEqual(raw.kind, .rejectedKey)
        XCTAssertTrue(raw.message.contains("needs an API key"), raw.message)
        XCTAssertEqual(raw.action, .openSettings)

        let classified = ErrorPresenter.present(
            classification: LLMErrorPresentation(kind: .invalidKey, message: "Custom rejected your API key. Check or replace it in Settings."),
            provider: .custom
        )
        XCTAssertEqual(classified.message, raw.message)
        XCTAssertEqual(classified.pillLabel, "Key rejected")

        // Other providers keep their own wording.
        let anthropic = try XCTUnwrap(ErrorPresenter.present(rawReply: "API error: API HTTP 401: invalid x-api-key", provider: .anthropic))
        XCTAssertTrue(anthropic.message.contains("Anthropic API key was rejected"), anthropic.message)
        let classifiedAnthropic = ErrorPresenter.present(
            classification: LLMErrorPresentation(kind: .invalidKey, message: "Anthropic rejected your API key. Check or replace it in Settings."),
            provider: .anthropic
        )
        XCTAssertEqual(classifiedAnthropic.message, "Anthropic rejected your API key. Check or replace it in Settings.")
    }
}
