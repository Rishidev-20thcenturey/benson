using System.Net;
using System.Text;
using System.Text.Json;
using Benson.Core.Models;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class OpenRouterTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    [SetUp]
    public void SetUp()
    {
        AnthropicClient.ResetRuntimeFlagsForTesting();
    }

    [Test]
    public void CatalogFiltersVisionToolModelsDeduplicatesSortsAndSearches()
    {
        const string json = """
        {"data":[
            {"id":"vendor/zebra", "name":"Zebra Vision", "architecture":{"input_modalities":["text","image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"vendor/bright", "name":"Alpha Vision Plus", "architecture":{"input_modalities":["text","image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"vendor/bright", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"vendor/bright:batch", "name":"Batch Model", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"vendor/no-name", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"", "name":"Empty Id", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"chat", "architecture":{"input_modalities":["text"],"output_modalities":["text"]}, "supported_parameters":["tools"]},
            {"id":"draw", "architecture":{"input_modalities":["image"],"output_modalities":["image"]}, "supported_parameters":["tools"]},
            {"id":"vision", "architecture":{"input_modalities":["image"],"output_modalities":["text"]}, "supported_parameters":[]},
            {"id":"incomplete"}
        ]}
        """;

        var models = OpenRouterCatalog.ParseModels(Encoding.UTF8.GetBytes(json));

        Assert.That(models.Select(m => m.Id).ToArray(), Is.EqualTo(new[] { "vendor/bright", "vendor/no-name", "vendor/zebra" }));
        Assert.That(models[0].Name, Is.EqualTo("Alpha Vision Plus"));
        Assert.That(models[1].Name, Is.EqualTo("vendor/no-name"));
        Assert.That(models[0].Matches(""), Is.True);
        Assert.That(models[0].Matches("VISION"), Is.True);
        Assert.That(models[0].Matches("vendor/BRIGHT"), Is.True);
        Assert.That(models[0].Matches("other"), Is.False);
    }

    [Test]
    public void ConstantsAndAnthropicMessagesApiRoutingDetection()
    {
        Assert.That(OpenRouterCatalog.BaseUrl, Is.EqualTo("https://openrouter.ai/api/v1"));
        Assert.That(OpenRouterCatalog.DefaultModel, Is.EqualTo("anthropic/claude-haiku-5.5"));
        Assert.That(OpenRouterCatalog.AppTitle, Is.EqualTo("Benson"));
        Assert.That(OpenRouterCatalog.AppReferer, Is.EqualTo("https://github.com/kenveroworks/benson"));

        Assert.That(OpenRouterCatalog.UsesAnthropicMessagesApi("anthropic/claude-haiku-5.5"), Is.True);
        Assert.That(OpenRouterCatalog.UsesAnthropicMessagesApi("  ANTHROPIC/claude-sonnet-5.5  "), Is.True);
        Assert.That(OpenRouterCatalog.UsesAnthropicMessagesApi("openai/gpt-5"), Is.False);
        Assert.That(OpenRouterCatalog.UsesAnthropicMessagesApi("google/gemini-2.5-pro"), Is.False);
        Assert.That(OpenRouterCatalog.UsesAnthropicMessagesApi(""), Is.False);
        Assert.That(OpenRouterCatalog.UsesAnthropicMessagesApi(null), Is.False);
    }

    [Test]
    public async Task FetchAsyncSendsRankingHeadersAndNeverSendsAuthorization()
    {
        const string catalogJson = """
        {"data":[
            {"id":"anthropic/claude-haiku-5.5","name":"Claude Haiku 5.5","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"]}
        ]}
        """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(catalogJson, Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);

        var models = await OpenRouterCatalog.FetchAsync(http);

        Assert.That(models.Count, Is.EqualTo(1));
        Assert.That(models[0].Id, Is.EqualTo("anthropic/claude-haiku-5.5"));
        Assert.That(handler.Requests.Count, Is.EqualTo(1));

        var req = handler.Requests[0];
        Assert.That(req.Method, Is.EqualTo(HttpMethod.Get));
        Assert.That(req.RequestUri?.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/models"));
        Assert.That(req.Headers.Contains("Authorization"), Is.False);
        Assert.That(req.Headers.Contains("x-api-key"), Is.False);
        Assert.That(req.Headers.GetValues("X-Title").Single(), Is.EqualTo("Benson"));
        Assert.That(req.Headers.GetValues("HTTP-Referer").Single(), Is.EqualTo("https://github.com/kenveroworks/benson"));
    }

    [Test]
    public void AnthropicClientOpenRouterRoutingHeadersHttpsGuardAndNoServerWebSearch()
    {
        Assert.That(AnthropicClient.ResolvedEndpointUrl(null)?.AbsoluteUri, Is.EqualTo("https://api.anthropic.com/v1/messages"));
        Assert.That(AnthropicClient.ResolvedEndpointUrl("  ")?.AbsoluteUri, Is.EqualTo("https://api.anthropic.com/v1/messages"));
        Assert.That(AnthropicClient.ResolvedEndpointUrl(OpenRouterCatalog.BaseUrl)?.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/messages"));
        Assert.That(AnthropicClient.ResolvedEndpointUrl("https://openrouter.ai/api/v1/messages")?.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/messages"));

        // Strict HTTPS guard on custom/OpenRouter Messages API endpoints.
        Assert.That(AnthropicClient.ResolvedEndpointUrl("http://openrouter.ai/api/v1"), Is.Null);
        Assert.That(AnthropicClient.ResolvedEndpointUrl("http://localhost:8080/v1"), Is.Null);
        Assert.That(AnthropicClient.ResolvedEndpointUrl("https://user:pass@openrouter.ai/api/v1"), Is.Null);
        Assert.That(AnthropicClient.ResolvedEndpointUrl("https://openrouter.ai/api/v1?foo=bar"), Is.Null);
        Assert.That(AnthropicClient.ResolvedEndpointUrl("https://openrouter.ai/api/v1#frag"), Is.Null);

        var openRouterPayload = new LLMRequestPayload(
            SystemPrompt: "sys",
            Messages: [new ConversationMessage(ConversationRole.User, "USER COMMAND: check weather")],
            ModelId: OpenRouterCatalog.DefaultModel,
            ApiKey: "sk-or-v1-secret",
            Tier: ModelTier.Fast,
            ReasoningEffort: ReasoningEffortLevel.Lowest,
            CustomBaseUrl: OpenRouterCatalog.BaseUrl,
            EnableWebSearch: true);

        using var orReq = AnthropicClient.BuildHttpRequest(openRouterPayload, stream: true);
        Assert.That(orReq.RequestUri?.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/messages"));
        Assert.That(orReq.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer sk-or-v1-secret"));
        Assert.That(orReq.Headers.Contains("x-api-key"), Is.False);
        Assert.That(orReq.Headers.GetValues("anthropic-version").Single(), Is.EqualTo("2023-06-01"));
        Assert.That(orReq.Headers.GetValues("X-Title").Single(), Is.EqualTo("Benson"));
        Assert.That(orReq.Headers.GetValues("HTTP-Referer").Single(), Is.EqualTo("https://github.com/kenveroworks/benson"));

        string orBody = orReq.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        using (var doc = JsonDocument.Parse(orBody))
        {
            var tools = doc.RootElement.GetProperty("tools");
            Assert.That(tools.GetArrayLength(), Is.EqualTo(1), "Direct Anthropic web_search tool must NEVER be attached to OpenRouter");
            Assert.That(tools[0].GetProperty("name").GetString(), Is.EqualTo("execute_batch"));
        }

        // Direct Anthropic attaches x-api-key and web_search_20250305 when EnableWebSearch is true.
        var directPayload = openRouterPayload with { CustomBaseUrl = null, ModelId = "claude-haiku-5-5", ApiKey = "sk-ant-secret" };
        using var directReq = AnthropicClient.BuildHttpRequest(directPayload, stream: false);
        Assert.That(directReq.RequestUri?.AbsoluteUri, Is.EqualTo("https://api.anthropic.com/v1/messages"));
        Assert.That(directReq.Headers.GetValues("x-api-key").Single(), Is.EqualTo("sk-ant-secret"));
        Assert.That(directReq.Headers.Contains("Authorization"), Is.False);
        Assert.That(directReq.Headers.Contains("X-Title"), Is.False);
        Assert.That(directReq.Headers.Contains("HTTP-Referer"), Is.False);

        string directBody = directReq.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        using (var doc = JsonDocument.Parse(directBody))
        {
            var tools = doc.RootElement.GetProperty("tools");
            Assert.That(tools.GetArrayLength(), Is.EqualTo(2));
            Assert.That(tools[1].GetProperty("type").GetString(), Is.EqualTo(AnthropicClient.ServerWebSearchToolType));
            Assert.That(tools[1].GetProperty("name").GetString(), Is.EqualTo("web_search"));
        }
    }

    [Test]
    public void CustomOpenAIClientOpenRouterHeadersAndEndpoint()
    {
        var uri = CustomOpenAIClient.ResolvedEndpointUrl(OpenRouterCatalog.BaseUrl);
        Assert.That(uri?.AbsoluteUri, Is.EqualTo("https://openrouter.ai/api/v1/chat/completions"));

        var payload = new LLMRequestPayload(
            SystemPrompt: "sys",
            Messages: [new ConversationMessage(ConversationRole.User, "hi")],
            ModelId: "openai/gpt-5",
            ApiKey: "sk-or-v1-test",
            Tier: ModelTier.Fast,
            ReasoningEffort: ReasoningEffortLevel.Lowest,
            CustomBaseUrl: OpenRouterCatalog.BaseUrl);

        using var req = CustomOpenAIClient.BuildHttpRequest(payload, uri!, acceptSse: true);
        Assert.That(req.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer sk-or-v1-test"));
        Assert.That(req.Headers.GetValues("X-Title").Single(), Is.EqualTo("Benson"));
        Assert.That(req.Headers.GetValues("HTTP-Referer").Single(), Is.EqualTo("https://github.com/kenveroworks/benson"));
    }

    [Test]
    public void OpenRouterSecretAccountAndReadinessAreDistinctFromCustom()
    {
        Assert.That(SecretAccount.OpenRouter, Is.Not.EqualTo(SecretAccount.Custom));
        Assert.That(SecretAccount.OpenRouter.KeyName(), Is.EqualTo("openrouter_api_key"));

        Assert.That(
            DiagnosticsReport.NeedsProviderSetup(
                LLMProviderChoice.OpenRouter,
                hasAnthropicKey: true,
                hasOpenAIKey: true,
                hasOpenRouterKey: false,
                hasCustomKey: true,
                openRouterModelId: OpenRouterCatalog.DefaultModel,
                customBaseUrl: "http://localhost:11434/v1",
                customModelId: "local"),
            Is.True);

        Assert.That(
            DiagnosticsReport.NeedsProviderSetup(
                LLMProviderChoice.OpenRouter,
                hasAnthropicKey: false,
                hasOpenAIKey: false,
                hasOpenRouterKey: true,
                hasCustomKey: false,
                openRouterModelId: OpenRouterCatalog.DefaultModel),
            Is.False);

        var missingModel = DiagnosticsReport.DiagnoseProvider(
            LLMProviderChoice.OpenRouter,
            hasAnthropicKey: false,
            hasOpenAIKey: false,
            hasOpenRouterKey: true,
            hasCustomKey: false,
            openRouterModelId: "  ",
            customBaseUrl: null,
            customModelId: null);
        Assert.That(missingModel.IsReady, Is.False);
        Assert.That(missingModel.Summary, Is.EqualTo("missing model"));
    }

    [Test]
    public void CatalogParsesPricingAndChatModelsAndDeepEscalation()
    {
        const string json = """
        {"data":[
            {"id":"anthropic/claude-haiku-5.5","name":"Claude Haiku 5.5","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"],"pricing":{"prompt":"0.0000001","completion":"0.0000005"}},
            {"id":"openrouter/auto","name":"Auto Router","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"],"pricing":{"prompt":"-1","completion":"-1"}},
            {"id":"free/vision","name":"Free Vision","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]},"supported_parameters":["tools"],"pricing":{"prompt":"0","completion":"0"}},
            {"id":"google/gemini-image","name":"Gemini Image","architecture":{"input_modalities":["text","image"],"output_modalities":["text","image"]},"supported_parameters":["tools"],"pricing":{"prompt":"0.0000003","completion":"0.00003","image":"0"}},
            {"id":"bfl/flux-pro","name":"Flux Pro","architecture":{"input_modalities":["text"],"output_modalities":["image"]},"supported_parameters":[],"pricing":{"image":"0.04"}},
            {"id":"bfl/flux-pro:batch","name":"Flux Batch","architecture":{"input_modalities":["text"],"output_modalities":["image"]},"supported_parameters":[],"pricing":{"image":"0.02"}}
        ]}
        """;

        var catalog = OpenRouterCatalog.ParseCatalog(json);
        var haiku = catalog.ChatModels.Single(m => m.Id == "anthropic/claude-haiku-5.5");
        Assert.That(haiku.ChatPriceLabel, Is.EqualTo("$0.10/$0.50 /M"));

        var autoRouter = catalog.ChatModels.Single(m => m.Id == "openrouter/auto");
        Assert.That(autoRouter.ChatPriceLabel, Is.Null);

        var freeVision = catalog.ChatModels.Single(m => m.Id == "free/vision");
        Assert.That(freeVision.ChatPriceLabel, Is.EqualTo("Free"));

        // Only models that see images, reply in text and call tools are listed; image-only models are not.
        Assert.That(
            catalog.ChatModels.Select(m => m.Id).ToArray(),
            Is.EqualTo(new[] { "openrouter/auto", "anthropic/claude-haiku-5.5", "free/vision", "google/gemini-image" }));

        Assert.That(OpenRouterCatalog.ResolveDeepModelId("anthropic/claude-haiku-5.5", false), Is.EqualTo("anthropic/claude-haiku-5.5"));
        Assert.That(OpenRouterCatalog.ResolveDeepModelId("anthropic/claude-haiku-5.5", true), Is.EqualTo("anthropic/claude-sonnet-5.5"));
        Assert.That(OpenRouterCatalog.ResolveDeepModelId("openai/gpt-5", true), Is.EqualTo("openai/gpt-5"));
    }
}
