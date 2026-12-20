using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Networking;

/// <summary>
/// Anthropic Messages API client (<c>POST https://api.anthropic.com/v1/messages</c>, or OpenRouter's native
/// <c>POST https://openrouter.ai/api/v1/messages</c> when <see cref="LLMRequestPayload.CustomBaseUrl"/> is set):
/// - SSE streaming tool-call execution firing <c>onIgnoreKnown</c>, <c>onActionReady</c>, and <c>onSayDelta</c>
/// - Throttled TLS pre-warming on speech onset
/// - Strict alternating user/assistant normalization with <c>[text, image]</c> block ordering and ephemeral prompt caching
/// - Per-message effort markers (<c>mid-conversation-output-config-2026-07-01</c>) preserving cached prefixes
/// - Unified <c>tool_choice: auto</c> / adaptive thinking / thinking-aware <c>max_tokens</c> / 400 fallback ladder
/// - Direct-Anthropic opt-in server-side web search (<c>web_search_20250305</c>) with <c>pause_turn</c> retry
/// - Refusal, <c>ServerStreamError</c>, and <see cref="LlmRetryContext"/> retry-header recording
/// </summary>
public sealed class AnthropicClient : IJarvisLLMClient
{
    private const string AnthropicVersion = "2023-06-01";
    private const int MaxResponseBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Standard Anthropic ephemeral message-breakpoint prompt cache TTL (5 minutes).
    /// </summary>
    public const double MessageCacheTtlSeconds = 300.0;

    /// <summary>
    /// Beta header for mid-conversation per-message <c>output_config.effort</c> markers.
    /// </summary>
    public const string PerMessageEffortBeta = "mid-conversation-output-config-2026-07-01";

    /// <summary>
    /// Direct Anthropic server-side web search tool identifier (never sent to custom/OpenRouter endpoints).
    /// </summary>
    public const string ServerWebSearchToolType = "web_search_20250305";
    public const int ServerWebSearchMaxUses = 3;
    public const double ServerWebSearchUsdPerSearch = 0.01;

    private static readonly Uri DefaultEndpointUri = new("https://api.anthropic.com/v1/messages");

    private static readonly string[] ForcedToolChoiceRejectedFamilies =
    [
        "sonnet-5-5", "sonnet-5.5",
        "opus-5-5", "opus-5.5",
        "fable-5-1", "fable-5.1", "fable-5-2", "fable-5.2",
        "mythos-5-1", "mythos-5.1", "mythos-5-2", "mythos-5.2"
    ];

    private static readonly string[] PerMessageEffortFamilies =
    [
        "haiku-5-5", "haiku-5.5",
        "sonnet-5-5", "sonnet-5.5",
        "opus-5-5", "opus-5.5",
        "fable-5-1", "fable-5.1", "fable-5-2", "fable-5.2",
        "mythos-5-1", "mythos-5.1", "mythos-5-2", "mythos-5.2"
    ];

    private static readonly string[] EffortOrder = ["low", "medium", "high", "xhigh", "max"];

    private static readonly object RuntimeFlagsLock = new();
    private static bool _perMessageEffortDisabled;
    private static bool _serverWebSearchDisabled;
    private static readonly HashSet<string> ForcedToolChoiceRejectedModels = new(StringComparer.OrdinalIgnoreCase);

    public sealed record RequestOptions(
        string? EffortOverride = null,
        bool PerMessageEffort = true,
        bool ForceAutoToolChoice = false,
        bool IncludeServerWebSearch = true);

    private sealed class ServerSearchPausedException : Exception
    {
        public ServerSearchPausedException()
            : base("Anthropic paused the turn during web search before a plan was produced")
        {
        }
    }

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

    public static bool PerMessageEffortDisabled
    {
        get { lock (RuntimeFlagsLock) return _perMessageEffortDisabled; }
        set { lock (RuntimeFlagsLock) _perMessageEffortDisabled = value; }
    }

    public static bool ServerWebSearchDisabled
    {
        get { lock (RuntimeFlagsLock) return _serverWebSearchDisabled; }
        set { lock (RuntimeFlagsLock) _serverWebSearchDisabled = value; }
    }

    public static void ResetRuntimeFlagsForTesting()
    {
        lock (RuntimeFlagsLock)
        {
            _perMessageEffortDisabled = false;
            _serverWebSearchDisabled = false;
            ForcedToolChoiceRejectedModels.Clear();
        }
    }

    /// <summary>
    /// Resolves the Messages API endpoint. Nil/empty targets direct Anthropic; non-empty requires strict HTTPS
    /// (no userinfo, query, or fragment) and appends <c>/messages</c> when missing.
    /// </summary>
    public static Uri? ResolvedEndpointUrl(string? customBaseUrl)
    {
        string trimmed = (customBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            return DefaultEndpointUri;

        string candidate = trimmed.EndsWith("/messages", StringComparison.Ordinal)
            ? trimmed
            : $"{trimmed}/messages";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return null;

        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.IsNullOrWhiteSpace(uri.Host))
            return null;

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;

        int schemeSep = candidate.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep >= 0)
        {
            int authEnd = candidate.IndexOfAny(['/', '?', '#', '\\'], schemeSep + 3);
            string auth = authEnd >= 0 ? candidate[(schemeSep + 3)..authEnd] : candidate[(schemeSep + 3)..];
            if (auth.Contains('@'))
                return null;
        }

        return uri;
    }

    /// <inheritdoc />
    public void PrewarmConnection(string? customBaseUrl = null)
    {
        if (ResolvedEndpointUrl(customBaseUrl) is { } uri)
            LlmNetworking.Prewarm(uri, _streamClient);
    }

    public static bool SupportsPerMessageEffort(string? modelId)
    {
        string m = (modelId ?? string.Empty).Trim().ToLowerInvariant();
        if (m.Length == 0)
            return false;
        foreach (string family in PerMessageEffortFamilies)
        {
            if (m.Contains(family, StringComparison.Ordinal))
                return true;
        }
        return m.EndsWith("opus-5", StringComparison.Ordinal);
    }

    public static bool ModelRejectsForcedToolChoice(string? modelId)
    {
        string m = (modelId ?? string.Empty).Trim().ToLowerInvariant();
        if (m.Length == 0)
            return false;
        foreach (string family in ForcedToolChoiceRejectedFamilies)
        {
            if (m.Contains(family, StringComparison.Ordinal))
                return true;
        }
        lock (RuntimeFlagsLock)
            return ForcedToolChoiceRejectedModels.Contains(m);
    }

    internal static void RememberForcedToolChoiceRejected(string? modelId)
    {
        string m = (modelId ?? string.Empty).Trim().ToLowerInvariant();
        if (m.Length == 0)
            return;
        lock (RuntimeFlagsLock)
            ForcedToolChoiceRejectedModels.Add(m);
    }

    public static int EffortRank(string? effort)
    {
        string low = (effort ?? string.Empty).Trim().ToLowerInvariant();
        for (int i = 0; i < EffortOrder.Length; i++)
        {
            if (EffortOrder[i] == low)
                return i;
        }
        return 0;
    }

    public static bool EffortAllowsThinking(string? effort) =>
        EffortRank(effort) >= EffortRank("medium");

    /// <summary>
    /// Computes thinking-aware <c>max_tokens</c>: when adaptive thinking can run, grants 4096/8192/16384/32000;
    /// forced-tool turns never think and keep 2048/4096.
    /// </summary>
    public static int AnthropicMaxTokens(string? effort, bool thinkingPossible)
    {
        int rank = EffortRank(effort);
        if (!thinkingPossible)
            return rank >= EffortRank("high") ? 4096 : 2048;

        return rank switch
        {
            0 => 4096,
            1 => 8192,
            2 => 16384,
            _ => 32000
        };
    }

    public static bool UsesServerWebSearch(LLMRequestPayload payload, RequestOptions options)
    {
        bool isDirectAnthropic = string.IsNullOrWhiteSpace(payload.CustomBaseUrl);
        return isDirectAnthropic && payload.EnableWebSearch && options.IncludeServerWebSearch && !ServerWebSearchDisabled;
    }

    public static bool BodyRejectsServerWebSearch(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return false;
        string low = body.ToLowerInvariant();
        return low.Contains("web_search", StringComparison.Ordinal) ||
               low.Contains("web search", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <see langword="true"/> when a 400 body indicates forced <c>tool_choice</c> is unsupported
    /// or incompatible with thinking on this model.
    /// </summary>
    public static bool BodyRejectsForcedToolChoice(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return false;
        string low = body.ToLowerInvariant();
        if (!low.Contains("tool_choice", StringComparison.Ordinal) &&
            !low.Contains("forces tool use", StringComparison.Ordinal))
        {
            return false;
        }

        string[] cues =
        [
            "not supported",
            "may not be enabled",
            "forces tool use",
            "cannot be used",
            "incompatible",
            "only auto",
            "unsupported"
        ];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    /// <summary>
    /// Returns <see langword="true"/> only when the 400 body specifically implicates per-message effort
    /// (<c>output_config</c>, <c>mid-conversation</c>, <c>system</c>, or <c>beta</c>).
    /// </summary>
    public static bool BodyRejectsPerMessageEffort(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return false;
        string low = body.ToLowerInvariant();
        return low.Contains("output_config", StringComparison.Ordinal)
            || low.Contains("mid-conversation", StringComparison.Ordinal)
            || low.Contains("system", StringComparison.Ordinal)
            || low.Contains("beta", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <see langword="true"/> when this payload would emit at least one mid-conversation
    /// effort-only <c>system</c> message (<c>idx &gt; 0</c>).
    /// </summary>
    public static bool UsesPerMessageEffort(LLMRequestPayload payload)
    {
        if (PerMessageEffortDisabled || !SupportsPerMessageEffort(payload.ModelId))
            return false;

        var normalized = NormalizeAlternatingMessages(payload.Messages);
        for (int idx = 1; idx < normalized.Count; idx++)
        {
            var msg = normalized[idx];
            if (msg.Role == ConversationRole.User && !string.IsNullOrEmpty(msg.EffortMarker))
                return true;
        }
        return false;
    }

    public static string ResolvedTopLevelEffort(LLMRequestPayload payload, RequestOptions options)
    {
        if (!string.IsNullOrEmpty(options.EffortOverride))
            return options.EffortOverride!;

        bool perMessageAvailable = options.PerMessageEffort &&
                                   !PerMessageEffortDisabled &&
                                   SupportsPerMessageEffort(payload.ModelId);
        if (perMessageAvailable)
        {
            var normalized = NormalizeAlternatingMessages(payload.Messages);
            if (normalized.Count > 0 &&
                normalized[0].Role == ConversationRole.User &&
                !string.IsNullOrEmpty(normalized[0].EffortMarker))
            {
                return normalized[0].EffortMarker!;
            }
            if (!string.IsNullOrEmpty(payload.TopLevelEffortToken))
                return payload.TopLevelEffortToken!;
        }

        return payload.ReasoningEffort.AnthropicValue(payload.ModelId, payload.Tier);
    }

    public static string EffectiveEffort(
        LLMRequestPayload payload,
        RequestOptions options,
        IReadOnlyList<ConversationMessage>? normalizedMessages = null)
    {
        string top = ResolvedTopLevelEffort(payload, options);
        bool emitEffortMessages = options.PerMessageEffort &&
                                  !PerMessageEffortDisabled &&
                                  SupportsPerMessageEffort(payload.ModelId);
        if (!emitEffortMessages)
            return top;

        var normalized = normalizedMessages ?? NormalizeAlternatingMessages(payload.Messages);
        string? inEffect = null;
        foreach (var msg in normalized)
        {
            if (msg.Role == ConversationRole.User && !string.IsNullOrEmpty(msg.EffortMarker))
            {
                inEffect = options.EffortOverride == "high" &&
                           msg.EffortMarker.Equals("max", StringComparison.OrdinalIgnoreCase)
                    ? "high"
                    : msg.EffortMarker;
            }
        }
        return inEffect ?? top;
    }

    /// <summary>
    /// Shared single-source-of-truth decision for whether <c>tool_choice</c> is <c>auto</c>
    /// instead of forced <c>execute_batch</c>, used identically by request building and 400 fallback.
    /// </summary>
    public static bool ResolvedAutoToolChoice(
        LLMRequestPayload payload,
        RequestOptions options,
        string? effortInEffect = null)
    {
        string activeEffort = effortInEffect ?? EffectiveEffort(payload, options);
        return options.ForceAutoToolChoice
            || payload.ToolChoiceAuto == true
            || UsesServerWebSearch(payload, options)
            || ModelRejectsForcedToolChoice(payload.ModelId)
            || EffortAllowsThinking(activeEffort);
    }

    public static string? BetaHeaderValue(JsonObject body)
    {
        if (body["messages"] is not JsonArray messages)
            return null;

        foreach (var node in messages)
        {
            if (node is JsonObject obj &&
                obj["role"] is JsonValue rv && rv.TryGetValue<string>(out var role) &&
                role == "system" &&
                obj["output_config"] is not null)
            {
                return PerMessageEffortBeta;
            }
        }
        return null;
    }

    public static RequestOptions? NextFallback(
        string errorBody,
        LLMRequestPayload payload,
        RequestOptions options,
        HashSet<string> tried)
    {
        bool usedAuto = ResolvedAutoToolChoice(payload, options);
        if (!usedAuto && !tried.Contains("auto") && BodyRejectsForcedToolChoice(errorBody))
        {
            tried.Add("auto");
            RememberForcedToolChoiceRejected(payload.ModelId);
            return options with { ForceAutoToolChoice = true };
        }

        if (UsesServerWebSearch(payload, options) && !tried.Contains("search") && BodyRejectsServerWebSearch(errorBody))
        {
            tried.Add("search");
            return options with { IncludeServerWebSearch = false };
        }

        string top = ResolvedTopLevelEffort(payload, options);
        bool hasMaxMarker = options.PerMessageEffort &&
                            UsesPerMessageEffort(payload) &&
                            payload.Messages.Any(m => m.Role == ConversationRole.User &&
                                                      string.Equals(m.EffortMarker, "max", StringComparison.OrdinalIgnoreCase));
        if ((string.Equals(top, "max", StringComparison.OrdinalIgnoreCase) || hasMaxMarker) && !tried.Contains("max"))
        {
            tried.Add("max");
            return options with { EffortOverride = "high" };
        }

        if (options.PerMessageEffort &&
            UsesPerMessageEffort(payload) &&
            !tried.Contains("perMessage") &&
            BodyRejectsPerMessageEffort(errorBody))
        {
            tried.Add("perMessage");
            return options with { PerMessageEffort = false };
        }

        return null;
    }

    private static void NoteSuccess(RequestOptions options, HashSet<string> tried)
    {
        if (tried.Contains("perMessage") && !options.PerMessageEffort)
            PerMessageEffortDisabled = true;
        if (tried.Contains("search") && !options.IncludeServerWebSearch)
            ServerWebSearchDisabled = true;
    }

    /// <inheritdoc />
    public async Task<LLMResponseResult> ExecutePlanAsync(LLMRequestPayload payload, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(payload.ApiKey))
            throw LLMClientException.MissingApiKey();

        long start = Stopwatch.GetTimestamp();
        var options = new RequestOptions();
        var tried = new HashSet<string>(StringComparer.Ordinal);
        string finalBody;

        while (true)
        {
            var (body, status) = await SendMessagesRequestAsync(payload, options, ct).ConfigureAwait(false);
            if (status is >= 200 and < 300)
            {
                finalBody = body;
                NoteSuccess(options, tried);
                break;
            }

            string scrubbed = LlmNetworking.ScrubErrorBody(body, payload.ApiKey);
            if (status == 400 && NextFallback(scrubbed, payload, options, tried) is { } next)
            {
                options = next;
                continue;
            }

            throw LLMClientException.HttpError(status, scrubbed);
        }

        (ModelPlanResponse Plan, LLMTokenUsage Usage, bool RepliedWithoutTool, int ServerWebSearches) parsed;
        try
        {
            parsed = ParseMessagesResponseDetailed(finalBody, payload.ModelId, ResolvedEndpointUrl(payload.CustomBaseUrl));
        }
        catch (ServerSearchPausedException paused)
        {
            if (!UsesServerWebSearch(payload, options))
                throw LLMClientException.InvalidResponse(paused.Message);

            var withoutSearch = options with { IncludeServerWebSearch = false };
            var (retryBody, retryStatus) = await SendMessagesRequestAsync(payload, withoutSearch, ct).ConfigureAwait(false);
            if (retryStatus is < 200 or >= 300)
                throw LLMClientException.HttpError(retryStatus, LlmNetworking.ScrubErrorBody(retryBody, payload.ApiKey));

            parsed = ParseMessagesResponseDetailed(retryBody, payload.ModelId, ResolvedEndpointUrl(payload.CustomBaseUrl));
        }

        if (parsed.ServerWebSearches > 0)
            payload.OnServerSearchStarted?.Invoke();

        return new LLMResponseResult(
            parsed.Plan,
            LlmNetworking.ElapsedMs(start),
            payload.ModelId,
            parsed.Usage,
            parsed.RepliedWithoutTool,
            parsed.ServerWebSearches);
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
        var options = new RequestOptions();
        var tried = new HashSet<string>(StringComparer.Ordinal);
        Action<bool>? effectiveIgnore = CombineIgnoreCallbacks(onIgnoreKnown, payload.OnIgnoreKnown);

        while (true)
        {
            try
            {
                var result = await StreamMessagesRequestAsync(
                    payload, options, start, onActionReady, onSayDelta, effectiveIgnore, ct).ConfigureAwait(false);
                NoteSuccess(options, tried);
                return result;
            }
            catch (LLMClientException ex) when (ex.Kind == LLMClientErrorKind.HttpError && ex.StatusCode == 400)
            {
                string errText = ex.Detail ?? ex.Message;
                if (NextFallback(errText, payload, options, tried) is { } next)
                {
                    options = next;
                    continue;
                }
                throw;
            }
            catch (ServerSearchPausedException paused)
            {
                if (!UsesServerWebSearch(payload, options) || !tried.Add("paused"))
                    throw LLMClientException.InvalidResponse(paused.Message);
                options = options with { IncludeServerWebSearch = false };
            }
        }
    }

    /// <summary>
    /// Builds the Anthropic Messages API request JSON object node.
    /// </summary>
    public static JsonObject BuildRequestNode(LLMRequestPayload payload, RequestOptions? options = null, bool stream = false)
    {
        var opts = options ?? new RequestOptions();
        var normalized = NormalizeAlternatingMessages(payload.Messages);
        int cacheIdx = normalized.Count >= 1 ? normalized.Count - 1 : -1;
        bool emitEffortMessages = opts.PerMessageEffort &&
                                  !PerMessageEffortDisabled &&
                                  SupportsPerMessageEffort(payload.ModelId);
        string? effortInEffect = null;

        var apiMessages = new JsonArray();
        for (int idx = 0; idx < normalized.Count; idx++)
        {
            var msg = normalized[idx];

            // Emit effort-only system message BEFORE `msg` ONLY when idx > 0; idx == 0 applies to top-level effort.
            if (emitEffortMessages && msg.Role == ConversationRole.User && !string.IsNullOrEmpty(msg.EffortMarker))
            {
                string effectiveMarker = opts.EffortOverride == "high" &&
                                         msg.EffortMarker.Equals("max", StringComparison.OrdinalIgnoreCase)
                    ? "high"
                    : msg.EffortMarker;
                if (idx > 0)
                {
                    apiMessages.Add(new JsonObject
                    {
                        ["role"] = "system",
                        ["content"] = new JsonArray(),
                        ["output_config"] = new JsonObject { ["effort"] = effectiveMarker }
                    });
                }
                effortInEffect = effectiveMarker;
            }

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

        string effort = ResolvedTopLevelEffort(payload, opts);
        bool offerServerSearch = UsesServerWebSearch(payload, opts);
        string activeEffort = effortInEffect ?? effort;
        bool autoToolChoice = ResolvedAutoToolChoice(payload, opts, activeEffort);
        int maxTokens = AnthropicMaxTokens(activeEffort, thinkingPossible: autoToolChoice);

        JsonObject toolChoice = autoToolChoice
            ? new JsonObject
            {
                ["type"] = "auto",
                ["disable_parallel_tool_use"] = true
            }
            : new JsonObject
            {
                ["type"] = "tool",
                ["name"] = JarvisPrompts.ExecuteBatchToolName,
                ["disable_parallel_tool_use"] = true
            };

        var tools = new JsonArray
        {
            new JsonObject
            {
                ["name"] = JarvisPrompts.ExecuteBatchToolName,
                ["description"] = JarvisPrompts.ExecuteBatchToolDescription,
                ["input_schema"] = JarvisPrompts.GetExecuteBatchSchemaNode()
            }
        };
        if (offerServerSearch)
        {
            tools.Add(new JsonObject
            {
                ["type"] = ServerWebSearchToolType,
                ["name"] = "web_search",
                ["max_uses"] = ServerWebSearchMaxUses
            });
        }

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
            ["tools"] = tools,
            ["tool_choice"] = toolChoice,
            ["messages"] = apiMessages
        };

        if (stream)
            root["stream"] = true;

        return root;
    }

    /// <summary>
    /// Builds the serialized Anthropic Messages API request JSON payload.
    /// </summary>
    public static string BuildRequestJson(LLMRequestPayload payload, string? effortOverride = null, bool stream = false) =>
        LlmNetworking.SerializeSortedJson(BuildRequestNode(payload, new RequestOptions(EffortOverride: effortOverride), stream));

    /// <summary>
    /// Builds the serialized Anthropic Messages API request JSON payload using explicit <see cref="RequestOptions"/>.
    /// </summary>
    public static string BuildRequestJsonWithOptions(LLMRequestPayload payload, RequestOptions options, bool stream = false) =>
        LlmNetworking.SerializeSortedJson(BuildRequestNode(payload, options, stream));

    /// <summary>
    /// Builds the complete <see cref="HttpRequestMessage"/> (URI, auth/ranking/beta headers, and JSON body)
    /// for direct Anthropic or OpenRouter native Messages API routing.
    /// </summary>
    public static HttpRequestMessage BuildHttpRequest(
        LLMRequestPayload payload,
        RequestOptions? options = null,
        bool stream = false)
    {
        var bodyNode = BuildRequestNode(payload, options, stream);
        string? beta = BetaHeaderValue(bodyNode);
        HttpContent body = LlmNetworking.CreateSortedJsonContent(bodyNode);
        return CreateRequest(payload.ApiKey, body, payload.CustomBaseUrl, acceptSse: stream, betaHeader: beta);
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
                    imageHeight: takeNewImage ? msg.ImageHeight : last.ImageHeight,
                    effortMarker: msg.EffortMarker ?? last.EffortMarker);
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
        var detailed = ParseMessagesResponseDetailed(json, modelId);
        return (detailed.Plan, detailed.Usage);
    }

    /// <summary>
    /// Parses a non-streaming Anthropic Messages API JSON response including <c>RepliedWithoutTool</c> and
    /// <c>ServerWebSearches</c>, and maps <c>stop_reason == "refusal"</c> to <see cref="LLMClientException.Refusal"/>.
    /// </summary>
    public static (ModelPlanResponse Plan, LLMTokenUsage Usage, bool RepliedWithoutTool, int ServerWebSearches)
        ParseMessagesResponseDetailed(string json, string modelId, Uri? endpointUri = null)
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
            if (root.ValueKind != JsonValueKind.Object)
                throw LLMClientException.InvalidResponse("Missing content blocks in Anthropic response");

            string? stopReason = TryGetString(root, "stop_reason");
            if (stopReason == "refusal")
            {
                JsonElement? stopDetails = root.TryGetProperty("stop_details", out var sd) && sd.ValueKind == JsonValueKind.Object
                    ? sd
                    : null;
                throw LLMClientException.Refusal(RefusalExplanation(stopDetails));
            }

            if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                throw LLMClientException.InvalidResponse("Missing content blocks in Anthropic response");

            int usageSearches = 0;
            if (root.TryGetProperty("usage", out var usageEl) &&
                usageEl.ValueKind == JsonValueKind.Object &&
                usageEl.TryGetProperty("server_tool_use", out var stu) &&
                stu.ValueKind == JsonValueKind.Object)
            {
                usageSearches = TryGetInt(stu, "web_search_requests") ?? 0;
            }

            int serverToolBlocks = 0;
            int searchResultBlocks = 0;
            int lastSearchResultIdx = -1;
            var blocksList = new List<JsonElement>();
            int i = 0;
            foreach (var block in content.EnumerateArray())
            {
                blocksList.Add(block);
                if (block.ValueKind == JsonValueKind.Object)
                {
                    string? blockType = TryGetString(block, "type");
                    if (blockType == "server_tool_use")
                        serverToolBlocks++;
                    else if (blockType == "web_search_tool_result")
                    {
                        searchResultBlocks++;
                        lastSearchResultIdx = i;
                    }
                }
                i++;
            }

            int serverWebSearches = Math.Max(usageSearches, Math.Max(serverToolBlocks, searchResultBlocks));
            var usage = ParseUsage(root, modelId, serverWebSearches, endpointUri) ?? new LLMTokenUsage();

            foreach (var block in blocksList)
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    TryGetString(block, "type") == "tool_use" &&
                    block.TryGetProperty("input", out var inputEl) &&
                    inputEl.ValueKind == JsonValueKind.Object)
                {
                    return (JarvisPrompts.ParsePlanJson(inputEl.GetRawText()), usage, false, serverWebSearches);
                }
            }

            var answerBuilder = new StringBuilder();
            int startIdx = lastSearchResultIdx >= 0 ? lastSearchResultIdx + 1 : 0;
            for (int k = startIdx; k < blocksList.Count; k++)
            {
                var block = blocksList[k];
                if (block.ValueKind == JsonValueKind.Object &&
                    TryGetString(block, "type") == "text" &&
                    TryGetString(block, "text") is { Length: > 0 } txt)
                {
                    answerBuilder.Append(txt);
                }
            }

            if (answerBuilder.Length > 0)
            {
                string answerText = answerBuilder.ToString();
                if (TryParsePlanJsonDirect(answerText) is { } decoded)
                    return (decoded, usage, false, serverWebSearches);
                return (new ModelPlanResponse { Say = answerText, Actions = [], Done = true }, usage, true, serverWebSearches);
            }

            if (stopReason == "pause_turn")
                throw new ServerSearchPausedException();

            if (stopReason == "max_tokens")
                throw LLMClientException.InvalidResponse("Anthropic response truncated at max_tokens");

            throw LLMClientException.InvalidResponse("No tool_use or text block found");
        }
    }

    private async Task<(string Body, int Status)> SendMessagesRequestAsync(
        LLMRequestPayload payload,
        RequestOptions options,
        CancellationToken ct)
    {
        using var req = BuildHttpRequest(payload, options, stream: false);
        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        LlmRetryContext.Record(resp);
        int status = (int)resp.StatusCode;
        string body = status is >= 200 and < 300
            ? await LlmNetworking.ReadLimitedStringAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false)
            : await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 4096, ct).ConfigureAwait(false);
        return (body, status);
    }

    private async Task<LLMResponseResult> StreamMessagesRequestAsync(
        LLMRequestPayload payload,
        RequestOptions options,
        long startTimestamp,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        Action<bool>? onIgnoreKnown,
        CancellationToken ct)
    {
        using var req = BuildHttpRequest(payload, options, stream: true);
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
        var toolJsonBuffer = new StringBuilder(512);
        var textBuffer = new StringBuilder(256);
        var blockTypes = new Dictionary<int, string>();
        int? activeToolBlockIndex = null;
        int serverSearches = 0;
        int serverToolUseBlocks = 0;
        int webSearchResultBlocks = 0;
        bool pausedTurn = false;
        int uncachedIn = 0;
        int cacheRead = 0;
        int cacheWrite = 0;
        int outputTokens = 0;
        bool sawUsage = false;
        double? reportedUsd = null;
        Uri? usageEndpointUri = ResolvedEndpointUrl(payload.CustomBaseUrl);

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
                        if (TryGetInt(ev, "index") is { } startIdx &&
                            ev.TryGetProperty("content_block", out var blockEl) &&
                            blockEl.ValueKind == JsonValueKind.Object &&
                            TryGetString(blockEl, "type") is { } blockType)
                        {
                            blockTypes[startIdx] = blockType;
                            if (blockType == "tool_use" && activeToolBlockIndex is null)
                            {
                                activeToolBlockIndex = startIdx;
                            }
                            else if (blockType == "server_tool_use")
                            {
                                serverToolUseBlocks++;
                                payload.OnServerSearchStarted?.Invoke();
                            }
                            else if (blockType == "web_search_tool_result")
                            {
                                webSearchResultBlocks++;
                                payload.OnServerSearchStarted?.Invoke();
                                textBuffer.Clear();
                            }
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
                                bool isPlanBlock = blockIdx is null || !blockTypes.TryGetValue(blockIdx.Value, out var bt) || bt == "tool_use";
                                if (isPlanBlock && (activeToolBlockIndex is null || blockIdx is null || blockIdx == activeToolBlockIndex))
                                {
                                    if (partial.Length > MaxResponseBytes - toolJsonBuffer.Length)
                                        throw LLMClientException.InvalidResponse("Anthropic streaming response exceeded 2 MB limit.");
                                    toolJsonBuffer.Append(partial);
                                    if (ignoreScanner is not null && ignoreScanner.Feed(partial) is { } ignoreFlag)
                                        onIgnoreKnown!(ignoreFlag);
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
                            // Only a completed message's usage can carry the full charge.
                            reportedUsd = OpenRouterCatalog.ReportedCostUsd(mdUsage, usageEndpointUri);
                            if (TryGetInt(mdUsage, "input_tokens") is { } inTok)
                                uncachedIn = inTok;
                            if (TryGetInt(mdUsage, "cache_read_input_tokens") is { } crTok)
                                cacheRead = crTok;
                            if (TryGetInt(mdUsage, "cache_creation_input_tokens") is { } cwTok)
                                cacheWrite = cwTok;
                            if (TryGetInt(mdUsage, "output_tokens") is { } outTok)
                                outputTokens = outTok;
                            if (mdUsage.TryGetProperty("server_tool_use", out var stuEl) &&
                                stuEl.ValueKind == JsonValueKind.Object &&
                                TryGetInt(stuEl, "web_search_requests") is { } searches)
                            {
                                serverSearches = searches;
                            }
                        }
                        if (ev.TryGetProperty("delta", out var mdDelta) &&
                            mdDelta.ValueKind == JsonValueKind.Object)
                        {
                            string? stopReason = TryGetString(mdDelta, "stop_reason");
                            if (stopReason == "pause_turn")
                                pausedTurn = true;
                            else if (stopReason == "max_tokens")
                                throw LLMClientException.InvalidResponse("Anthropic response truncated at max_tokens");
                            else if (stopReason == "refusal")
                            {
                                JsonElement? details = null;
                                if (mdDelta.TryGetProperty("stop_details", out var dd) && dd.ValueKind == JsonValueKind.Object)
                                    details = dd;
                                else if (ev.TryGetProperty("stop_details", out var ed) && ed.ValueKind == JsonValueKind.Object)
                                    details = ed;
                                throw LLMClientException.Refusal(RefusalExplanation(details));
                            }
                        }
                        break;

                    case "error":
                    {
                        string errType = "api_error";
                        string errMsg = "Anthropic stream error";
                        if (ev.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                        {
                            if (TryGetString(errEl, "type") is { Length: > 0 } t)
                                errType = t;
                            if (TryGetString(errEl, "message") is { Length: > 0 } nested)
                                errMsg = nested;
                        }
                        throw LLMClientException.ServerStreamError(errType, LlmNetworking.ScrubErrorBody(errMsg, payload.ApiKey));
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

        if (pausedTurn && toolJsonBuffer.Length == 0)
            throw new ServerSearchPausedException();

        ModelPlanResponse plan;
        bool repliedWithoutTool = false;
        if (toolJsonBuffer.Length > 0)
        {
            plan = JarvisPrompts.ParsePlanJson(toolJsonBuffer.ToString());
        }
        else if (textBuffer.Length > 0)
        {
            string rawText = textBuffer.ToString();
            if (TryParsePlanJsonDirect(rawText) is { } decoded)
            {
                plan = decoded;
            }
            else
            {
                plan = new ModelPlanResponse { Say = rawText, Actions = [], Done = true };
                repliedWithoutTool = true;
            }
        }
        else
        {
            throw LLMClientException.InvalidResponse("Empty Anthropic streaming response");
        }

        int totalSearches = Math.Max(serverSearches, Math.Max(serverToolUseBlocks, webSearchResultBlocks));
        var usage = sawUsage
            ? new LLMTokenUsage(
                uncachedIn + cacheWrite,
                cacheRead,
                cacheWrite,
                outputTokens,
                reportedUsd ??
                JarvisPrompts.EstimateCostUsd(payload.ModelId, uncachedIn, cacheRead, cacheWrite, outputTokens) +
                totalSearches * ServerWebSearchUsdPerSearch)
            : new LLMTokenUsage();

        return new LLMResponseResult(
            plan,
            LlmNetworking.ElapsedMs(startTimestamp),
            payload.ModelId,
            usage,
            repliedWithoutTool,
            totalSearches);
    }

    private static HttpRequestMessage CreateRequest(
        string apiKey,
        HttpContent body,
        string? customBaseUrl,
        bool acceptSse,
        string? betaHeader)
    {
        var endpointUri = ResolvedEndpointUrl(customBaseUrl)
            ?? throw LLMClientException.InvalidEndpoint(PrivacyRedactor.RedactText(customBaseUrl ?? "(empty)"));

        var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = body
        };

        bool isCustom = !string.IsNullOrWhiteSpace(customBaseUrl);
        if (isCustom)
        {
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            req.Headers.TryAddWithoutValidation("X-Title", OpenRouterCatalog.AppTitle);
            req.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterCatalog.AppReferer);
        }
        else
        {
            req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        }

        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        if (acceptSse)
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        if (!string.IsNullOrEmpty(betaHeader))
            req.Headers.TryAddWithoutValidation("anthropic-beta", betaHeader);

        return req;
    }

    private static string RefusalExplanation(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } d)
            return string.Empty;
        if (TryGetString(d, "explanation") is { Length: > 0 } exp)
            return exp;
        if (TryGetString(d, "category") is { Length: > 0 } cat)
            return $"Category: {cat}.";
        return string.Empty;
    }

    private static ModelPlanResponse? TryParsePlanJsonDirect(string text)
    {
        if (text.IndexOf('{') < 0 || text.LastIndexOf('}') <= text.IndexOf('{'))
            return null;
        try
        {
            return JarvisPrompts.ParsePlanJson(text);
        }
        catch (LLMClientException)
        {
            return null;
        }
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

    private static LLMTokenUsage? ParseUsage(JsonElement root, string modelId, int serverWebSearches, Uri? endpointUri)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return null;

        int uncachedIn = TryGetInt(u, "input_tokens") ?? 0;
        int cacheRead = TryGetInt(u, "cache_read_input_tokens") ?? 0;
        int cacheWrite = TryGetInt(u, "cache_creation_input_tokens") ?? 0;
        int output = TryGetInt(u, "output_tokens") ?? 0;
        int usageSearches = 0;
        if (u.TryGetProperty("server_tool_use", out var stu) && stu.ValueKind == JsonValueKind.Object)
            usageSearches = TryGetInt(stu, "web_search_requests") ?? 0;
        int searches = Math.Max(usageSearches, serverWebSearches);

        // OpenRouter reports the real charge; everything else gets the token-based estimate.
        double usd = OpenRouterCatalog.ReportedCostUsd(u, endpointUri)
            ?? JarvisPrompts.EstimateCostUsd(modelId, uncachedIn, cacheRead, cacheWrite, output) +
               searches * ServerWebSearchUsdPerSearch;
        return new LLMTokenUsage(uncachedIn + cacheWrite, cacheRead, cacheWrite, output, usd);
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v) ? v : null;
}
