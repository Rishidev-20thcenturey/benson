import Foundation
import XCTest
@testable import JarvisCore

final class ErrorPresentationTests: XCTestCase {

    func testRawProviderFailuresBecomePlainSentencesWithOneAction() {
        let rejected = ErrorPresenter.present(
            rawReply: "API error: API HTTP 401: {\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}",
            provider: .anthropic
        )
        XCTAssertEqual(rejected?.kind, .rejectedKey)
        XCTAssertEqual(rejected?.actionLabel, "Fix Key")
        XCTAssertEqual(rejected?.action, .openSettings)
        XCTAssertEqual(rejected?.pillLabel, "Key rejected")
        XCTAssertFalse(rejected?.message.contains("{") ?? true, "No raw JSON in the user-facing sentence")
        XCTAssertTrue(rejected?.message.contains("Anthropic") ?? false)

        let credits = ErrorPresenter.present(
            rawReply: "API error: API HTTP 400: {\"error\":{\"message\":\"Your credit balance is too low to access the Anthropic API.\"}}",
            provider: .anthropic
        )
        XCTAssertEqual(credits?.kind, .noCredits)
        XCTAssertEqual(credits?.actionLabel, "Open Billing")
        XCTAssertEqual(credits?.action, .openURL("https://console.anthropic.com/settings/billing"))

        let openAIQuota = ErrorPresenter.present(rawReply: "API error: API HTTP 429: {\"error\":{\"code\":\"insufficient_quota\"}}", provider: .openAI)
        XCTAssertEqual(openAIQuota?.kind, .noCredits)
        XCTAssertTrue(openAIQuota?.message.contains("OpenAI") ?? false)

        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: API HTTP 429: rate_limit_error", provider: .anthropic)?.kind, .rateLimited)
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: API HTTP 529: {\"error\":{\"type\":\"overloaded_error\"}}", provider: .anthropic)?.kind, .overloaded)
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: API HTTP 403: permission_error", provider: .anthropic)?.pillLabel, "Key not allowed")
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: API HTTP 404: model_not_found", provider: .custom)?.kind, .modelUnavailable)
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: The Internet connection appears to be offline.", provider: .anthropic)?.kind, .offline)
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: The request timed out.", provider: .anthropic)?.kind, .timedOut)
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: API HTTP 500: internal", provider: .anthropic)?.kind, .serverError)
        XCTAssertEqual(ErrorPresenter.present(rawReply: "API error: something unexpected", provider: .anthropic)?.kind, .generic)

        let missing = ErrorPresenter.present(
            rawReply: "No API key saved. Click Benson in the menu bar to add Anthropic or OpenAI.",
            provider: .anthropic
        )
        XCTAssertEqual(missing?.kind, .missingKey)
        XCTAssertEqual(missing?.actionLabel, "Add Key")

        // Ordinary replies are never rewritten.
        XCTAssertNil(ErrorPresenter.present(rawReply: "Opened YouTube.", provider: .anthropic))
        XCTAssertNil(ErrorPresenter.present(rawReply: "I got an error message on screen: HTTP 500", provider: .anthropic))

        XCTAssertEqual(ErrorPresenter.httpStatus(in: "API HTTP 401: nope"), 401)
        XCTAssertNil(ErrorPresenter.httpStatus(in: "API HTTP 40"))
        XCTAssertNil(ErrorPresenter.httpStatus(in: "no status here"))
    }

    func testHeardLineIsAppendedOnceAndClipped() {
        XCTAssertEqual(AppState.replyWithHeardLine("Which one?", heard: nil), "Which one?")
        XCTAssertEqual(AppState.replyWithHeardLine("Which one?", heard: "  "), "Which one?")
        XCTAssertEqual(AppState.replyWithHeardLine("Which one?", heard: "open the report"), "Which one?\nHeard: \"open the report\"")
        // Recalling a reply that already carries the line never doubles it.
        let once = AppState.replyWithHeardLine("Which one?", heard: "open the report")
        XCTAssertEqual(AppState.replyWithHeardLine(once, heard: "something else"), once)
        let long = String(repeating: "word ", count: 40)
        let clipped = AppState.replyWithHeardLine("Sorry?", heard: long)
        XCTAssertLessThan(clipped.count, 110)
        XCTAssertTrue(clipped.hasSuffix("…\""))
    }

    func testKeyValidationRequestShapeAndInterpretation() throws {
        let anthropic = try XCTUnwrap(APIKeyValidator.makeRequest(provider: .anthropic, key: " sk-ant-test "))
        XCTAssertEqual(anthropic.httpMethod, "GET")
        XCTAssertEqual(anthropic.url?.absoluteString, "https://api.anthropic.com/v1/models")
        XCTAssertEqual(anthropic.value(forHTTPHeaderField: "x-api-key"), "sk-ant-test")
        XCTAssertEqual(anthropic.value(forHTTPHeaderField: "anthropic-version"), "2023-06-01")
        XCTAssertNil(anthropic.httpBody, "Validation sends no prompt, screenshot or user data")

        let openAI = try XCTUnwrap(APIKeyValidator.makeRequest(provider: .openAI, key: "sk-test"))
        XCTAssertEqual(openAI.url?.absoluteString, "https://api.openai.com/v1/models")
        XCTAssertEqual(openAI.value(forHTTPHeaderField: "Authorization"), "Bearer sk-test")

        let custom = try XCTUnwrap(APIKeyValidator.makeRequest(provider: .custom(baseURL: "https://openrouter.ai/api/v1/"), key: "k"))
        XCTAssertEqual(custom.url?.absoluteString, "https://openrouter.ai/api/v1/models")
        XCTAssertNil(APIKeyValidator.makeRequest(provider: .anthropic, key: "   "))
        XCTAssertNil(APIKeyValidator.makeRequest(provider: .custom(baseURL: "ftp://example.com"), key: "k"))
        XCTAssertNil(APIKeyValidator.makeRequest(provider: .custom(baseURL: ""), key: "k"))

        XCTAssertEqual(APIKeyValidator.interpret(statusCode: 200, body: "{}"), .valid)
        XCTAssertEqual(APIKeyValidator.interpret(statusCode: 401, body: "authentication_error"), .rejected)
        XCTAssertEqual(APIKeyValidator.interpret(statusCode: 402, body: "billing_error"), .noCredits)
        XCTAssertEqual(APIKeyValidator.interpret(statusCode: 429, body: "rate_limit_error"), .valid, "A rate limit proves the key was accepted")
        XCTAssertEqual(APIKeyValidator.interpret(statusCode: 429, body: "insufficient_quota"), .noCredits)
        XCTAssertFalse(APIKeyValidator.interpret(statusCode: 403, body: "permission_error").isProblem, "A restricted key is not called wrong")
        XCTAssertFalse(APIKeyValidator.interpret(statusCode: 503, body: "").isProblem, "An outage must not be reported as a bad key")
        XCTAssertTrue(APIKeyCheckResult.rejected.isProblem)
        XCTAssertTrue(APIKeyCheckResult.noCredits.isProblem)
        XCTAssertTrue(APIKeyCheckResult.rejected.note.contains("rejected"))
        XCTAssertTrue(APIKeyCheckResult.inconclusive("offline").note.contains("offline"))
    }

    func testVoiceOverPhaseAnnouncements() {
        XCTAssertEqual(AccessibilityAnnouncer.phaseAnnouncement(from: .sleeping, to: .listening), "Benson is listening")
        XCTAssertEqual(AccessibilityAnnouncer.phaseAnnouncement(from: .listening, to: .thinking), "Benson is thinking")
        XCTAssertEqual(AccessibilityAnnouncer.phaseAnnouncement(from: .thinking, to: .acting), "Benson is working")
        XCTAssertEqual(AccessibilityAnnouncer.phaseAnnouncement(from: .acting, to: .sleeping), "Benson is done")
        XCTAssertEqual(AccessibilityAnnouncer.phaseAnnouncement(from: .thinking, to: .error), "Benson hit a problem")
        // Multi-step tasks alternate between thinking and acting: that must not chatter.
        XCTAssertNil(AccessibilityAnnouncer.phaseAnnouncement(from: .acting, to: .thinking))
        XCTAssertNil(AccessibilityAnnouncer.phaseAnnouncement(from: .acting, to: .acting))
        // The confirmation card announces itself, and going idle from listening is silent.
        XCTAssertNil(AccessibilityAnnouncer.phaseAnnouncement(from: .acting, to: .confirming))
        XCTAssertNil(AccessibilityAnnouncer.phaseAnnouncement(from: .listening, to: .sleeping))
    }
}
