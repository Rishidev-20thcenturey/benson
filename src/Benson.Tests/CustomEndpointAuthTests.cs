using Benson.Core.Models;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// Key handling for Local / Custom endpoints: where a saved key may be sent, and what the user is told when
/// a server turns a request away.
/// </summary>
[TestFixture]
public sealed class CustomEndpointAuthTests
{
    private static LLMRequestPayload Payload(string apiKey, string baseUrl) => new(
        SystemPrompt: "sys",
        Messages: [new ConversationMessage(ConversationRole.User, "hi")],
        ModelId: "local-model",
        ApiKey: apiKey,
        Tier: ModelTier.Fast,
        ReasoningEffort: ReasoningEffortLevel.Lowest,
        CustomBaseUrl: baseUrl);

    [Test]
    public void KeyIsSentOverHttpsAndLoopbackOnly()
    {
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("https://api.example.com/v1")), Is.True);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("http://127.0.0.1:8000/v1")), Is.True);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("http://localhost:1234/v1")), Is.True);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("http://[::1]:8080/v1")), Is.True);

        // Never in plaintext to another machine, never without a key.
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("http://192.168.1.50:8000/v1")), Is.False);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("http://example.com/v1")), Is.False);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("", new Uri("http://127.0.0.1:8000/v1")), Is.False);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey(null, new Uri("https://api.example.com/v1")), Is.False);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", null), Is.False);
        Assert.That(CustomOpenAIClient.ShouldAttachBearerKey("k", new Uri("ftp://localhost/v1")), Is.False);
    }

    [Test]
    public void ChatRequestSendsKeyToAKeyedLocalServer()
    {
        const string baseUrl = "http://127.0.0.1:1234/v1";
        var uri = CustomOpenAIClient.ResolvedEndpointUrl(baseUrl);
        Assert.That(uri, Is.Not.Null);

        using var keyed = CustomOpenAIClient.BuildHttpRequest(Payload("lm-studio-key", baseUrl), uri!, isLocal: true);
        Assert.That(keyed.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer lm-studio-key"));

        using var keyless = CustomOpenAIClient.BuildHttpRequest(Payload("", baseUrl), uri!, isLocal: true);
        Assert.That(keyless.Headers.Contains("Authorization"), Is.False);
    }

    [Test]
    public void KeyCheckFollowsTheChatClientRule()
    {
        using var local = ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom("http://127.0.0.1:1234/v1/"), " lm-studio-key ");
        Assert.That(local, Is.Not.Null);
        Assert.That(local!.RequestUri?.AbsoluteUri, Is.EqualTo("http://127.0.0.1:1234/v1/models"));
        Assert.That(local.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer lm-studio-key"));

        using var cloud = ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom("https://api.example.com/v1"), "k");
        Assert.That(cloud, Is.Not.Null);
        Assert.That(cloud!.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer k"));

        // No request at all for plain HTTP to another machine.
        Assert.That(ApiKeyValidator.BuildRequest(ApiKeyValidationTarget.Custom("http://192.168.1.50:8000/v1"), "k"), Is.Null);
    }

    [Test]
    public void RejectedCustomEndpointMessageCoversAMissingKey()
    {
        // A keyless request to a keyed local server is not "your key was rejected".
        var raw = ErrorPresenter.Present("API error: API HTTP 401: API key required", LLMProviderChoice.Custom);
        Assert.That(raw, Is.Not.Null);
        Assert.That(raw!.Kind, Is.EqualTo(FriendlyErrorKind.RejectedKey));
        Assert.That(raw.Message, Does.Contain("needs an API key"));
        Assert.That(raw.Message, Does.Not.Contain("\u2014"));

        var classified = ErrorPresenter.Present(
            new LlmErrorPresentation(LlmErrorKind.InvalidKey, "Custom rejected your API key. Check or replace it in Settings."),
            LLMProviderChoice.Custom);
        Assert.That(classified.Message, Is.EqualTo(raw.Message));
        Assert.That(classified.PillLabel, Is.EqualTo("Key rejected"));

        // Other providers keep their own wording.
        var anthropic = ErrorPresenter.Present("API error: API HTTP 401: invalid x-api-key", LLMProviderChoice.Anthropic);
        Assert.That(anthropic!.Message, Does.Contain("Anthropic API key was rejected"));
        var classifiedAnthropic = ErrorPresenter.Present(
            new LlmErrorPresentation(LlmErrorKind.InvalidKey, "Anthropic rejected your API key. Check or replace it in Settings."),
            LLMProviderChoice.Anthropic);
        Assert.That(classifiedAnthropic.Message, Is.EqualTo("Anthropic rejected your API key. Check or replace it in Settings."));
    }
}
