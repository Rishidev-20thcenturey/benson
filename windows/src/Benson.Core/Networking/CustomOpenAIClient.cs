using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Networking;

/// <summary>
/// Universal OpenAI-compatible Chat Completions client (<c>/chat/completions</c>) with cached per-(host, model)
/// capability negotiation, bearer token transport over HTTPS or loopback only, OpenRouter ranking headers
/// (<c>X-Title: Benson</c>, <c>HTTP-Referer</c>), <see cref="LlmRetryContext"/> header recording,
/// <see cref="LLMClientErrorKind.ServerStreamError"/> mapping, and SSE streaming with early <c>onIgnoreKnown</c> detection.
/// </summary>
public sealed class CustomOpenAIClient : IJarvisLLMClient
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;

    private sealed record EndpointCapabilities(
        bool ForceToolChoice = true,
        bool IncludeReasoningEffort = true,
        bool SupportsStreaming = true,
        bool IncludeThinkingToggle = true);

    private static readonly EndpointCapabilities DefaultCapabilities = new(true, true, true, true);

    private readonly HttpClient _httpClient;
    private readonly HttpClient _streamClient;
    private readonly ConcurrentDictionary<string, EndpointCapabilities> _capabilities = new(StringComparer.Ordinal);

    /// <summary>
    /// Shared singleton client backed by hardened connection pools.
    /// </summary>
    public static CustomOpenAIClient Shared { get; } = new();

    /// <summary>
    /// Initializes a new instance, optionally using a custom <see cref="HttpClient"/> for testing.
    /// </summary>
    public CustomOpenAIClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _streamClient = httpClient;
        }
        else
        {
            _httpClient = LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(70));
            _streamClient = LlmNetworking.SharedStreamClient;
        }
    }

    /// <inheritdoc />
    public void PrewarmConnection(string? customBaseUrl = null)
    {
        if (ResolvedEndpointUrl(customBaseUrl ?? string.Empty) is { } uri &&
            uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            string.IsNullOrEmpty(uri.Query) &&
            string.IsNullOrEmpty(uri.Fragment))
        {
            LlmNetworking.Prewarm(uri, _streamClient);
        }
    }

    /// <summary>
    /// Resolves a base URL to its <c>/chat/completions</c> endpoint <see cref="Uri"/>, or <see langword="null"/> if invalid.
    /// </summary>
    public static Uri? ResolvedEndpointUrl(string? baseUrl)
    {
        string trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            return null;

        string candidate = trimmed.EndsWith("/chat/completions", StringComparison.Ordinal)
            ? trimmed
            : $"{trimmed}/chat/completions";

        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ? uri : null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="uri"/> targets <c>localhost</c>, <c>127.0.0.1</c>, or <c>::1</c>.
    /// </summary>
    public static bool IsLocalEndpoint(Uri uri)
    {
        string host = uri.Host.Trim('[', ']').ToLowerInvariant();
        return host is "localhost" or "127.0.0.1" or "::1";
    }

    /// <summary>
    /// Returns <see langword="true"/> when the saved API key should be sent as a <c>Bearer</c> header to
    /// <paramref name="endpointUri"/>: always over HTTPS, and over plain HTTP only to loopback hosts, where
    /// traffic never leaves the machine. That lets keyed local servers (LM Studio, llama.cpp or vLLM started
    /// with an API key) authenticate. Non-local HTTP endpoints are rejected by
    /// <see cref="ValidateEndpointSecurity"/>, so a key never crosses a network in plaintext. The key check
    /// in Settings (<see cref="ApiKeyValidator.BuildRequest"/>) follows the same rule.
    /// </summary>
    public static bool ShouldAttachBearerKey(string? apiKey, Uri? endpointUri)
    {
        if (string.IsNullOrEmpty(apiKey) || endpointUri is null || !endpointUri.IsAbsoluteUri)
            return false;
        if (endpointUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return true;
        return endpointUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && IsLocalEndpoint(endpointUri);
    }

    /// <summary>
    /// Validates that <paramref name="uri"/> uses HTTPS (or HTTP solely for loopback hosts) and that
    /// non-local endpoints provide an API key.
    /// </summary>
    public static void ValidateEndpointSecurity(Uri uri, string apiKey, out bool isLocal)
    {
        if (uri is null || !uri.IsAbsoluteUri || string.IsNullOrWhiteSpace(uri.Host))
            throw LLMClientException.InvalidEndpoint(PrivacyRedactor.RedactText(uri?.ToString() ?? "(empty)"));

        bool hasRawAt = false;
        string orig = uri.OriginalString;
        int schemeSep = orig.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep >= 0)
        {
            int authEnd = orig.IndexOfAny(['/', '?', '#', '\\'], schemeSep + 3);
            string auth = authEnd >= 0 ? orig[(schemeSep + 3)..authEnd] : orig[(schemeSep + 3)..];
            hasRawAt = auth.Contains('@');
        }
        if (hasRawAt || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw LLMClientException.InvalidEndpoint(
                "Custom endpoint URL must not contain credentials, query parameters, or fragments");
        }

        string scheme = uri.Scheme.ToLowerInvariant();
        isLocal = IsLocalEndpoint(uri);

        if (scheme != "https" && !(scheme == "http" && isLocal))
        {
            throw LLMClientException.InvalidEndpoint(
                "HTTPS is required for non-local Custom endpoints to protect your API key");
        }

        if (!isLocal && string.IsNullOrEmpty(apiKey))
            throw LLMClientException.MissingApiKey();
    }

    /// <inheritdoc />
    public async Task<LLMResponseResult> ExecutePlanAsync(LLMRequestPayload payload, CancellationToken ct = default)
    {
        var endpointUri = ResolvedEndpointUrl(payload.CustomBaseUrl)
            ?? throw LLMClientException.InvalidEndpoint(PrivacyRedactor.RedactText(payload.CustomBaseUrl ?? "(empty)"));
        ValidateEndpointSecurity(endpointUri, payload.ApiKey, out bool isLocal);

        long start = Stopwatch.GetTimestamp();
        string key = CapabilityKey(endpointUri, payload.ModelId);
        var caps = _capabilities.GetValueOrDefault(key, DefaultCapabilities);

        var (body, status) = await SendRequestAsync(
            payload, endpointUri, caps.ForceToolChoice, caps.IncludeReasoningEffort, caps.IncludeThinkingToggle, isLocal, ct).ConfigureAwait(false);

        string finalBody;
        if ((status is 400 or 422) && (caps.ForceToolChoice || caps.IncludeReasoningEffort || caps.IncludeThinkingToggle))
        {
            _capabilities.AddOrUpdate(
                key,
                new EndpointCapabilities(ForceToolChoice: false, IncludeReasoningEffort: false, SupportsStreaming: true, IncludeThinkingToggle: false),
                (_, existing) => existing with { ForceToolChoice = false, IncludeReasoningEffort = false, IncludeThinkingToggle = false });

            var retry = await SendRequestAsync(
                payload, endpointUri, forceToolChoice: false, includeReasoningEffort: false, includeThinkingToggle: false, isLocal, ct).ConfigureAwait(false);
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

        var (plan, usage) = ParseChatCompletionsResponse(finalBody, payload.ModelId, isLocal, endpointUri);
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
        var endpointUri = ResolvedEndpointUrl(payload.CustomBaseUrl)
            ?? throw LLMClientException.InvalidEndpoint(PrivacyRedactor.RedactText(payload.CustomBaseUrl ?? "(empty)"));
        ValidateEndpointSecurity(endpointUri, payload.ApiKey, out bool isLocal);

        string key = CapabilityKey(endpointUri, payload.ModelId);
        var caps = _capabilities.GetValueOrDefault(key, DefaultCapabilities);
        if (!caps.SupportsStreaming)
            return await ExecutePlanAsync(payload, ct).ConfigureAwait(false);

        long start = Stopwatch.GetTimestamp();
        Action<bool>? effectiveIgnore = CombineIgnoreCallbacks(onIgnoreKnown, payload.OnIgnoreKnown);

        async Task<HttpResponseMessage> SendStreamAsync(EndpointCapabilities c)
        {
            using var request = BuildHttpRequest(
                payload, endpointUri, c.ForceToolChoice, c.IncludeReasoningEffort, c.IncludeThinkingToggle, isLocal, acceptSse: true);
            var response = await _streamClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            LlmRetryContext.Record(response);
            return response;
        }

        var activeCaps = caps;
        var resp = await SendStreamAsync(activeCaps).ConfigureAwait(false);
        try
        {
            int status = (int)resp.StatusCode;

            if ((status is 400 or 422) && (activeCaps.ForceToolChoice || activeCaps.IncludeReasoningEffort || activeCaps.IncludeThinkingToggle))
            {
                _ = await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
                resp.Dispose();
                var relaxed = new EndpointCapabilities(
                    ForceToolChoice: false,
                    IncludeReasoningEffort: false,
                    SupportsStreaming: true,
                    IncludeThinkingToggle: false);
                _capabilities[key] = relaxed;
                activeCaps = relaxed;
                resp = await SendStreamAsync(activeCaps).ConfigureAwait(false);
                status = (int)resp.StatusCode;
            }

            if (status is 400 or 422)
            {
                _ = await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
                _capabilities[key] = new EndpointCapabilities(
                    ForceToolChoice: false,
                    IncludeReasoningEffort: false,
                    SupportsStreaming: false,
                    IncludeThinkingToggle: false);
                return await ExecutePlanAsync(payload, ct).ConfigureAwait(false);
            }

            if (status is < 200 or >= 300)
            {
                string errRaw = await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
                throw LLMClientException.HttpError(status, LlmNetworking.ScrubErrorBody(errRaw, payload.ApiKey));
            }

            var sseDecoder = new SseLineDecoder();
            var scanner = new StreamingActionScanner();
            var sayScanner = onSayDelta is not null ? new StreamingSayScanner() : null;
            var ignoreScanner = effectiveIgnore is not null ? new StreamingIgnoreFlagScanner() : null;
            var argBuffer = new StringBuilder(512);
            var textBuffer = new StringBuilder(256);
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
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        return;

                    if (ParseStreamError(root, payload.ApiKey) is { } streamErr)
                        throw streamErr;

                    if (ParseUsage(root, payload.ModelId, isLocal, endpointUri) is { } parsedUsage)
                        usage = parsedUsage;

                    if (root.TryGetProperty("choices", out var choices) &&
                        choices.ValueKind == JsonValueKind.Array &&
                        choices.GetArrayLength() > 0 &&
                        choices[0].ValueKind == JsonValueKind.Object &&
                        choices[0].TryGetProperty("delta", out var delta) &&
                        delta.ValueKind == JsonValueKind.Object)
                    {
                        if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tc in toolCalls.EnumerateArray())
                            {
                                if (tc.ValueKind != JsonValueKind.Object)
                                    continue;
                                int tcIdx = TryGetInt(tc, "index") ?? 0;
                                if (tcIdx != 0)
                                    continue;
                                if (tc.TryGetProperty("function", out var fn) &&
                                    fn.ValueKind == JsonValueKind.Object &&
                                    TryGetString(fn, "arguments") is { } argChunk)
                                {
                                    if (argChunk.Length > MaxResponseBytes - argBuffer.Length)
                                        throw LLMClientException.InvalidResponse("Custom provider streaming response exceeded 2 MB limit.");
                                    argBuffer.Append(argChunk);
                                    if (ignoreScanner is not null && ignoreScanner.Feed(argChunk) is { } ignoreFlag)
                                        effectiveIgnore!(ignoreFlag);
                                    scanner.Feed(argChunk, onActionReady);
                                    if (sayScanner is not null)
                                    {
                                        string sayDelta = sayScanner.Feed(argChunk);
                                        if (sayDelta.Length > 0)
                                            onSayDelta!(sayDelta);
                                    }
                                }
                            }
                        }

                        if (TryGetString(delta, "content") is { } contentChunk)
                        {
                            if (contentChunk.Length > MaxResponseBytes - textBuffer.Length)
                                throw LLMClientException.InvalidResponse("Custom provider streaming text response exceeded 2 MB limit.");
                            textBuffer.Append(contentChunk);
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
            else if (textBuffer.Length > 0)
            {
                plan = JarvisPrompts.ParsePlanFromTextFallback(textBuffer.ToString());
            }
            else
            {
                _capabilities.AddOrUpdate(
                    key,
                    new EndpointCapabilities(SupportsStreaming: false),
                    (_, existing) => existing with { SupportsStreaming = false });
                return await ExecutePlanAsync(payload, ct).ConfigureAwait(false);
            }

            return new LLMResponseResult(plan, LlmNetworking.ElapsedMs(start), payload.ModelId, usage ?? new LLMTokenUsage());
        }
        finally
        {
            resp.Dispose();
        }
    }

    public static LLMClientException? ParseStreamError(JsonElement root, string secretKey)
    {
        if (!root.TryGetProperty("error", out var errObj) || errObj.ValueKind != JsonValueKind.Object)
            return null;

        string rawMsg = TryGetString(errObj, "message") ?? "Custom provider stream error";
        string cleanedMsg = LlmNetworking.ScrubErrorBody(rawMsg, secretKey);
        string rawType = (TryGetString(errObj, "type") ?? string.Empty).Trim().ToLowerInvariant();
        string rawCodeStr = (TryGetString(errObj, "code") ?? string.Empty).Trim().ToLowerInvariant();
        int? rawCodeInt = TryGetInt(errObj, "code");
        string lowMsg = cleanedMsg.ToLowerInvariant();

        string errType;
        if (rawCodeInt == 401 || rawType == "authentication_error" || rawCodeStr == "invalid_api_key")
            errType = "authentication_error";
        else if (rawCodeInt == 402 || rawType == "billing_error" || rawCodeStr == "insufficient_quota" ||
                 LlmRetryPolicy.BodySaysDoNotRetry(cleanedMsg))
            errType = "billing_error";
        else if (rawCodeInt == 403 || rawType == "permission_error")
            errType = "permission_error";
        else if (rawCodeInt == 429 || rawType == "rate_limit_error" || rawCodeStr.Contains("rate_limit", StringComparison.Ordinal))
            errType = "rate_limit_error";
        else if (rawCodeInt is 503 or 529 || rawType == "overloaded_error" || lowMsg.Contains("overloaded", StringComparison.Ordinal))
            errType = "overloaded_error";
        else if (rawCodeInt is 408 or 504 || rawType == "timeout_error" || rawCodeStr.Contains("timeout", StringComparison.Ordinal))
            errType = "timeout_error";
        else if (rawCodeInt is 400 or 422 || rawType == "invalid_request_error")
            errType = "invalid_request_error";
        else if (rawCodeInt is >= 500)
            errType = "api_error";
        else if (rawType.Length > 0)
            errType = rawType;
        else if (rawCodeStr.Length > 0)
            errType = rawCodeStr;
        else
            errType = "api_error";

        return LLMClientException.ServerStreamError(errType, cleanedMsg);
    }

    /// <summary>
    /// Builds the full <see cref="HttpRequestMessage"/> including OpenRouter ranking headers
    /// (<c>X-Title: Benson</c> and <c>HTTP-Referer</c>) and bearer auth per <see cref="ShouldAttachBearerKey"/>.
    /// </summary>
    public static HttpRequestMessage BuildHttpRequest(
        LLMRequestPayload payload,
        Uri endpointUri,
        bool forceToolChoice = true,
        bool includeReasoningEffort = true,
        bool includeThinkingToggle = true,
        bool isLocal = false,
        bool acceptSse = false)
    {
        HttpContent body = LlmNetworking.CreateSortedJsonContent(BuildRequestNode(
            payload, forceToolChoice, includeReasoningEffort, isLocal, stream: acceptSse, includeThinkingToggle: includeThinkingToggle));
        return CreateRequest(endpointUri, payload.ApiKey, body, acceptSse);
    }

    /// <summary>
    /// Builds the serialized OpenAI-compatible Chat Completions request JSON payload.
    /// </summary>
    public static string BuildRequestJson(
        LLMRequestPayload payload,
        bool forceToolChoice = true,
        bool includeReasoningEffort = true,
        bool isLocal = false,
        bool stream = false,
        bool includeThinkingToggle = true) =>
        LlmNetworking.SerializeSortedJson(BuildRequestNode(
            payload, forceToolChoice, includeReasoningEffort, isLocal, stream, includeThinkingToggle));

    private static JsonObject BuildRequestNode(
        LLMRequestPayload payload,
        bool forceToolChoice,
        bool includeReasoningEffort,
        bool isLocal,
        bool stream,
        bool includeThinkingToggle)
    {
        var apiMessages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = payload.SystemPrompt
            }
        };

        foreach (var msg in payload.Messages)
        {
            if (msg.Role == ConversationRole.Assistant)
            {
                apiMessages.Add(new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = msg.Text
                });
            }
            else if (msg.ResolvedImageBase64() is { Length: > 0 } b64)
            {
                apiMessages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = msg.Text },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = $"data:image/jpeg;base64,{b64}"
                            }
                        }
                    }
                });
            }
            else
            {
                apiMessages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = msg.Text
                });
            }
        }

        JsonNode toolChoice = forceToolChoice
            ? new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = JarvisPrompts.ExecuteBatchToolName }
            }
            : JsonValue.Create("auto")!;

        int maxTokens = payload.ReasoningEffort is ReasoningEffortLevel.High or ReasoningEffortLevel.Max ? 4096 : 2048;

        var root = new JsonObject
        {
            ["model"] = payload.ModelId,
            ["messages"] = apiMessages,
            ["max_tokens"] = maxTokens,
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = JarvisPrompts.ExecuteBatchToolName,
                        ["description"] = JarvisPrompts.ExecuteBatchToolDescription,
                        ["parameters"] = JarvisPrompts.GetExecuteBatchSchemaNode()
                    }
                }
            },
            ["tool_choice"] = toolChoice
        };

        if (includeReasoningEffort && payload.ReasoningEffort.CustomOpenAIValue(isLocal) is { } effort)
            root["reasoning_effort"] = effort;

        if (includeThinkingToggle && payload.ReasoningEffort == ReasoningEffortLevel.Lowest &&
            CoreEnumExtensions.SupportsThinkingToggle(payload.ModelId))
        {
            root["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        }

        if (stream)
            root["stream"] = true;

        return root;
    }

    /// <summary>
    /// Parses a Chat Completions JSON response into a plan and token usage.
    /// Accepts <c>function.arguments</c> encoded either as a JSON string or directly as a JSON object.
    /// </summary>
    public static (ModelPlanResponse Plan, LLMTokenUsage Usage) ParseChatCompletionsResponse(
        string json,
        string modelId,
        bool isLocal = false,
        Uri? endpointUri = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw LLMClientException.InvalidResponse($"Invalid JSON in Chat Completions response: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0 ||
                choices[0].ValueKind != JsonValueKind.Object ||
                !choices[0].TryGetProperty("message", out var message) ||
                message.ValueKind != JsonValueKind.Object)
            {
                throw LLMClientException.InvalidResponse("Missing choices[0].message in Chat Completions response");
            }

            var usage = ParseUsage(root, modelId, isLocal, endpointUri) ?? new LLMTokenUsage();

            if (message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in toolCalls.EnumerateArray())
                {
                    if (tc.ValueKind == JsonValueKind.Object &&
                        tc.TryGetProperty("function", out var fn) &&
                        fn.ValueKind == JsonValueKind.Object &&
                        fn.TryGetProperty("arguments", out var argsEl))
                    {
                        if (argsEl.ValueKind == JsonValueKind.String)
                            return (JarvisPrompts.ParsePlanJson(argsEl.GetString()!), usage);
                        if (argsEl.ValueKind == JsonValueKind.Object)
                            return (JarvisPrompts.ParsePlanJson(argsEl.GetRawText()), usage);
                    }
                }
            }

            string? content = TryGetString(message, "content");
            if (!string.IsNullOrEmpty(content))
                return (JarvisPrompts.ParsePlanFromTextFallback(content), usage);

            throw LLMClientException.InvalidResponse("No tool_calls or content found in Chat Completions response");
        }
    }

    private async Task<(string Body, int Status)> SendRequestAsync(
        LLMRequestPayload payload,
        Uri endpointUri,
        bool forceToolChoice,
        bool includeReasoningEffort,
        bool includeThinkingToggle,
        bool isLocal,
        CancellationToken ct)
    {
        using var req = BuildHttpRequest(
            payload, endpointUri, forceToolChoice, includeReasoningEffort, includeThinkingToggle, isLocal, acceptSse: false);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        LlmRetryContext.Record(resp);
        int status = (int)resp.StatusCode;
        string body = status is >= 200 and < 300
            ? await LlmNetworking.ReadLimitedStringAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false)
            : await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
        return (body, status);
    }

    private static HttpRequestMessage CreateRequest(Uri endpointUri, string apiKey, HttpContent body, bool acceptSse)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = body
        };
        if (ShouldAttachBearerKey(apiKey, endpointUri))
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        req.Headers.TryAddWithoutValidation("X-Title", OpenRouterCatalog.AppTitle);
        req.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterCatalog.AppReferer);
        if (acceptSse)
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        return req;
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

    private static string CapabilityKey(Uri uri, string modelId) =>
        $"{uri.Host.Trim('[', ']').ToLowerInvariant()}|{modelId.ToLowerInvariant()}";

    private static LLMTokenUsage? ParseUsage(JsonElement root, string modelId, bool isLocal, Uri? endpointUri)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return null;

        int totalIn = TryGetInt(u, "prompt_tokens") ?? 0;
        int cachedRead = 0;
        if (u.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            cachedRead = TryGetInt(details, "cached_tokens") ?? 0;

        int uncachedIn = Math.Max(0, totalIn - cachedRead);
        int output = TryGetInt(u, "completion_tokens") ?? 0;
        // OpenRouter reports the real charge; everything else gets the token-based estimate.
        double usd = OpenRouterCatalog.ReportedCostUsd(u, endpointUri)
            ?? JarvisPrompts.EstimateCostUsd(modelId, uncachedIn, cachedRead, 0, output, isLocal);
        return new LLMTokenUsage(uncachedIn, cachedRead, 0, output, usd);
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v) ? v : null;
}
