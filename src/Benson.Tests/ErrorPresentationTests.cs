using System.Net;
using System.Text;
using Benson.Core.Models;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class ErrorPresentationTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Test]
    public void OpenRouterRawErrorPresentationAndBillingUrl()
    {
        var credits = ErrorPresenter.Present("API error: API HTTP 402: payment required", LLMProviderChoice.OpenRouter);
        Assert.That(credits, Is.Not.Null);
        Assert.That(credits!.Kind, Is.EqualTo(FriendlyErrorKind.NoCredits));
        Assert.That(credits.PillLabel, Is.EqualTo("No credits"));
        Assert.That(credits.ActionLabel, Is.EqualTo("Open Billing"));
        Assert.That(credits.Action, Is.EqualTo(FriendlyErrorAction.OpenUrl("https://openrouter.ai/credits")));
        Assert.That(credits.Message, Does.Contain("OpenRouter"));

        var rejected = ErrorPresenter.Present("API error: API HTTP 401: invalid key", LLMProviderChoice.OpenRouter);
        Assert.That(rejected, Is.Not.Null);
        Assert.That(rejected!.Kind, Is.EqualTo(FriendlyErrorKind.RejectedKey));
        Assert.That(rejected.PillLabel, Is.EqualTo("Key rejected"));
        Assert.That(rejected.ActionLabel, Is.EqualTo("Fix Key"));
        Assert.That(rejected.Action, Is.EqualTo(FriendlyErrorAction.OpenSettings()));
        Assert.That(rejected.Message, Does.Contain("OpenRouter"));

        var missing = ErrorPresenter.Present("No API key saved.", LLMProviderChoice.OpenRouter);
        Assert.That(missing, Is.Not.Null);
        Assert.That(missing!.Kind, Is.EqualTo(FriendlyErrorKind.MissingKey));
        Assert.That(missing.Message, Does.Contain("OpenRouter"));

        // Ordinary replies are never rewritten.
        Assert.That(ErrorPresenter.Present("Opened YouTube.", LLMProviderChoice.OpenRouter), Is.Null);
        Assert.That(ErrorPresenter.Present("I got an error message on screen: HTTP 500", LLMProviderChoice.Anthropic), Is.Null);

        Assert.That(ErrorPresenter.HttpStatus("API HTTP 401: nope"), Is.EqualTo(401));
        Assert.That(ErrorPresenter.HttpStatus("API HTTP 40"), Is.Null);
        Assert.That(ErrorPresenter.HttpStatus("no status here"), Is.Null);
    }

    [Test]
    public void ClassificationPresentationMapsEveryLlmErrorKind()
    {
        FriendlyError Classify(LlmErrorKind kind, LLMProviderChoice provider = LLMProviderChoice.Anthropic, string message = "Classified message.") =>
            ErrorPresenter.Present(new LlmErrorPresentation(kind, message), provider);

        var invalid = Classify(LlmErrorKind.InvalidKey);
        Assert.That(invalid.PillLabel, Is.EqualTo("Key rejected"));
        Assert.That(invalid.ActionLabel, Is.EqualTo("Fix Key"));
        Assert.That(invalid.Action, Is.EqualTo(FriendlyErrorAction.OpenSettings()));
        Assert.That(invalid.Message, Is.EqualTo("Classified message."));

        var perm = Classify(LlmErrorKind.Permission);
        Assert.That(perm.PillLabel, Is.EqualTo("Key rejected"));
        Assert.That(perm.ActionLabel, Is.EqualTo("Fix Key"));
        Assert.That(perm.Action, Is.EqualTo(FriendlyErrorAction.OpenSettings()));

        var openRouterBilling = Classify(LlmErrorKind.Billing, LLMProviderChoice.OpenRouter);
        Assert.That(openRouterBilling.PillLabel, Is.EqualTo("No credits"));
        Assert.That(openRouterBilling.ActionLabel, Is.EqualTo("Open Billing"));
        Assert.That(openRouterBilling.Action, Is.EqualTo(FriendlyErrorAction.OpenUrl("https://openrouter.ai/credits")));

        var customBilling = Classify(LlmErrorKind.Billing, LLMProviderChoice.Custom);
        Assert.That(customBilling.PillLabel, Is.EqualTo("No credits"));
        Assert.That(customBilling.ActionLabel, Is.Null);
        Assert.That(customBilling.Action, Is.Null);

        Assert.That(Classify(LlmErrorKind.RateLimited).PillLabel, Is.EqualTo("Rate limited"));
        Assert.That(Classify(LlmErrorKind.Overloaded).PillLabel, Is.EqualTo("Busy"));
        Assert.That(Classify(LlmErrorKind.Offline).PillLabel, Is.EqualTo("Offline"));
        Assert.That(Classify(LlmErrorKind.Network).PillLabel, Is.EqualTo("Offline"));
        Assert.That(Classify(LlmErrorKind.Timeout).PillLabel, Is.EqualTo("Timed out"));

        var modelErr = Classify(LlmErrorKind.ModelNotFound);
        Assert.That(modelErr.PillLabel, Is.EqualTo("Model error"));
        Assert.That(modelErr.ActionLabel, Is.EqualTo("Open Settings"));
        Assert.That(modelErr.Action, Is.EqualTo(FriendlyErrorAction.OpenSettings()));

        Assert.That(Classify(LlmErrorKind.RequestTooLarge).PillLabel, Is.EqualTo("Too large"));
        Assert.That(Classify(LlmErrorKind.Refusal).PillLabel, Is.EqualTo("Refused"));
        Assert.That(Classify(LlmErrorKind.ServerError).PillLabel, Is.EqualTo("Server error"));
        Assert.That(Classify(LlmErrorKind.BadRequest).PillLabel, Is.EqualTo("Error"));
        Assert.That(Classify(LlmErrorKind.Truncated).PillLabel, Is.EqualTo("Error"));
        Assert.That(Classify(LlmErrorKind.InvalidOutput).PillLabel, Is.EqualTo("Error"));
        Assert.That(Classify(LlmErrorKind.Unknown).PillLabel, Is.EqualTo("Error"));

        var missing = Classify(LlmErrorKind.MissingKey, message: "");
        Assert.That(missing.PillLabel, Is.EqualTo("No API key"));
        Assert.That(missing.ActionLabel, Is.EqualTo("Add Key"));
        Assert.That(missing.Action, Is.EqualTo(FriendlyErrorAction.OpenSettings()));
        Assert.That(missing.Message, Does.Contain("OpenRouter"));

        var endpoint = Classify(LlmErrorKind.InvalidEndpoint);
        Assert.That(endpoint.PillLabel, Is.EqualTo("Error"));
        Assert.That(endpoint.ActionLabel, Is.EqualTo("Open Settings"));
        Assert.That(endpoint.Action, Is.EqualTo(FriendlyErrorAction.OpenSettings()));

        // Ensure zero em/en dashes across every kind.
        foreach (LlmErrorKind kind in Enum.GetValues<LlmErrorKind>())
        {
            var fe = Classify(kind, LLMProviderChoice.OpenRouter, message: "");
            Assert.That(fe.Message, Does.Not.Contain("\u2014"));
            Assert.That(fe.Message, Does.Not.Contain("\u2013"));
        }
    }

    [Test]
    public async Task ApiKeyValidatorRequestShapesInterpretationAndLiveProbe()
    {
        using var ant = ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Anthropic, " sk-ant-test ");
        Assert.That(ant, Is.Not.Null);
        Assert.That(ant!.Method, Is.EqualTo(HttpMethod.Get));
        Assert.That(ant.RequestUri?.AbsoluteUri, Is.EqualTo("https://api.anthropic.com/v1/models"));
        Assert.That(ant.Headers.GetValues("x-api-key").Single(), Is.EqualTo("sk-ant-test"));
        Assert.That(ant.Headers.GetValues("anthropic-version").Single(), Is.EqualTo("2023-06-01"));
        Assert.That(ant.Content, Is.Null);

        using var oai = ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.OpenAI, "sk-test");
        Assert.That(oai, Is.Not.Null);
        Assert.That(oai!.RequestUri?.AbsoluteUri, Is.EqualTo("https://api.openai.com/v1/models"));
        Assert.That(oai.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer sk-test"));

        using var or = ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.OpenRouter, " sk-or-v1-test ");
        Assert.That(or, Is.Not.Null);
        Assert.That(or!.Method, Is.EqualTo(HttpMethod.Get));
        Assert.That(or.RequestUri?.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/key"));
        Assert.That(or.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer sk-or-v1-test"));
        Assert.That(or.Headers.GetValues("X-Title").Single(), Is.EqualTo("Benson"));
        Assert.That(or.Headers.GetValues("HTTP-Referer").Single(), Is.EqualTo("https://github.com/kenveroworks/benson"));

        using var custom = ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom("https://api.example.com/v1/"), "k");
        Assert.That(custom, Is.Not.Null);
        Assert.That(custom!.RequestUri?.AbsoluteUri, Is.EqualTo("https://api.example.com/v1/models"));

        Assert.That(ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.OpenRouter, "   "), Is.Null);
        Assert.That(ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom("ftp://example.com"), "k"), Is.Null);
        Assert.That(ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom("http://example.com/v1"), "k"), Is.Null);
        Assert.That(ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom(""), "k"), Is.Null);

        Assert.That(ApiKeyValidator.Interpret(200, "{}"), Is.EqualTo(ApiKeyCheckResult.Valid));
        Assert.That(ApiKeyValidator.Interpret(401, "authentication_error"), Is.EqualTo(ApiKeyCheckResult.Rejected));
        Assert.That(ApiKeyValidator.Interpret(402, "billing_error"), Is.EqualTo(ApiKeyCheckResult.NoCredits));
        Assert.That(ApiKeyValidator.Interpret(403, "", LLMProviderChoice.OpenRouter), Is.EqualTo(ApiKeyCheckResult.Rejected));
        Assert.That(ApiKeyValidator.Interpret(403, "permission_error", LLMProviderChoice.Anthropic).IsProblem, Is.False);
        Assert.That(ApiKeyValidator.Interpret(429, "rate_limit_error"), Is.EqualTo(ApiKeyCheckResult.Valid));
        Assert.That(ApiKeyValidator.Interpret(429, "insufficient_quota"), Is.EqualTo(ApiKeyCheckResult.NoCredits));
        Assert.That(ApiKeyValidator.Interpret(503, "").IsProblem, Is.False);

        using var http = new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        }));
        var live = await ApiKeyValidator.ValidateAsync(ApiKeyValidationTarget.OpenRouter, "sk-or-v1-live", http);
        Assert.That(live, Is.EqualTo(ApiKeyCheckResult.Valid));
        Assert.That(live.Note, Does.Contain("verified"));
    }

    [Test]
    public void PhaseAnnouncementsAndSettingsSupportHelpers()
    {
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Sleeping, JarvisPhase.Listening), Is.EqualTo("Benson is listening"));
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Listening, JarvisPhase.Thinking), Is.EqualTo("Benson is thinking"));
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Acting, JarvisPhase.Thinking), Is.Null);
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Thinking, JarvisPhase.Acting), Is.EqualTo("Benson is working"));
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Acting, JarvisPhase.Sleeping), Is.EqualTo("Benson is done"));
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Thinking, JarvisPhase.Error), Is.EqualTo("Benson hit a problem"));
        Assert.That(AccessibilityAnnouncer.PhaseAnnouncement(JarvisPhase.Listening, JarvisPhase.Paused), Is.EqualTo("Benson is paused"));

        Assert.That(SimpleEffortLevel.Fast.ToReasoningEffort(), Is.EqualTo(ReasoningEffortLevel.Lowest));
        Assert.That(ReasoningEffortLevel.Max.ToSimpleEffort(), Is.EqualTo(SimpleEffortLevel.Thorough));
        Assert.That(WakePhraseChoice.From("  Hey   Benson "), Is.EqualTo(WakePhraseChoice.FromPreset("hey benson")));
        Assert.That(WakePhraseChoice.From("jarvis").IsCustom, Is.True);

        string redacted = DiagnosticsReport.RedactLogLine("[12:34:56] User: open my bank statement");
        Assert.That(redacted, Is.EqualTo("[12:34:56] User: [4 words]"));
    }
}
