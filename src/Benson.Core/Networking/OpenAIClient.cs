using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;

namespace Benson.Core.Networking;

/// <summary>
/// OpenAI Responses API client (<c>POST https://api.openai.com/v1/responses</c>) with SSE streaming
/// tool-call execution, prompt caching (<c>prompt_cache_key: "jarvis-desktop-v4"</c>), model-aware
/// <c>reasoning.effort</c>, and automatic HTTP 400 <c>xhigh</c> -&gt; <c>high</c> / <c>none</c> -&gt; <c>low</c> retry.
/// </summary>
public sealed class OpenAIClient : IJarvisLLMClient
{
    private const string PromptCacheKey = "jarvis-desktop-v4";
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private static readonly Uri EndpointUri = new("https://api.openai.com/v1/responses");

    private readonly HttpClient _httpClient;
    private readonly HttpClient _streamClient;
    private bool _useFastMode;

    /// <summary>
    /// Opt-in OpenAI Fast mode (<c>service_tier: "fast"</c>, ~2x token cost).
    /// </summary>
    public bool UseFastMode
    {
        get => Volatile.Read(ref _useFastMode);
        set => Volatile.Write(ref _useFastMode, value);
    }

    /// <summary>
    /// Shared singleton client backed by hardened connection pools.
    /// </summary>
    public static OpenAIClient Shared { get; } = new();

    /// <summary>
    /// Initializes a new instance, optionally using a custom <see cref="HttpClient"/> for testing.
    /// </summary>
    public OpenAIClient(HttpClient? httpClient = null)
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
        string effort = payload.ReasoningEffort.OpenAIValue(payload.ModelId, payload.Tier);

        var (body, status) = await SendResponsesRequestAsync(payload, effort, ct).ConfigureAwait(false);
        string finalBody;

        if (status == 400 && effort is "xhigh" or "none")
        {
            string fallback = effort == "xhigh" ? "high" : "low";
            var retry = await SendResponsesRequestAsync(payload, fallback, ct).ConfigureAwait(false);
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

        var (plan, usage) = ParseResponsesApiResponse(finalBody, payload.ModelId);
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
        string effort = payload.ReasoningEffort.OpenAIValue(payload.ModelId, payload.Tier);

        try
        {
            return await StreamResponsesRequestAsync(payload, effort, start, onActionReady, onSayDelta, ct).ConfigureAwait(false);
        }
        catch (LLMClientException ex) when (ex.Kind == LLMClientErrorKind.HttpError && ex.StatusCode == 400 && effort is "xhigh" or "none")
        {
            string fallback = effort == "xhigh" ? "high" : "low";
            return await StreamResponsesRequestAsync(payload, fallback, start, onActionReady, onSayDelta, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds the serialized OpenAI Responses API request JSON payload.
    /// </summary>
    public static string BuildRequestJson(LLMRequestPayload payload, string? effortOverride = null, bool stream = false, bool fastMode = false)
    {
        var inputItems = new JsonArray();
        foreach (var msg in payload.Messages)
        {
            if (msg.Role == ConversationRole.Assistant)
            {
                inputItems.Add(new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "output_text",
                            ["text"] = msg.Text
                        }
                    }
                });
            }
            else
            {
                var content = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = msg.Text
                    }
                };
                if (msg.ResolvedImageBase64() is { Length: > 0 } b64)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "input_image",
                        ["image_url"] = $"data:image/jpeg;base64,{b64}",
                        ["detail"] = "auto"
                    });
                }
                inputItems.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = content
                });
            }
        }

        string effort = effortOverride ?? payload.ReasoningEffort.OpenAIValue(payload.ModelId, payload.Tier);
        int maxOut = effort is "high" or "xhigh" ? 4096 : 2048;

        var root = new JsonObject
        {
            ["model"] = payload.ModelId,
            ["instructions"] = payload.SystemPrompt,
            ["input"] = inputItems,
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = JarvisPrompts.ExecuteBatchToolName,
                    ["description"] = JarvisPrompts.ExecuteBatchToolDescription,
                    ["parameters"] = JarvisPrompts.GetExecuteBatchSchemaNode()
                }
            },
            ["tool_choice"] = new JsonObject
            {
                ["type"] = "function",
                ["name"] = JarvisPrompts.ExecuteBatchToolName
            },
            ["parallel_tool_calls"] = false,
            ["max_output_tokens"] = maxOut,
            ["prompt_cache_key"] = PromptCacheKey,
            ["reasoning"] = new JsonObject { ["effort"] = effort }
        };

        if (stream)
            root["stream"] = true;
        if (fastMode)
            root["service_tier"] = "fast";

        return LlmNetworking.SerializeSortedJson(root);
    }

    /// <summary>
    /// Parses a non-streaming OpenAI Responses API JSON response into a plan and token usage.
    /// </summary>
    public static (ModelPlanResponse Plan, LLMTokenUsage Usage) ParseResponsesApiResponse(string json, string modelId)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw LLMClientException.InvalidResponse($"Invalid JSON in OpenAI response: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw LLMClientException.InvalidResponse("Root is not JSON object");

            var usage = ParseUsage(root, modelId) ?? new LLMTokenUsage();

            if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in output.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        TryGetString(item, "type") == "function_call" &&
                        TryGetString(item, "arguments") is { } args)
                    {
                        return (JarvisPrompts.ParsePlanJson(args), usage);
                    }
                }

                foreach (var item in output.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("content", out var content) &&
                        content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in content.EnumerateArray())
                        {
                            if (part.ValueKind == JsonValueKind.Object)
                            {
                                string? txt = TryGetString(part, "text");
                                if (!string.IsNullOrEmpty(txt))
                                    return (JarvisPrompts.ParsePlanFromTextFallback(txt), usage);
                            }
                        }
                    }
                }
            }

            string? outText = TryGetString(root, "output_text");
            if (!string.IsNullOrEmpty(outText))
                return (JarvisPrompts.ParsePlanFromTextFallback(outText), usage);

            throw LLMClientException.InvalidResponse("No function_call or output text in Responses API payload");
        }
    }

    private async Task<(string Body, int Status)> SendResponsesRequestAsync(
        LLMRequestPayload payload,
        string effortOverride,
        CancellationToken ct)
    {
        string json = BuildRequestJson(payload, effortOverride, stream: false, fastMode: UseFastMode);
        using var req = CreateRequest(payload.ApiKey, json, acceptSse: false);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        int status = (int)resp.StatusCode;
        string body = status is >= 200 and < 300
            ? await LlmNetworking.ReadLimitedStringAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false)
            : await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
        return (body, status);
    }

    private async Task<LLMResponseResult> StreamResponsesRequestAsync(
        LLMRequestPayload payload,
        string effortOverride,
        long startTimestamp,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        CancellationToken ct)
    {
        string json = BuildRequestJson(payload, effortOverride, stream: true, fastMode: UseFastMode);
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
        var argBuffer = new StringBuilder(512);
        var textBuffer = new StringBuilder(256);
        string? activeItemId = null;
        string? completedJson = null;
        LLMTokenUsage? usage = null;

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
                    case "response.function_call_arguments.delta":
                    {
                        string? itemId = TryGetString(ev, "item_id");
                        if (activeItemId is null && itemId is not null)
                            activeItemId = itemId;
                        if ((activeItemId is null || itemId is null || itemId == activeItemId) &&
                            TryGetString(ev, "delta") is { } delta)
                        {
                            if (delta.Length > MaxResponseBytes - argBuffer.Length)
                                throw LLMClientException.InvalidResponse("OpenAI streaming response exceeded 2 MB limit.");
                            argBuffer.Append(delta);
                            scanner.Feed(delta, onActionReady);
                            if (sayScanner is not null)
                            {
                                string sayDelta = sayScanner.Feed(delta);
                                if (sayDelta.Length > 0)
                                    onSayDelta!(sayDelta);
                            }
                        }
                        break;
                    }

                    case "response.function_call_arguments.done":
                    {
                        string? itemId = TryGetString(ev, "item_id");
                        if (argBuffer.Length == 0 &&
                            (activeItemId is null || itemId is null || itemId == activeItemId) &&
                            TryGetString(ev, "arguments") is { } full)
                        {
                            if (full.Length > MaxResponseBytes)
                                throw LLMClientException.InvalidResponse("OpenAI streaming response exceeded 2 MB limit.");
                            argBuffer.Append(full);
                        }
                        break;
                    }

                    case "response.output_text.delta":
                        if (TryGetString(ev, "delta") is { } txt)
                        {
                            if (txt.Length > MaxResponseBytes - textBuffer.Length)
                                throw LLMClientException.InvalidResponse("OpenAI streaming text response exceeded 2 MB limit.");
                            textBuffer.Append(txt);
                        }
                        break;

                    case "response.completed":
                        if (ev.TryGetProperty("response", out var respObj) && respObj.ValueKind == JsonValueKind.Object)
                        {
                            string rawCompleted = respObj.GetRawText();
                            if (rawCompleted.Length > MaxResponseBytes)
                                throw LLMClientException.InvalidResponse("OpenAI completed response exceeded 2 MB limit.");
                            completedJson = rawCompleted;
                            usage = ParseUsage(respObj, payload.ModelId) ?? usage;
                        }
                        break;

                    case "response.failed":
                    {
                        string errMsg = "OpenAI response failed";
                        if (ev.TryGetProperty("response", out var rObj) &&
                            rObj.ValueKind == JsonValueKind.Object &&
                            rObj.TryGetProperty("error", out var eObj) &&
                            eObj.ValueKind == JsonValueKind.Object &&
                            TryGetString(eObj, "message") is { Length: > 0 } nested)
                        {
                            errMsg = nested;
                        }
                        throw LLMClientException.InvalidResponse(LlmNetworking.ScrubErrorBody(errMsg, payload.ApiKey));
                    }

                    case "response.incomplete":
                    {
                        string reason = "incomplete";
                        if (ev.TryGetProperty("response", out var rObj) &&
                            rObj.ValueKind == JsonValueKind.Object &&
                            rObj.TryGetProperty("incomplete_details", out var incObj) &&
                            incObj.ValueKind == JsonValueKind.Object &&
                            TryGetString(incObj, "reason") is { Length: > 0 } r)
                        {
                            reason = r;
                        }
                        throw LLMClientException.InvalidResponse($"OpenAI response incomplete ({reason})");
                    }

                    case "error":
                    {
                        string? nested = ev.TryGetProperty("error", out var eObj) && eObj.ValueKind == JsonValueKind.Object
                            ? TryGetString(eObj, "message")
                            : null;
                        string errMsg = nested ?? TryGetString(ev, "message") ?? "OpenAI stream error";
                        throw LLMClientException.InvalidResponse(LlmNetworking.ScrubErrorBody(errMsg, payload.ApiKey));
                    }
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
        if (argBuffer.Length > 0)
        {
            plan = JarvisPrompts.ParsePlanJson(argBuffer.ToString());
        }
        else if (completedJson is not null && TryParseCompleted(completedJson, payload.ModelId) is { } parsedCompleted)
        {
            plan = parsedCompleted.Plan;
            usage ??= parsedCompleted.Usage;
        }
        else if (textBuffer.Length > 0)
        {
            plan = JarvisPrompts.ParsePlanFromTextFallback(textBuffer.ToString());
        }
        else
        {
            throw LLMClientException.InvalidResponse("Empty OpenAI streaming response");
        }

        return new LLMResponseResult(plan, LlmNetworking.ElapsedMs(startTimestamp), payload.ModelId, usage ?? new LLMTokenUsage());
    }

    private static (ModelPlanResponse Plan, LLMTokenUsage Usage)? TryParseCompleted(
        string completedJson,
        string modelId)
    {
        try
        {
            return ParseResponsesApiResponse(completedJson, modelId);
        }
        catch (LLMClientException)
        {
            return null;
        }
    }

    private static HttpRequestMessage CreateRequest(string apiKey, string json, bool acceptSse)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, EndpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = LlmNetworking.CreateJsonContent(json)
        };
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        if (acceptSse)
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        return req;
    }

    private static LLMTokenUsage? ParseUsage(JsonElement root, string modelId)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return null;

        int totalIn = TryGetInt(u, "input_tokens") ?? 0;
        int cachedRead = 0;
        if (u.TryGetProperty("input_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            cachedRead = TryGetInt(details, "cached_tokens") ?? 0;

        int uncachedIn = Math.Max(0, totalIn - cachedRead);
        int output = TryGetInt(u, "output_tokens") ?? 0;
        double usd = JarvisPrompts.EstimateCostUsd(modelId, uncachedIn, cachedRead, 0, output);
        return new LLMTokenUsage(uncachedIn, cachedRead, 0, output, usd);
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v) ? v : null;
}
