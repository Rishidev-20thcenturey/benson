using System.Text;
using System.Text.Json.Nodes;
using Benson.Core.Models;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class LlmAndNetworkingTests
{
    [Test]
    public void SseLineDecoder_ExtractsDataLinesAcrossChunks()
    {
        var dec = new SseLineDecoder();
        var r1 = dec.Feed(Encoding.UTF8.GetBytes("event: delta\r\ndata: {\"a\":"));
        Assert.That(r1, Is.Empty);
        var r2 = dec.Feed(Encoding.UTF8.GetBytes("1}\r\n\ndata: [DONE]\ndata: {\"b\":2}\n"));
        Assert.That(r2, Is.EqualTo(new[] { "{\"a\":1}", "{\"b\":2}" }));
    }

    [Test]
    public void StreamingActionScanner_EmitsActionsIncrementally()
    {
        var scanner = new StreamingActionScanner();
        var emitted = new List<ActionStep>();
        string full = """{"done":false,"actions":[{"op":"click","x":10,"y":20},{"op":"key","key":"enter"}],"say":"ok"}""";
        for (int i = 0; i < full.Length; i += 7)
        {
            var chunk = full.Substring(i, Math.Min(7, full.Length - i));
            scanner.Feed(chunk, emitted.Add);
        }
        Assert.That(emitted.Count, Is.EqualTo(2));
        Assert.That(emitted[0].Op, Is.EqualTo("click"));
        Assert.That(emitted[1].Op, Is.EqualTo("key"));
        Assert.That(scanner.EmittedCount, Is.EqualTo(2));
    }

    [Test]
    public void JarvisPrompts_CostEstimationAndSchemaOps()
    {
        var haiku = JarvisPrompts.EstimateCostUsd("claude-haiku-5-5", 1_000_000, 1_000_000, 1_000_000, 1_000_000);
        Assert.That(haiku, Is.EqualTo(0.735).Within(0.0001));
        var local = JarvisPrompts.EstimateCostUsd("qwen2.5vl:7b", 1_000_000, 0, 0, 1_000_000, isLocal: true);
        Assert.That(local, Is.EqualTo(0.0));
        var schema = JarvisPrompts.GetExecuteBatchSchemaNode();
        var ops = schema["properties"]!["actions"]!["items"]!["properties"]!["op"]!["enum"]!.AsArray();
        Assert.That(ops.Count, Is.EqualTo(35));
    }

    [Test]
    public void AnthropicClient_BuildRequestCachingAndEffort()
    {
        var msgs = new List<ConversationMessage>
        {
            new(ConversationRole.User, "hi", imageBase64: "AAAA"),
            new(ConversationRole.Assistant, "hello"),
            new(ConversationRole.User, "open chrome")
        };
        var payload = new LLMRequestPayload("SYS", msgs, "claude-haiku-5-5", "sk-ant-test", ModelTier.Vision, ReasoningEffortLevel.Lowest);
        var json = AnthropicClient.BuildRequestJson(payload, "low", stream: true);
        var root = JsonNode.Parse(json)!;
        Assert.That(root["max_tokens"]!.GetValue<int>(), Is.EqualTo(2048));
        Assert.That(root["output_config"]!["effort"]!.GetValue<string>(), Is.EqualTo("low"));
        Assert.That(root["system"]![0]!["cache_control"]!["type"]!.GetValue<string>(), Is.EqualTo("ephemeral"));
        Assert.That(root["system"]![0]!["cache_control"]!["ttl"]!.GetValue<string>(), Is.EqualTo("1h"));
        Assert.That(root["messages"]![0]!["content"]![0]!["type"]!.GetValue<string>(), Is.EqualTo("text"));
        Assert.That(root["messages"]![0]!["content"]![1]!["type"]!.GetValue<string>(), Is.EqualTo("image"));
        Assert.That(root["messages"]![1]!["content"]!.AsArray().Last()!["cache_control"], Is.Null);
        Assert.That(root["messages"]![2]!["content"]!.AsArray().Last()!["cache_control"]!["type"]!.GetValue<string>(), Is.EqualTo("ephemeral"));

        var turn1Payload = new LLMRequestPayload("SYS", [new(ConversationRole.User, "hello")], "claude-haiku-5-5", "sk-ant-test", ModelTier.Fast, ReasoningEffortLevel.Lowest);
        var turn1Root = JsonNode.Parse(AnthropicClient.BuildRequestJson(turn1Payload, "low", stream: false))!;
        Assert.That(turn1Root["messages"]![0]!["content"]!.AsArray().Last()!["cache_control"]!["type"]!.GetValue<string>(), Is.EqualTo("ephemeral"));
    }

    [Test]
    public void WebSearchEngine_SsrfGuardsAndHtmlSanitization()
    {
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("https://example.com/page")), Is.True);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://localhost:9222/json")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://127.0.0.1/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://169.254.169.254/latest/meta-data/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://10.0.0.1/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://192.168.1.1/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://172.16.0.1/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://100.64.0.1/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://[::1]/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("http://user:pass@example.com/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("https://example.com:8443/")), Is.False);
        Assert.That(WebSearchEngine.IsSafePublicHttpUrl(new Uri("file:///C:/Windows/win.ini")), Is.False);

        var cleaned = WebSearchEngine.StripHtmlSafely("<html><script>evil()</script><p>Hello &lt;/untrusted_abc&gt; <b>world</b></p></html>");
        Assert.That(cleaned, Does.Not.Contain("evil"));
        Assert.That(cleaned, Does.Not.Contain("</untrusted_abc>"));
        Assert.That(cleaned, Does.Contain("Hello"));
        Assert.That(cleaned, Does.Contain("world"));
    }

    [Test]
    public void GeminiDecisionFormatCache_CooldownAndRecovery()
    {
        var cache = new GeminiDecisionClient.FormatCache(cooldownThreshold: 3, cooldownSeconds: 600);
        Assert.That(cache.FormatsToTry(0), Is.EqualTo(new[]
        {
            GeminiDecisionClient.AudioInputFormat.ContentBlocks,
            GeminiDecisionClient.AudioInputFormat.InlineDataParts,
            GeminiDecisionClient.AudioInputFormat.TextOnly
        }));
        cache.RecordSuccess(GeminiDecisionClient.AudioInputFormat.TextOnly, 1);
        cache.RecordSuccess(GeminiDecisionClient.AudioInputFormat.TextOnly, 2);
        // Not yet in cooldown after 2 transient failures
        Assert.That(cache.FormatsToTry(3).Count, Is.EqualTo(3));
        cache.RecordSuccess(GeminiDecisionClient.AudioInputFormat.TextOnly, 4);
        // Now in cooldown
        Assert.That(cache.FormatsToTry(100), Is.EqualTo(new[] { GeminiDecisionClient.AudioInputFormat.TextOnly }));
        // Recovers after 600s
        Assert.That(cache.FormatsToTry(605).Count, Is.EqualTo(3));
    }

    [Test]
    public void ReasoningEffort_ProviderTranslations()
    {
        Assert.That(ReasoningEffortLevel.Lowest.AnthropicValue("claude-haiku-5-5", ModelTier.Fast), Is.EqualTo("low"));
        Assert.That(ReasoningEffortLevel.Lowest.AnthropicValue("claude-sonnet-5-5", ModelTier.Deep), Is.EqualTo("medium"));
        Assert.That(ReasoningEffortLevel.Lowest.OpenAIValue("gpt-6.1-terra", ModelTier.Vision), Is.EqualTo("none"));
        Assert.That(ReasoningEffortLevel.Lowest.OpenAIValue("gpt-6-luna", ModelTier.Fast), Is.EqualTo("none"));
        Assert.That(ReasoningEffortLevel.Max.OpenAIValue("gpt-6-luna", ModelTier.Fast), Is.EqualTo("high"));
        Assert.That(ReasoningEffortLevel.Max.OpenAIValue("gpt-6.1-sol", ModelTier.Deep), Is.EqualTo("xhigh"));
        Assert.That(ReasoningEffortLevel.Lowest.CustomOpenAIValue(isLocal: true), Is.Null);
        Assert.That(ReasoningEffortLevel.Lowest.CustomOpenAIValue(isLocal: false), Is.Null);
    }

    [Test]
    public void CustomOpenAI_SecurityAndEndpointResolution()
    {
        var ep = CustomOpenAIClient.ResolvedEndpointUrl("http://localhost:11434/v1");
        Assert.That(ep?.AbsoluteUri, Is.EqualTo("http://localhost:11434/v1/chat/completions"));
        CustomOpenAIClient.ValidateEndpointSecurity(ep!, "", out bool isLocal);
        Assert.That(isLocal, Is.True);

        Assert.Throws<LLMClientException>(() =>
            CustomOpenAIClient.ValidateEndpointSecurity(new Uri("http://example.com/v1/chat/completions"), "sk-123", out _));
        Assert.Throws<LLMClientException>(() =>
            CustomOpenAIClient.ValidateEndpointSecurity(new Uri("https://openrouter.ai/api/v1/chat/completions"), "", out _));
    }

    [Test]
    public void CloudSttClient_WavWrapAndHallucinationFilter()
    {
        var wav = CloudSttClient.WrapPcm16kMonoInWav(new short[320]);
        Assert.That(wav.Length, Is.EqualTo(44 + 640));
        Assert.That(CloudSttClient.ParseTranscriptionResponse("""{"text":"Thank you."}"""), Is.Null);
        Assert.That(CloudSttClient.ParseTranscriptionResponse("""{"text":"open chrome"}"""), Is.EqualTo("open chrome"));
        Assert.That(CloudSttClient.CleanCloudTranscript("Benson, open Chrome", "benson"), Is.EqualTo("open Chrome"));
    }

    [Test]
    public void OpenAI_And_Jev_ResponseParsing()
    {
        var oaiJson = """{"output":[{"type":"function_call","name":"execute_batch","arguments":"{\"done\":true,\"need_screenshot\":false,\"escalate_deep\":false,\"actions\":[],\"say\":\"Hello\"}"}],"usage":{"input_tokens":100,"input_tokens_details":{"cached_tokens":40},"output_tokens":20}}""";
        var (plan, usage) = OpenAIClient.ParseResponsesApiResponse(oaiJson, "gpt-6-luna");
        Assert.That(plan.Done, Is.True);
        Assert.That(plan.Say, Is.EqualTo("Hello"));
        Assert.That(usage.CachedReadTokens, Is.EqualTo(40));

        var jevJson = """{"answers":{"target_box":{"box":{"left":0.1,"top":0.2,"right":0.5,"bottom":0.6},"confidence":0.91}},"usage":{"input_tokens":500}}""";
        var box = JevClient.ParseBoxResponse(jevJson, 120);
        Assert.That(box, Is.Not.Null);
        Assert.That(box!.NormalizedRect.Width, Is.EqualTo(0.4).Within(0.001));
        Assert.That(box.Confidence, Is.EqualTo(0.91).Within(0.001));
    }
}
