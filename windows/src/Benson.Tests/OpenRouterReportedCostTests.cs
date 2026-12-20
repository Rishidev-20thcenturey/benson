using System.Text.Json;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// Spend tracking prefers the charge OpenRouter reports over Benson's token-based estimate, and only for
/// requests that really went to OpenRouter.
/// </summary>
[TestFixture]
public sealed class OpenRouterReportedCostTests
{
    private const string Model = "vendor/vision";
    private static readonly Uri OpenRouterChat = CustomOpenAIClient.ResolvedEndpointUrl(OpenRouterCatalog.BaseUrl)!;

    private static string ChatJson(string cost) =>
        "{\"choices\":[{\"message\":{\"content\":\"Ready\"}}]," +
        "\"usage\":{\"prompt_tokens\":100,\"prompt_tokens_details\":{\"cached_tokens\":20}," +
        "\"completion_tokens\":10,\"cost\":" + cost + "}}";

    [Test]
    public void ChatUsesReportedCostAndKeepsTokenCounts()
    {
        var usage = CustomOpenAIClient.ParseChatCompletionsResponse(ChatJson("0.0123"), Model, endpointUri: OpenRouterChat).Usage;
        Assert.That(usage.EstimatedUsd, Is.EqualTo(0.0123).Within(1e-12));
        Assert.That(usage.InputTokens, Is.EqualTo(80));
        Assert.That(usage.CachedReadTokens, Is.EqualTo(20));
        Assert.That(usage.OutputTokens, Is.EqualTo(10));

        // A reported zero is a free request, not a missing value.
        Assert.That(CustomOpenAIClient.ParseChatCompletionsResponse(ChatJson("0"), Model, endpointUri: OpenRouterChat).Usage.EstimatedUsd, Is.EqualTo(0));
    }

    [Test]
    public void InvalidOrForeignCostFallsBackToTheEstimate()
    {
        double estimate = JarvisPrompts.EstimateCostUsd(Model, 80, 20, 0, 10);
        foreach (string invalid in new[] { "-1", "null", "true", "false", "\"0.01\"" })
        {
            double usd = CustomOpenAIClient.ParseChatCompletionsResponse(ChatJson(invalid), Model, endpointUri: OpenRouterChat).Usage.EstimatedUsd;
            Assert.That(usd, Is.EqualTo(estimate), invalid);
        }

        // Another host that merely looks like OpenRouter, plain HTTP, and no endpoint at all.
        foreach (Uri? other in new Uri?[]
                 {
                     new("https://openrouter.ai.example.com/v1/chat/completions"),
                     new("http://openrouter.ai/api/v1/chat/completions"),
                     null
                 })
        {
            double usd = CustomOpenAIClient.ParseChatCompletionsResponse(ChatJson("0.0123"), Model, endpointUri: other).Usage.EstimatedUsd;
            Assert.That(usd, Is.EqualTo(estimate), other?.ToString() ?? "null");
        }
    }

    [Test]
    public void MessagesUsesReportedTotalOnlyWhenAvailable()
    {
        const string model = "anthropic/claude-haiku-5.5";
        var endpoint = AnthropicClient.ResolvedEndpointUrl(OpenRouterCatalog.BaseUrl);
        Assert.That(endpoint, Is.Not.Null);

        static string Json(string extra) =>
            "{\"content\":[{\"type\":\"text\",\"text\":\"Ready\"}]," +
            "\"usage\":{\"input_tokens\":100,\"cache_read_input_tokens\":20,\"cache_creation_input_tokens\":5," +
            "\"output_tokens\":10" + extra + "}}";

        var usage = AnthropicClient.ParseMessagesResponseDetailed(Json(",\"cost\":0.0012"), model, endpoint).Usage;
        Assert.That(usage.EstimatedUsd, Is.EqualTo(0.0012).Within(1e-12));
        Assert.That(usage.InputTokens, Is.EqualTo(105));
        Assert.That(usage.CachedReadTokens, Is.EqualTo(20));
        Assert.That(usage.CacheWriteTokens, Is.EqualTo(5));
        Assert.That(usage.OutputTokens, Is.EqualTo(10));

        double estimate = JarvisPrompts.EstimateCostUsd(model, 100, 20, 5, 10);
        Assert.That(AnthropicClient.ParseMessagesResponseDetailed(Json(""), model, endpoint).Usage.EstimatedUsd, Is.EqualTo(estimate));
        Assert.That(AnthropicClient.ParseMessagesResponseDetailed(Json(",\"cost\":0.0012"), model).Usage.EstimatedUsd, Is.EqualTo(estimate));
    }

    [Test]
    public void ReportedCostRejectsNonObjectsAndNonNumbers()
    {
        using var doc = JsonDocument.Parse("{\"a\":[1],\"b\":{\"cost\":\"1\"},\"c\":{\"cost\":0.5}}");
        var root = doc.RootElement;
        Assert.That(OpenRouterCatalog.ReportedCostUsd(root.GetProperty("a"), OpenRouterChat), Is.Null);
        Assert.That(OpenRouterCatalog.ReportedCostUsd(root.GetProperty("b"), OpenRouterChat), Is.Null);
        Assert.That(OpenRouterCatalog.ReportedCostUsd(root.GetProperty("c"), OpenRouterChat), Is.EqualTo(0.5));
        Assert.That(OpenRouterCatalog.ReportedCostUsd(root.GetProperty("c"), null), Is.Null);
    }
}
