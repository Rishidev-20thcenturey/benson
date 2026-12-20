using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;

namespace Benson.Core.Networking;

/// <summary>
/// OpenAI Responses API client (<c>POST https://api.openai.com/v1/responses</c>) with SSE streaming
/// tool-call execution, <c>store: false</c>, <c>detail: "original"</c> vision screenshots (with automatic
/// <c>"high"</c> fallback for <c>gpt-6.1-terra</c> and other models), effort-scaled <c>max_output_tokens</c>,
/// <c>ServerStreamError</c> / <c>Refusal</c> mapping, <see cref="LlmRetryContext"/> header recording,
/// and early <c>onIgnoreKnown</c> streaming detection.
/// </summary>
public sealed class OpenAIClient : IJarvisLLMClient
{
    private const string PromptCacheKey = "jarvis-desktop-v4";
    private const string DefaultImageDetail = "original";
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

    /// <summary>
    /// Pricing multiplier applied when OpenAI Fast Mode (<c>service_tier: "fast"</c>) is active.
    /// </summary>
    public static double FastModeMultiplier(bool enabled) => enabled ? 2.0 : 1.0;

    /// <summary>
    /// Scales <c>max_output_tokens</c> by reasoning effort (<c>none</c>/<c>low</c>: 4096, <c>medium</c>: 8192,
    /// <c>high</c>: 16384, <c>xhigh</c>/<c>max</c>: 32000).
    /// </summary>
    public static int MaxOutputTokens(string? effort) =>
        (effort ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "none" or "low" => 4096,
            "medium" => 8192,
            "high" => 16384,
            "xhigh" or "max" => 32000,
            _ => 4096
        };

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
        bool fastMode = UseFastMode;
        bool hasImage = payload.Messages.Any(static m => m.HasImage);
        string currentEffort = payload.ReasoningEffort.OpenAIValue(payload.ModelId, payload.Tier);
        string currentDetail = DefaultImageDetail;
        bool retriedDetail = false;
        bool retriedEffort = false;
        string finalBody;

        while (true)
        {
            var (body, status) = await SendResponsesRequestAsync(
                payload, currentEffort, currentDetail, fastMode, ct).ConfigureAwait(false);
            if (status is >= 200 and < 300)
            {
                finalBody = body;
                break;
            }

            string scrubbed = LlmNetworking.ScrubErrorBody(body, payload.ApiKey);
            if (status == 400)
            {
                if (!retriedDetail && hasImage && currentDetail == DefaultImageDetail && IsImageDetailError(scrubbed))
                {
                    retriedDetail = true;
                    currentDetail = "high";
                    continue;
                }
                if (!retriedEffort && currentEffort is "xhigh" or "none")
                {
                    retriedEffort = true;
                    currentEffort = currentEffort == "xhigh" ? "high" : "low";
                    continue;
                }
            }

            throw LLMClientException.HttpError(status, scrubbed);
        }

        var (plan, usage) = ParseResponsesApiResponse(finalBody, payload.ModelId, fastMode);
        return new LLMResponseResult(plan, LlmNetworking.ElapsedMs(start), payload.ModelId, usage);
    }

    /// <inheritdoc />
    public Task<LLMResponseResult> ExecutePlanStreamingAsync(
        LLMRequestPayload payload,
        Action<ActionStep> onActionReady,
        CancellationToken ct = default) =>
        ExecutePlanStreamingAsync(payload, onActionReady, onSayDelta: null, onIgnoreKnown: null, ct);

    /// <inheritdoc />
    public Task<LLMResponseResult> ExecutePlanStreamingAsync(
        LLMRequestPayload payload,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        CancellationToken ct = default) =>
        ExecutePlanStreamingAsync(payload, onActionReady, onSayDelta, onIgnoreKnown: null, ct);

    /// <inheritdoc />
    public async Task<LLMResponseResult> ExecutePlanStreamingAsync(
        LLMRequestPayload payload,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        Action<bool>? onIgnoreKnown,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(payload.ApiKey))
            throw LLMClientException.MissingApiKey();

        long start = Stopwatch.GetTimestamp();
        bool fastMode = UseFastMode;
        bool hasImage = payload.Messages.Any(static m => m.HasImage);
        string currentEffort = payload.ReasoningEffort.OpenAIValue(payload.ModelId, payload.Tier);
        string currentDetail = DefaultImageDetail;
        bool retriedDetail = false;
        bool retriedEffort = false;
        Action<bool>? effectiveIgnore = CombineIgnoreCallbacks(onIgnoreKnown, payload.OnIgnoreKnown);

        while (true)
        {
            try
            {
                return await StreamResponsesRequestAsync(
                    payload,
                    currentEffort,
                    currentDetail,
                    fastMode,
                    start,
                    onActionReady,
                    onSayDelta,
                    effectiveIgnore,
                    ct).ConfigureAwait(false);
            }
            catch (LLMClientException ex) when (ex.Kind == LLMClientErrorKind.HttpError && ex.StatusCode == 400)
            {
                string errText = ex.Detail ?? ex.Message;
                if (!retriedDetail && hasImage && currentDetail == DefaultImageDetail && IsImageDetailError(errText))
                {
                    retriedDetail = true;
                    currentDetail = "high";
                    continue;
                }
                if (!retriedEffort && currentEffort is "xhigh" or "none")
                {
                    retriedEffort = true;
                    currentEffort = currentEffort == "xhigh" ? "high" : "low";
                    continue;
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Builds the serialized OpenAI Responses API request JSON payload.
    /// </summary>
    public static string BuildRequestJson(
        LLMRequestPayload payload,
        string? effortOverride = null,
        bool stream = false,
        bool fastMode = false,
        string? imageDetailOverride = null) =>
        LlmNetworking.SerializeSortedJson(BuildRequestNode(payload, effortOverride, stream, fastMode, imageDetailOverride));

    /// <summary>
    /// Builds the complete <see cref="HttpRequestMessage"/> (endpoint, bearer auth, and the JSON body of
    /// <see cref="BuildRequestJson"/> sent as UTF-8 without an intermediate string).
    /// </summary>
    public static HttpRequestMessage BuildHttpRequest(
        LLMRequestPayload payload,
        string? effortOverride = null,
        bool stream = false,
        bool fastMode = false,
        string? imageDetailOverride = null)
    {
        HttpContent body = LlmNetworking.CreateSortedJsonContent(
            BuildRequestNode(payload, effortOverride, stream, fastMode, imageDetailOverride));
        return CreateRequest(payload.ApiKey, body, acceptSse: stream);
    }

    private static JsonObject BuildRequestNode(
        LLMRequestPayload payload,
        string? effortOverride,
        bool stream,
        bool fastMode,
        string? imageDetailOverride)
    {
        string imageDetail = string.IsNullOrWhiteSpace(imageDetailOverride) ? DefaultImageDetail : imageDetailOverride;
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
                        ["detail"] = imageDetail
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
        int maxOut = MaxOutputTokens(effort);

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
            ["store"] = false,
            ["reasoning"] = new JsonObject { ["effort"] = effort }
        };

        if (stream)
            root["stream"] = true;
        if (fastMode)
            root["service_tier"] = "fast";

        return root;
    }

    /// <summary>
    /// Parses a non-streaming OpenAI Responses API JSON response into a plan and token usage,
    /// mapping <c>refusal</c> output items to <see cref="LLMClientException.Refusal"/>.
    /// </summary>
    public static (ModelPlanResponse Plan, LLMTokenUsage Usage) ParseResponsesApiResponse(
        string json,
        string modelId,
        bool fastMode = false)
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

            var usage = ParseUsage(root, modelId, fastMode) ?? new LLMTokenUsage();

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

                var refusalTexts = new List<string>();
                foreach (var item in output.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    if (TryGetString(item, "type") == "refusal")
                    {
                        refusalTexts.Add(TryGetString(item, "refusal") ?? TryGetString(item, "text") ?? string.Empty);
                    }

                    if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in content.EnumerateArray())
                        {
                            if (part.ValueKind == JsonValueKind.Object && TryGetString(part, "type") == "refusal")
                            {
                                refusalTexts.Add(TryGetString(part, "refusal") ?? TryGetString(part, "text") ?? string.Empty);
                            }
                        }
                    }
                }

                if (refusalTexts.Count > 0)
                {
                    string combined = string.Join(
                        " ",
                        refusalTexts.Select(static s => s.Trim()).Where(static s => s.Length > 0));
                    throw LLMClientException.Refusal(combined);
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

    public static (string ErrorType, string Message) ExtractStreamError(JsonElement ev, string secretKey)
    {
        JsonElement? errObj = null;
        if (ev.TryGetProperty("response", out var rObj) &&
            rObj.ValueKind == JsonValueKind.Object &&
            rObj.TryGetProperty("error", out var rErr) &&
            rErr.ValueKind == JsonValueKind.Object)
        {
            errObj = rErr;
        }
        else if (ev.TryGetProperty("error", out var dErr) && dErr.ValueKind == JsonValueKind.Object)
        {
            errObj = dErr;
        }

        string? rawCode = (errObj is { } e1 ? TryGetString(e1, "code") : null) ?? TryGetString(ev, "code");
        string? evType = TryGetString(ev, "type");
        string? rawType = (errObj is { } e2 ? TryGetString(e2, "type") : null)
            ?? (evType is "error" or "response.failed" ? null : evType);
        string rawMsg = (errObj is { } e3 ? TryGetString(e3, "message") : null)
            ?? TryGetString(ev, "message")
            ?? "OpenAI stream error";

        string cleanedMsg = LlmNetworking.ScrubErrorBody(rawMsg, secretKey);
        string resolvedType = NormalizeStreamErrorType(rawCode, rawType, cleanedMsg);
        return (resolvedType, cleanedMsg);
    }

    private static string NormalizeStreamErrorType(string? rawCode, string? rawType, string message)
    {
        string code = (rawCode ?? string.Empty).Trim().ToLowerInvariant();
        string type = (rawType ?? string.Empty).Trim().ToLowerInvariant();
        string lowMsg = message.ToLowerInvariant();

        if (code == "insufficient_quota" || code.Contains("billing", StringComparison.Ordinal) ||
            type == "billing_error" || LlmRetryPolicy.BodySaysDoNotRetry(message))
        {
            return "billing_error";
        }
        if (code == "invalid_api_key" || type == "authentication_error")
            return "authentication_error";
        if (code.Contains("rate_limit", StringComparison.Ordinal) || type == "rate_limit_error")
            return "rate_limit_error";
        if (code.Contains("overload", StringComparison.Ordinal) || type == "overloaded_error" ||
            lowMsg.Contains("overloaded", StringComparison.Ordinal))
        {
            return "overloaded_error";
        }
        if (code.Contains("timeout", StringComparison.Ordinal) || type == "timeout_error")
            return "timeout_error";
        if (code == "server_error" || type is "server_error" or "api_error")
            return "api_error";
        if (type.Length > 0)
            return type;
        if (code.Length > 0)
            return code;
        return "api_error";
    }

    private static bool IsImageDetailError(string errorBody)
    {
        string low = (errorBody ?? string.Empty).ToLowerInvariant();
        return low.Contains("detail", StringComparison.Ordinal) ||
               low.Contains("original", StringComparison.Ordinal);
    }

    private async Task<(string Body, int Status)> SendResponsesRequestAsync(
        LLMRequestPayload payload,
        string effortOverride,
        string imageDetailOverride,
        bool fastMode,
        CancellationToken ct)
    {
        using var req = BuildHttpRequest(payload, effortOverride, stream: false, fastMode: fastMode, imageDetailOverride: imageDetailOverride);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        LlmRetryContext.Record(resp);
        int status = (int)resp.StatusCode;
        string body = status is >= 200 and < 300
            ? await LlmNetworking.ReadLimitedStringAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false)
            : await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
        return (body, status);
    }

    private async Task<LLMResponseResult> StreamResponsesRequestAsync(
        LLMRequestPayload payload,
        string effortOverride,
        string imageDetailOverride,
        bool fastMode,
        long startTimestamp,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        Action<bool>? onIgnoreKnown,
        CancellationToken ct)
    {
        using var req = BuildHttpRequest(payload, effortOverride, stream: true, fastMode: fastMode, imageDetailOverride: imageDetailOverride);
        using var resp = await _streamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        LlmRetryContext.Record(resp);
        int status = (int)resp.StatusCode;
        if (status is < 200 or >= 300)
        {
            string errRaw = await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
            throw LLMClientException.HttpError(status, LlmNetworking.ScrubErrorBody(errRaw, payload.ApiKey));
        }

        var sseDecoder = new SseLineDecoder();
        var scanner = new StreamingActionScanner();
        var sayScanner = onSayDelta is not null ? new StreamingSayScanner() : null;
        var ignoreScanner = onIgnoreKnown is not null ? new StreamingIgnoreFlagScanner() : null;
        var argBuffer = new StringBuilder(512);
        var textBuffer = new StringBuilder(256);
        var refusalBuffer = new StringBuilder(128);
        bool sawRefusal = false;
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
                            if (ignoreScanner is not null && ignoreScanner.Feed(delta) is { } ignoreFlag)
                                onIgnoreKnown!(ignoreFlag);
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

                    case "response.refusal.delta":
                        sawRefusal = true;
                        if (TryGetString(ev, "delta") is { } refDelta && refusalBuffer.Length + refDelta.Length <= MaxResponseBytes)
                            refusalBuffer.Append(refDelta);
                        break;

                    case "response.refusal.done":
                        sawRefusal = true;
                        if (TryGetString(ev, "refusal") is { Length: > 0 } fullRefusal)
                        {
                            refusalBuffer.Clear();
                            refusalBuffer.Append(fullRefusal);
                        }
                        break;

                    case "response.content_part.added":
                    case "response.content_part.done":
                        if (ev.TryGetProperty("part", out var partObj) &&
                            partObj.ValueKind == JsonValueKind.Object &&
                            TryGetString(partObj, "type") == "refusal")
                        {
                            sawRefusal = true;
                            string? refTxt = TryGetString(partObj, "refusal") ?? TryGetString(partObj, "text");
                            if (!string.IsNullOrEmpty(refTxt))
                            {
                                refusalBuffer.Clear();
                                refusalBuffer.Append(refTxt);
                            }
                        }
                        break;

                    case "response.completed":
                        if (ev.TryGetProperty("response", out var respObj) && respObj.ValueKind == JsonValueKind.Object)
                        {
                            string rawCompleted = respObj.GetRawText();
                            if (rawCompleted.Length > MaxResponseBytes)
                                throw LLMClientException.InvalidResponse("OpenAI completed response exceeded 2 MB limit.");
                            completedJson = rawCompleted;
                            usage = ParseUsage(respObj, payload.ModelId, fastMode) ?? usage;
                        }
                        break;

                    case "response.failed":
                    {
                        var (errType, errMsg) = ExtractStreamError(ev, payload.ApiKey);
                        throw LLMClientException.ServerStreamError(errType, errMsg);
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
                        var (errType, errMsg) = ExtractStreamError(ev, payload.ApiKey);
                        throw LLMClientException.ServerStreamError(errType, errMsg);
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
        else if (sawRefusal)
        {
            throw LLMClientException.Refusal(refusalBuffer.ToString().Trim());
        }
        else if (completedJson is not null)
        {
            try
            {
                var parsedCompleted = ParseResponsesApiResponse(completedJson, payload.ModelId, fastMode);
                plan = parsedCompleted.Plan;
                usage ??= parsedCompleted.Usage;
            }
            catch (LLMClientException ex) when (ex.Kind == LLMClientErrorKind.Refusal)
            {
                throw;
            }
            catch (LLMClientException)
            {
                if (textBuffer.Length > 0)
                    plan = JarvisPrompts.ParsePlanFromTextFallback(textBuffer.ToString());
                else
                    throw;
            }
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

    private static Action<bool>? CombineIgnoreCallbacks(Action<bool>? primary, Action<bool>? secondary)
    {
        if (primary is null) return secondary;
        if (secondary is null || ReferenceEquals(primary, secondary)) return primary;
        return flag =>
        {
            primary(flag);
            secondary(flag);
        };
    }

    private static HttpRequestMessage CreateRequest(string apiKey, HttpContent body, bool acceptSse)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, EndpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = body
        };
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        if (acceptSse)
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        return req;
    }

    private static LLMTokenUsage? ParseUsage(JsonElement root, string modelId, bool fastMode = false)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return null;

        int totalIn = TryGetInt(u, "input_tokens") ?? 0;
        int cachedRead = 0;
        if (u.TryGetProperty("input_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            cachedRead = TryGetInt(details, "cached_tokens") ?? 0;

        int uncachedIn = Math.Max(0, totalIn - cachedRead);
        int output = TryGetInt(u, "output_tokens") ?? 0;
        double usd = JarvisPrompts.EstimateCostUsd(modelId, uncachedIn, cachedRead, 0, output) * FastModeMultiplier(fastMode);
        return new LLMTokenUsage(uncachedIn, cachedRead, 0, output, usd);
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v) ? v : null;
}
