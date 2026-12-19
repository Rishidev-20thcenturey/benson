using System.Text.Json.Serialization;

namespace Benson.Core.Models;

public enum ConversationRole
{
    User,
    Assistant
}

public sealed class ConversationMessage
{
    private byte[]? _imageJpeg;

    public ConversationRole Role { get; set; }
    public string Text { get; set; }

    public byte[]? ImageJpeg
    {
        get => _imageJpeg;
        set
        {
            _imageJpeg = value;
            if (value is null) ImageBase64 = null;
        }
    }

    public string? ImageBase64 { get; set; }
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }

    /// <summary>
    /// Anthropic per-message effort marker: when set on a user message, an effort-only <c>system</c> message with this
    /// <c>output_config.effort</c> value is sent right after it on this request and every later one so the level
    /// changes from this turn on while the cached prefix stays byte-identical.
    /// </summary>
    public string? EffortMarker { get; set; }

    public ConversationMessage(
        ConversationRole role,
        string text,
        byte[]? imageJpeg = null,
        string? imageBase64 = null,
        int? imageWidth = null,
        int? imageHeight = null,
        string? effortMarker = null)
    {
        Role = role;
        Text = text;
        _imageJpeg = imageJpeg;
        ImageBase64 = imageBase64 ?? (imageJpeg is not null ? Convert.ToBase64String(imageJpeg) : null);
        ImageWidth = imageWidth;
        ImageHeight = imageHeight;
        EffortMarker = effortMarker;
    }

    public bool HasImage => ImageBase64 is not null || _imageJpeg is not null;

    public void ClearImage()
    {
        _imageJpeg = null;
        ImageBase64 = null;
    }

    public string? ResolvedImageBase64() => ImageBase64 ?? (_imageJpeg is not null ? Convert.ToBase64String(_imageJpeg) : null);

    public ConversationMessage Clone() => new(Role, Text, null, ResolvedImageBase64(), ImageWidth, ImageHeight, EffortMarker);
}

public sealed record PlanAnnotation(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("end_x")] double? EndX = null,
    [property: JsonPropertyName("end_y")] double? EndY = null,
    [property: JsonPropertyName("width")] double? Width = null,
    [property: JsonPropertyName("height")] double? Height = null,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("color")] string? Color = null,
    [property: JsonPropertyName("persist")] bool? Persist = null,
    [property: JsonPropertyName("ax_id")] int? AxId = null,
    [property: JsonPropertyName("target_text")] string? TargetText = null,
    [property: JsonPropertyName("end_target_text")] string? EndTargetText = null);

public sealed record GuideStepSpec(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("width")] double? Width = null,
    [property: JsonPropertyName("height")] double? Height = null);

public sealed record ActionStep
{
    [JsonPropertyName("op")] public string Op { get; init; } = string.Empty;
    [JsonPropertyName("id")] public int? Id { get; init; }
    [JsonPropertyName("x")] public double? X { get; init; }
    [JsonPropertyName("y")] public double? Y { get; init; }
    [JsonPropertyName("end_x")] public double? EndX { get; init; }
    [JsonPropertyName("end_y")] public double? EndY { get; init; }
    [JsonPropertyName("width")] public double? Width { get; init; }
    [JsonPropertyName("height")] public double? Height { get; init; }
    [JsonPropertyName("dx")] public int? Dx { get; init; }
    [JsonPropertyName("dy")] public int? Dy { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("key")] public string? Key { get; init; }
    [JsonPropertyName("keys")] public List<string>? Keys { get; init; }
    [JsonPropertyName("target")] public string? Target { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("query")] public string? Query { get; init; }
    [JsonPropertyName("script")] public string? Script { get; init; }
    [JsonPropertyName("command")] public string? Command { get; init; }
    [JsonPropertyName("ms")] public int? Ms { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("color")] public string? Color { get; init; }
    [JsonPropertyName("persist")] public bool? Persist { get; init; }
    [JsonPropertyName("ax_id")] public int? AxId { get; init; }
    [JsonPropertyName("target_text")] public string? TargetText { get; init; }
    [JsonPropertyName("end_target_text")] public string? EndTargetText { get; init; }
    [JsonPropertyName("role")] public string? Role { get; init; }
    [JsonPropertyName("near")] public string? Near { get; init; }
    [JsonPropertyName("expect")] public string? Expect { get; init; }
    [JsonPropertyName("timeout_ms")] public int? TimeoutMs { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("delay_s")] public int? DelaySeconds { get; init; }
    [JsonPropertyName("at")] public string? At { get; init; }
    [JsonPropertyName("seconds")] public int? Seconds { get; init; }
    [JsonPropertyName("aspect_ratio")] public string? AspectRatio { get; init; }
    [JsonPropertyName("steps")] public List<GuideStepSpec>? Steps { get; init; }
    [JsonPropertyName("condition")] public string? Condition { get; init; }
    [JsonPropertyName("then_command")] public string? ThenCommand { get; init; }

    public ActionStep Retargeted(string newOp, double? newX, double? newY) =>
        this with { Op = newOp, X = newX, Y = newY };
}

public sealed record ModelPlanResponse
{
    [JsonPropertyName("say")] public string? Say { get; init; }
    [JsonPropertyName("ignore")] public bool Ignore { get; init; }
    [JsonPropertyName("sleep_listening")] public bool SleepListening { get; init; }
    [JsonPropertyName("done")] public bool Done { get; init; }
    [JsonPropertyName("need_screenshot")] public bool NeedScreenshot { get; init; }
    [JsonPropertyName("escalate_deep")] public bool EscalateDeep { get; init; }
    [JsonPropertyName("progress")] public string? Progress { get; init; }
    [JsonPropertyName("expect")] public string? Expect { get; init; }
    [JsonPropertyName("annotate")] public List<PlanAnnotation>? Annotate { get; init; }
    [JsonPropertyName("actions")] public List<ActionStep> Actions { get; init; } = [];
}

public sealed record LLMTokenUsage(
    int InputTokens = 0,
    int CachedReadTokens = 0,
    int CacheWriteTokens = 0,
    int OutputTokens = 0,
    double EstimatedUsd = 0);

public sealed record LLMRequestPayload(
    string SystemPrompt,
    IReadOnlyList<ConversationMessage> Messages,
    string ModelId,
    string ApiKey,
    ModelTier Tier,
    ReasoningEffortLevel ReasoningEffort,
    string? CustomBaseUrl = null,
    bool IsLocalEndpoint = false,
    bool EnableWebSearch = false,
    bool? ToolChoiceAuto = null,
    string? TopLevelEffortToken = null,
    Action? OnServerSearchStarted = null,
    Action<bool>? OnIgnoreKnown = null);

public sealed record LLMResponseResult(
    ModelPlanResponse Plan,
    int LatencyMs,
    string ModelUsed,
    LLMTokenUsage Usage,
    bool RepliedWithoutTool = false,
    int ServerWebSearches = 0);

public enum LLMClientErrorKind
{
    MissingApiKey,
    InvalidEndpoint,
    InvalidResponse,
    HttpError,
    ServerStreamError,
    Refusal
}

public sealed class LLMClientException : Exception
{
    public LLMClientErrorKind Kind { get; }
    public int? StatusCode { get; }
    public string? Detail { get; }
    public string? ErrorType { get; }

    public LLMClientException(
        LLMClientErrorKind kind,
        string message,
        int? statusCode = null,
        string? detail = null,
        string? errorType = null)
        : base(message)
    {
        Kind = kind;
        StatusCode = statusCode;
        Detail = detail;
        ErrorType = errorType;
    }

    public static LLMClientException MissingApiKey() => new(LLMClientErrorKind.MissingApiKey, "Missing API key.");
    public static LLMClientException InvalidEndpoint(string detail) => new(LLMClientErrorKind.InvalidEndpoint, $"Invalid endpoint: {detail}", detail: detail);
    public static LLMClientException InvalidResponse(string detail) => new(LLMClientErrorKind.InvalidResponse, $"Invalid response: {detail}", detail: detail);
    public static LLMClientException HttpError(int status, string body) => new(LLMClientErrorKind.HttpError, $"HTTP {status}: {body}", status, body);

    public static LLMClientException ServerStreamError(string errorType, string message)
    {
        string type = string.IsNullOrWhiteSpace(errorType) ? "api_error" : errorType.Trim();
        string msg = message ?? string.Empty;
        string truncated = msg.Length > 240 ? msg[..240] : msg;
        return new(LLMClientErrorKind.ServerStreamError, $"API stream error ({type}): {truncated}", detail: msg, errorType: type);
    }

    public static LLMClientException Refusal(string? explanation = null)
    {
        string exp = (explanation ?? string.Empty).Trim();
        string truncated = exp.Length > 240 ? exp[..240] : exp;
        string msg = exp.Length == 0
            ? "The model declined this request."
            : $"The model declined this request: {truncated}";
        return new(LLMClientErrorKind.Refusal, msg, detail: exp);
    }
}

public interface IJarvisLLMClient
{
    void PrewarmConnection(string? customBaseUrl = null);
    Task<LLMResponseResult> ExecutePlanAsync(LLMRequestPayload payload, CancellationToken ct = default);
    Task<LLMResponseResult> ExecutePlanStreamingAsync(LLMRequestPayload payload, Action<ActionStep> onActionReady, CancellationToken ct = default);
    Task<LLMResponseResult> ExecutePlanStreamingAsync(LLMRequestPayload payload, Action<ActionStep> onActionReady, Action<string>? onSayDelta, CancellationToken ct = default) =>
        ExecutePlanStreamingAsync(payload, onActionReady, ct);
    Task<LLMResponseResult> ExecutePlanStreamingAsync(
        LLMRequestPayload payload,
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        Action<bool>? onIgnoreKnown,
        CancellationToken ct = default) =>
        ExecutePlanStreamingAsync(payload, onActionReady, onSayDelta, ct);
}
