using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// Pins that request bodies sent straight from the JSON writer's UTF-8 output are byte-for-byte and
/// header-for-header the same as the string-based <see cref="StringContent"/> bodies sent before.
/// </summary>
[TestFixture]
public sealed class RequestBodyEncodingTests
{
    private const string ExpectedContentType = "application/json; charset=utf-8";

    private static StringContent ReferenceContent(JsonNode? node) =>
        new(LlmNetworking.SerializeSortedJson(node), Encoding.UTF8, "application/json");

    private static byte[] Body(HttpContent content) => content.ReadAsByteArrayAsync().GetAwaiter().GetResult();

    private static string RandomBase64(int byteCount, int seed)
    {
        var bytes = new byte[byteCount];
        new Random(seed).NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static IEnumerable<TestCaseData> Nodes()
    {
        yield return new TestCaseData((Func<JsonNode?>)(() => null)).SetName("NullNode");
        yield return new TestCaseData((Func<JsonNode?>)(() => new JsonObject())).SetName("EmptyObject");
        yield return new TestCaseData((Func<JsonNode?>)(() => new JsonObject
        {
            ["zeta"] = 1,
            ["alpha"] = new JsonArray(true, false, null, 1.5, -2, 9_007_199_254_740_993L),
            ["Mid"] = new JsonObject { ["b"] = "x", ["a"] = new JsonArray() }
        })).SetName("UnsortedKeysAndScalars");
        yield return new TestCaseData((Func<JsonNode?>)(() => new JsonObject
        {
            ["text"] = "Caf\u00e9 \u00fcber na\u00efve \u4e2d\u6587 \u65e5\u672c\u8a9e \ud83d\ude00\ud83d\udc4d \u00a0 \u2028 \u2029",
            ["escapes"] = "quote \" backslash \\ slash / tab \t newline \n cr \r nul \u0000 bell \u0007 del \u007f",
            ["html"] = "<script>alert('x')</script> & + = ` ' \u00ab\u00bb",
            ["keys \u00e9"] = "value"
        })).SetName("UnicodeAndEscapes");
        yield return new TestCaseData((Func<JsonNode?>)(() => new JsonObject
        {
            ["lone_high"] = "before \ud83d after",
            ["lone_low"] = "before \ude00 after",
            ["reversed_pair"] = "\ude00\ud83d"
        })).SetName("LoneSurrogates");
        yield return new TestCaseData((Func<JsonNode?>)(() => JsonNode.Parse(
            "{\"parsed\":\"\\u00e9\\n\\ud83d\\ude00\",\"n\":1e3,\"arr\":[{\"k\":\"v\"}]}"))).SetName("ParsedElementValues");
        yield return new TestCaseData((Func<JsonNode?>)(() => new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = "image/jpeg",
                        ["data"] = RandomBase64(1_200_000, seed: 7)
                    }
                },
                new JsonObject { ["type"] = "text", ["text"] = new string('w', 300_000) + "\ud83d\ude00" }
            }
        })).SetName("LargeScreenshotBody");
    }

    [TestCaseSource(nameof(Nodes))]
    public void SortedJsonContent_MatchesStringContentBytesAndHeaders(Func<JsonNode?> makeNode)
    {
        JsonNode? node = makeNode();

        byte[]? expected = null;
        Exception? expectedError = null;
        string? expectedType = null;
        long? expectedLength = null;
        try
        {
            using var reference = ReferenceContent(node);
            expected = Body(reference);
            expectedType = reference.Headers.ContentType?.ToString();
            expectedLength = reference.Headers.ContentLength;
        }
        catch (Exception ex)
        {
            expectedError = ex;
        }

        if (expectedError is not null)
        {
            var actualError = Assert.Catch(() => LlmNetworking.CreateSortedJsonContent(node).Dispose());
            Assert.That(actualError!.GetType(), Is.EqualTo(expectedError.GetType()));
            return;
        }

        using var content = LlmNetworking.CreateSortedJsonContent(node);
        byte[] actual = Body(content);
        Assert.That(actual, Is.EqualTo(expected), "body bytes");
        Assert.That(content.Headers.ContentType?.ToString(), Is.EqualTo(expectedType));
        Assert.That(content.Headers.ContentType?.ToString(), Is.EqualTo(ExpectedContentType));
        Assert.That(content.Headers.ContentLength, Is.EqualTo(expectedLength));
        Assert.That(content.Headers.ContentLength, Is.EqualTo(actual.Length));
        Assert.That(content.ReadAsStringAsync().GetAwaiter().GetResult(), Is.EqualTo(LlmNetworking.SerializeSortedJson(node)));

        // The body can be read again, as it can be if the handler resends a request on a new connection.
        Assert.That(Body(content), Is.EqualTo(expected), "second read");
    }

    private static LLMRequestPayload ScreenshotPayload(string modelId, string apiKey, string? customBaseUrl = null) => new(
        SystemPrompt: "System prompt with unicode \u00e9 and emoji \ud83d\ude00",
        Messages:
        [
            new ConversationMessage(ConversationRole.User, "open the settings \u00fcber", imageBase64: RandomBase64(220_000, seed: 1), imageWidth: 1280, imageHeight: 800),
            new ConversationMessage(ConversationRole.Assistant, "Ran: click \"Settings\" \\ ok"),
            new ConversationMessage(ConversationRole.User, "now the second tab \u4e2d\u6587", imageBase64: RandomBase64(180_000, seed: 2), imageWidth: 1280, imageHeight: 800)
        ],
        ModelId: modelId,
        ApiKey: apiKey,
        Tier: ModelTier.Vision,
        ReasoningEffort: ReasoningEffortLevel.Medium,
        CustomBaseUrl: customBaseUrl);

    [TestCase(false)]
    [TestCase(true)]
    public void AnthropicHttpRequest_BodyMatchesSerializedJson(bool stream)
    {
        var payload = ScreenshotPayload("claude-haiku-5-5", "sk-ant-test");
        string json = LlmNetworking.SerializeSortedJson(AnthropicClient.BuildRequestNode(payload, null, stream));

        using var req = AnthropicClient.BuildHttpRequest(payload, stream: stream);
        Assert.That(Body(req.Content!), Is.EqualTo(Encoding.UTF8.GetBytes(json)));
        Assert.That(req.Content!.Headers.ContentType?.ToString(), Is.EqualTo(ExpectedContentType));
        Assert.That(req.Content!.Headers.ContentLength, Is.EqualTo(Encoding.UTF8.GetByteCount(json)));
        Assert.That(req.Headers.GetValues("x-api-key").Single(), Is.EqualTo("sk-ant-test"));
        Assert.That(req.Headers.Contains("Accept"), Is.EqualTo(stream));
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public void OpenAIHttpRequest_BodyMatchesBuildRequestJson(bool stream, bool fastMode)
    {
        var payload = ScreenshotPayload("gpt-5.5", "sk-openai-test");
        string json = OpenAIClient.BuildRequestJson(payload, "low", stream, fastMode, "high");

        using var req = OpenAIClient.BuildHttpRequest(payload, "low", stream, fastMode, "high");
        Assert.That(req.Method, Is.EqualTo(HttpMethod.Post));
        Assert.That(req.RequestUri?.AbsoluteUri, Is.EqualTo("https://api.openai.com/v1/responses"));
        Assert.That(Body(req.Content!), Is.EqualTo(Encoding.UTF8.GetBytes(json)));
        Assert.That(req.Content!.Headers.ContentType?.ToString(), Is.EqualTo(ExpectedContentType));
        Assert.That(req.Content!.Headers.ContentLength, Is.EqualTo(Encoding.UTF8.GetByteCount(json)));
        Assert.That(req.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer sk-openai-test"));
        Assert.That(req.Headers.Contains("Accept"), Is.EqualTo(stream));
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.That(doc.RootElement.TryGetProperty("stream", out _), Is.EqualTo(stream));
            Assert.That(doc.RootElement.TryGetProperty("service_tier", out _), Is.EqualTo(fastMode));
        }
    }

    [TestCase(true, true, true, false, false)]
    [TestCase(false, false, false, true, true)]
    public void CustomOpenAIHttpRequest_BodyMatchesBuildRequestJson(
        bool forceToolChoice, bool includeReasoningEffort, bool includeThinkingToggle, bool isLocal, bool acceptSse)
    {
        var payload = ScreenshotPayload("openai/gpt-5", "sk-or-v1-test", OpenRouterCatalog.BaseUrl);
        var uri = CustomOpenAIClient.ResolvedEndpointUrl(OpenRouterCatalog.BaseUrl)!;
        string json = CustomOpenAIClient.BuildRequestJson(
            payload, forceToolChoice, includeReasoningEffort, isLocal, stream: acceptSse, includeThinkingToggle: includeThinkingToggle);

        using var req = CustomOpenAIClient.BuildHttpRequest(
            payload, uri, forceToolChoice, includeReasoningEffort, includeThinkingToggle, isLocal, acceptSse);
        Assert.That(Body(req.Content!), Is.EqualTo(Encoding.UTF8.GetBytes(json)));
        Assert.That(req.Content!.Headers.ContentType?.ToString(), Is.EqualTo(ExpectedContentType));
        Assert.That(req.Content!.Headers.ContentLength, Is.EqualTo(Encoding.UTF8.GetByteCount(json)));
        Assert.That(req.Headers.GetValues("X-Title").Single(), Is.EqualTo("Benson"));
        Assert.That(req.Headers.Contains("Accept"), Is.EqualTo(acceptSse));
    }
}
