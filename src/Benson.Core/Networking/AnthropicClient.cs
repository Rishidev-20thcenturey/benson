using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;

namespace Benson.Core.Networking;

/// <summary>
/// Anthropic Messages API client (<c>POST https://api.anthropic.com/v1/messages</c>):
/// - SSE streaming tool-call execution firing <c>onActionReady</c> as each action JSON closes
/// - Throttled TLS pre-warming on speech onset
/// - Strict alternating user/assistant normalization with <c>[text, image]</c> block ordering
/// - Ephemeral prompt caching on the system prompt and the penultimate normalized message
/// - Explicit <c>output_config.effort</c> with automatic HTTP 400 <c>max</c> -&gt; <c>high</c> retry
/// </summary>
public sealed class AnthropicClient : IJarvisLLMClient
{
    private const string AnthropicVersion = "2023-06-01";
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private static readonly Uri EndpointUri = new("https://api.anthropic.com/v1/messages");

    private readonly HttpClient _httpClient;
    private readonly HttpClient _streamClient;

    /// <summary>
    /// Shared singleton client backed by hardened connection pools.
    /// </summary>
    public static AnthropicClient Shared { get; } = new();

    /// <summary>
    /// Initializes a new instance, optionally using a custom <see cref="HttpClient"/> for testing.
    /// </summary>
    public AnthropicClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _streamClient = httpClient;
        }
        else
        {
            _httpClient = LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(60));
            _streamClient = LlmNetworking.SharedStreamClient;
        }
    }

    /// <inheritdoc />
    public void PrewarmConnection(string? customBaseUrl = null)
    {
        LlmNetworking.Prewarm(EndpointUri, _streamClient);
    }

    /// <inheritdoc />
    public async Task<LLMResponseResult> ExecutePlanAsync(LLMRequestPayload payload, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(payload.ApiKey))
            throw LLMClientException.MissingApiKey();

        long start = Stopwatch.GetTimestamp();
        string effort = payload.ReasoningEffort.AnthropicValue(payload.ModelId, payload.Tier);

        var (body, status) = await SendMessagesRequestAsync(payload, effort, ct).ConfigureAwait(false);
        string finalBody;

        if (status == 400 && effort == "max")
        {
            var retry = await SendMessagesRequestAsync(payload, "high", ct).ConfigureAwait(false);
            if (retry.Status is < 200 or >= 300)
                throw LLMClientException.HttpError(retry.Status, LlmNetworking.ScrubErrorBody(retry.Body, payload.ApiKey));
            finalBody = retry.Body;
        }
        else if (status is >= 200 and < 300)
        {
            finalBody = body;
        }
        else
        {
            throw LLMClientException.HttpError(status, LlmNetworking.ScrubErrorBody(body, payload.ApiKey));
        }

        var (plan, usage) = ParseMessagesResponse(finalBody, payload.ModelId);
        return new LLMResponseResult(plan, LlmNetworking.ElapsedMs(start), payload.ModelId, usage);
    }

    /// <inheritdoc />
    public Task<LLMResponseResult> ExecutePlanStreamingAsync(
        LLMRequestPayload payload,
        Action<ActionStep> onActionReady,
        CancellationToken ct = default) =>
        ExecutePlanStreamingAsync(payload, onActionReady, onSayDelta: null, ct);

    /// <inheritdoc />
    public async Task<LLMResponseResult> ExecutePlanStreamingAsync(
        LLMRequestPayload payload,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(payload.ApiKey))
            throw LLMClientException.MissingApiKey();

        long start = Stopwatch.GetTimestamp();
        string effort = payload.ReasoningEffort.AnthropicValue(payload.ModelId, payload.Tier);

        try
        {
            return await StreamMessagesRequestAsync(payload, effort, start, onActionReady, onSayDelta, ct).ConfigureAwait(false);
        }
        catch (LLMClientException ex) when (ex.Kind == LLMClientErrorKind.HttpError && ex.StatusCode == 400 && effort == "max")
        {
            return await StreamMessagesRequestAsync(payload, "high", start, onActionReady, onSayDelta, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds the serialized Anthropic Messages API request JSON payload.
    /// </summary>
    public static string BuildRequestJson(LLMRequestPayload payload, string? effortOverride = null, bool stream = false)
    {
        var normalized = NormalizeAlternatingMessages(payload.Messages);
        int cacheIdx = normalized.Count >= 1 ? normalized.Count - 1 : -1;

        var apiMessages = new JsonArray();
        for (int idx = 0; idx < normalized.Count; idx++)
        {
            var msg = normalized[idx];
            // Strictly order blocks as [text, image] so text prefixes cache cleanly across turns.
            var blocks = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = msg.Text
                }
            };

            if (msg.ResolvedImageBase64() is { Length: > 0 } b64)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = "image/jpeg",
                        ["data"] = b64
                    }
                });
            }

            if (idx == cacheIdx)
            {
                blocks[^1]!.AsObject()["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            }

            apiMessages.Add(new JsonObject
            {
                ["role"] = msg.Role == ConversationRole.Assistant ? "assistant" : "user",
                ["content"] = blocks
            });
        }

        string effort = effortOverride ?? payload.ReasoningEffort.AnthropicValue(payload.ModelId, payload.Tier);
        int maxTokens = effort is "high" or "max" ? 4096 : 2048;

        var root = new JsonObject
        {
            ["model"] = payload.ModelId,
            ["max_tokens"] = maxTokens,
            ["output_config"] = new JsonObject { ["effort"] = effort },
            ["system"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = payload.SystemPrompt,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral", ["ttl"] = "1h" }
                }
            },
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = JarvisPrompts.ExecuteBatchToolName,
                    ["description"] = JarvisPrompts.ExecuteBatchToolDescription,
                    ["input_schema"] = JarvisPrompts.GetExecuteBatchSchemaNode()
                }
            },
            ["tool_choice"] = new JsonObject
            {
                ["type"] = "tool",
                ["name"] = JarvisPrompts.ExecuteBatchToolName,
                ["disable_parallel_tool_use"] = true
            },
            ["messages"] = apiMessages
        };

        if (stream)
            root["stream"] = true;

        return LlmNetworking.SerializeSortedJson(root);
    }

    /// <summary>
    /// Normalizes messages to strictly alternating user/assistant turns starting with <see cref="ConversationRole.User"/>
    /// without mutating the caller's <see cref="ConversationMessage"/> instances.
    /// </summary>
    public static List<ConversationMessage> NormalizeAlternatingMessages(IReadOnlyList<ConversationMessage> input)
    {
        var result = new List<ConversationMessage>(input.Count);
        foreach (var msg in input)
        {
            if (result.Count == 0 && msg.Role == ConversationRole.Assistant)
                continue;

            if (result.Count > 0 && result[^1].Role == msg.Role)
            {
                var last = result[^1];
                bool takeNewImage = msg.HasImage;
                result[^1] = new ConversationMessage(
                    last.Role,
                    last.Text + "\n\n" + msg.Text,
                    imageJpeg: null,
                    imageBase64: takeNewImage ? msg.ResolvedImageBase64() : last.ResolvedImageBase64(),
                    imageWidth: takeNewImage ? msg.ImageWidth : last.ImageWidth,
                    imageHeight: takeNewImage ? msg.ImageHeight : last.ImageHeight);
            }
            else
            {
                result.Add(msg.Clone());
            }
        }

        if (result.Count == 0)
            result.Add(new ConversationMessage(ConversationRole.User, "Ready."));

        return result;
    }

    /// <summary>
    /// Parses a non-streaming Anthropic Messages API JSON response into a plan and token usage.
    /// </summary>
    public static (ModelPlanResponse Plan, LLMTokenUsage Usage) ParseMessagesResponse(string json, string modelId)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw LLMClientException.InvalidResponse($"Invalid JSON in Anthropic response: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                throw LLMClientException.InvalidResponse("Missing content blocks in Anthropic response");
            }

            var usage = ParseUsage(root, modelId) ?? new LLMTokenUsage();

            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    TryGetString(block, "type") == "tool_use" &&
                    block.TryGetProperty("input", out var inputEl) &&
                    inputEl.ValueKind == JsonValueKind.Object)
                {
                    return (JarvisPrompts.ParsePlanJson(inputEl.GetRawText()), usage);
                }
            }

            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    TryGetString(block, "type") == "text")
                {
                    string? txt = TryGetString(block, "text");
                    if (!string.IsNullOrEmpty(txt))
                        return (JarvisPrompts.ParsePlanFromTextFallback(txt), usage);
                }
            }

            throw LLMClientException.InvalidResponse("No tool_use or text block found");
        }
    }

    private async Task<(string Body, int Status)> SendMessagesRequestAsync(
        LLMRequestPayload payload,
        string effortOverride,
        CancellationToken ct)
    {
        string json = BuildRequestJson(payload, effortOverride, stream: false);
        using var req = CreateRequest(payload.ApiKey, json, acceptSse: false);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        int status = (int)resp.StatusCode;
        string body = status is >= 200 and < 300
            ? await LlmNetworking.ReadLimitedStringAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false)
            : await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
        return (body, status);
    }

    private async Task<LLMResponseResult> StreamMessagesRequestAsync(
        LLMRequestPayload payload,
        string effortOverride,
        long startTimestamp,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        CancellationToken ct)
    {
        string json = BuildRequestJson(payload, effortOverride, stream: true);
        using var req = CreateRequest(payload.ApiKey, json, acceptSse: true);
        using var resp = await _streamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        int status = (int)resp.StatusCode;
        if (status is < 200 or >= 300)
        {
            string errRaw = await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
            throw LLMClientException.HttpError(status, LlmNetworking.ScrubErrorBody(errRaw, payload.ApiKey));
        }

        var sseDecoder = new SseLineDecoder();
        var scanner = new StreamingActionScanner();
        var sayScanner = onSayDelta is not null ? new StreamingSayScanner() : null;
        var toolJsonBuffer = new StringBuilder(512);
        var textBuffer = new StringBuilder(256);
        int? activeToolBlockIndex = null;
        int uncachedIn = 0;
        int cacheRead = 0;
        int cacheWrite = 0;
        int outputTokens = 0;
        bool sawUsage = false;

        void HandleSsePayload(string data)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                return;
            }

            using (doc)
            {
                var ev = doc.RootElement;
                if (ev.ValueKind != JsonValueKind.Object)
                    return;

                string? eventType = TryGetString(ev, "type");
                switch (eventType)
                {
                    case "message_start":
                        if (ev.TryGetProperty("message", out var msgEl) &&
                            msgEl.ValueKind == JsonValueKind.Object &&
                            msgEl.TryGetProperty("usage", out var u) &&
                            u.ValueKind == JsonValueKind.Object)
                        {
                            sawUsage = true;
                            uncachedIn = TryGetInt(u, "input_tokens") ?? uncachedIn;
                            cacheRead = TryGetInt(u, "cache_read_input_tokens") ?? cacheRead;
                            cacheWrite = TryGetInt(u, "cache_creation_input_tokens") ?? cacheWrite;
                            outputTokens = TryGetInt(u, "output_tokens") ?? outputTokens;
                        }
                        break;

                    case "content_block_start":
                        if (activeToolBlockIndex is null &&
                            TryGetInt(ev, "index") is { } startIdx &&
                            ev.TryGetProperty("content_block", out var blockEl) &&
                            blockEl.ValueKind == JsonValueKind.Object &&
                            TryGetString(blockEl, "type") == "tool_use")
                        {
                            activeToolBlockIndex = startIdx;
                        }
                        break;

                    case "content_block_delta":
                        if (ev.TryGetProperty("delta", out var deltaEl) &&
                            deltaEl.ValueKind == JsonValueKind.Object)
                        {
                            string? deltaType = TryGetString(deltaEl, "type");
                            int? blockIdx = TryGetInt(ev, "index");
                            if (deltaType == "input_json_delta" && TryGetString(deltaEl, "partial_json") is { } partial)
                            {
                                if (activeToolBlockIndex is null || blockIdx is null || blockIdx == activeToolBlockIndex)
                                {
                                    if (partial.Length > MaxResponseBytes - toolJsonBuffer.Length)
                                        throw LLMClientException.InvalidResponse("Anthropic streaming response exceeded 2 MB limit.");
                                    toolJsonBuffer.Append(partial);
                                    scanner.Feed(partial, onActionReady);
                                    if (sayScanner is not null)
                                    {
                                        string sayDelta = sayScanner.Feed(partial);
                                        if (sayDelta.Length > 0)
                                            onSayDelta!(sayDelta);
                                    }
                                }
                            }
                            else if (deltaType == "text_delta" && TryGetString(deltaEl, "text") is { } txt)
                            {
                                if (txt.Length > MaxResponseBytes - textBuffer.Length)
                                    throw LLMClientException.InvalidResponse("Anthropic streaming text response exceeded 2 MB limit.");
                                textBuffer.Append(txt);
                            }
                        }
                        break;

                    case "message_delta":
                        if (ev.TryGetProperty("usage", out var mdUsage) &&
                            mdUsage.ValueKind == JsonValueKind.Object)
                        {
                            sawUsage = true;
                            if (TryGetInt(mdUsage, "output_tokens") is { } outTok)
                                outputTokens = outTok;
                        }
                        if (ev.TryGetProperty("delta", out var mdDelta) &&
                            mdDelta.ValueKind == JsonValueKind.Object &&
                            TryGetString(mdDelta, "stop_reason") == "max_tokens")
                        {
                            throw LLMClientException.InvalidResponse("Anthropic response truncated at max_tokens");
                        }
                        break;

                    case "error":
                        string errMsg = "Anthropic stream error";
                        if (ev.TryGetProperty("error", out var errEl) &&
                            errEl.ValueKind == JsonValueKind.Object &&
                            TryGetString(errEl, "message") is { Length: > 0 } nested)
                        {
                            errMsg = nested;
                        }
                        throw LLMClientException.InvalidResponse(LlmNetworking.ScrubErrorBody(errMsg, payload.ApiKey));
                }
            }
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[8192];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0)
                break;

            List<string> lines;
            try
            {
                lines = sseDecoder.Feed(buffer.AsSpan(0, read));
            }
            catch (InvalidOperationException ex)
            {
                throw LLMClientException.InvalidResponse(ex.Message);
            }
            foreach (string line in lines)
                HandleSsePayload(line);
        }

        foreach (string line in sseDecoder.Flush())
            HandleSsePayload(line);

        ModelPlanResponse plan;
        if (toolJsonBuffer.Length > 0)
        {
            plan = JarvisPrompts.ParsePlanJson(toolJsonBuffer.ToString());
        }
        else if (textBuffer.Length > 0)
        {
            plan = JarvisPrompts.ParsePlanFromTextFallback(textBuffer.ToString());
        }
        else
        {
            throw LLMClientException.InvalidResponse("Empty Anthropic streaming response");
        }

        var usage = sawUsage
            ? new LLMTokenUsage(
                uncachedIn + cacheWrite,
                cacheRead,
                cacheWrite,
                outputTokens,
                JarvisPrompts.EstimateCostUsd(payload.ModelId, uncachedIn, cacheRead, cacheWrite, outputTokens))
            : new LLMTokenUsage();

        return new LLMResponseResult(plan, LlmNetworking.ElapsedMs(startTimestamp), payload.ModelId, usage);
    }

    private static HttpRequestMessage CreateRequest(string apiKey, string json, bool acceptSse)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, EndpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = LlmNetworking.CreateJsonContent(json)
        };
        req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        if (acceptSse)
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        return req;
    }

    private static LLMTokenUsage? ParseUsage(JsonElement root, string modelId)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return null;

        int uncachedIn = TryGetInt(u, "input_tokens") ?? 0;
        int cacheRead = TryGetInt(u, "cache_read_input_tokens") ?? 0;
        int cacheWrite = TryGetInt(u, "cache_creation_input_tokens") ?? 0;
        int output = TryGetInt(u, "output_tokens") ?? 0;
        double usd = JarvisPrompts.EstimateCostUsd(modelId, uncachedIn, cacheRead, cacheWrite, output);
        return new LLMTokenUsage(uncachedIn + cacheWrite, cacheRead, cacheWrite, output, usd);
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v) ? v : null;
}
