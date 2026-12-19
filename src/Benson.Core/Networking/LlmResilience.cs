using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Networking;

/// <summary>
/// Incremental JSON scanner that reports a streamed plan's top-level <c>"ignore"</c> boolean
/// the moment it finishes streaming in, allowing open-mic first turns to release held actions early.
/// </summary>
public sealed class StreamingIgnoreFlagScanner
{
    private enum Phase
    {
        ScanningRoot,
        ReadingKey,
        AwaitingColon,
        AwaitingLiteral,
        ReadingLiteral,
        Finished
    }

    private Phase _phase = Phase.ScanningRoot;
    private int _braceDepth;
    private int _bracketDepth;
    private bool _expectingKey;
    private bool _inString;
    private bool _escaped;
    private readonly StringBuilder _currentKey = new(8);
    private readonly StringBuilder _literal = new(8);

    /// <summary>
    /// The top-level <c>ignore</c> boolean once known; <see langword="null"/> while unseen or non-boolean.
    /// </summary>
    public bool? Value { get; private set; }

    public void Reset()
    {
        _phase = Phase.ScanningRoot;
        _braceDepth = 0;
        _bracketDepth = 0;
        _expectingKey = false;
        _inString = false;
        _escaped = false;
        _currentKey.Clear();
        _literal.Clear();
        Value = null;
    }

    /// <summary>
    /// Feeds one streamed JSON fragment. Returns the flag the first time it becomes known, otherwise <see langword="null"/>.
    /// </summary>
    public bool? Feed(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk) || _phase == Phase.Finished)
            return null;

        for (int i = 0; i < chunk.Length; i++)
        {
            char ch = chunk[i];
            switch (_phase)
            {
                case Phase.Finished:
                    return null;

                case Phase.ScanningRoot:
                    if (_inString)
                    {
                        if (_escaped)
                            _escaped = false;
                        else if (ch == '\\')
                            _escaped = true;
                        else if (ch == '"')
                            _inString = false;
                        continue;
                    }

                    if (ch == '{')
                    {
                        _braceDepth++;
                        if (_braceDepth == 1)
                            _expectingKey = true;
                    }
                    else if (ch == '}')
                    {
                        if (_braceDepth > 0)
                            _braceDepth--;
                        if (_braceDepth == 0)
                        {
                            _phase = Phase.Finished;
                            return null;
                        }
                    }
                    else if (ch == '[')
                    {
                        _bracketDepth++;
                    }
                    else if (ch == ']')
                    {
                        if (_bracketDepth > 0)
                            _bracketDepth--;
                    }
                    else if (ch == ':' && _braceDepth == 1 && _bracketDepth == 0)
                    {
                        _expectingKey = false;
                    }
                    else if (ch == ',' && _braceDepth == 1 && _bracketDepth == 0)
                    {
                        _expectingKey = true;
                    }
                    else if (ch == '"')
                    {
                        if (_braceDepth == 1 && _bracketDepth == 0 && _expectingKey)
                        {
                            _currentKey.Clear();
                            _escaped = false;
                            _phase = Phase.ReadingKey;
                        }
                        else
                        {
                            _inString = true;
                            _escaped = false;
                        }
                    }
                    break;

                case Phase.ReadingKey:
                    if (_escaped)
                    {
                        if (_currentKey.Length <= 8)
                            _currentKey.Append(ch);
                        _escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        _escaped = true;
                    }
                    else if (ch == '"')
                    {
                        _phase = _currentKey.Length == 6 && _currentKey.ToString() == "ignore"
                            ? Phase.AwaitingColon
                            : Phase.ScanningRoot;
                    }
                    else if (_currentKey.Length <= 8)
                    {
                        _currentKey.Append(ch);
                    }
                    break;

                case Phase.AwaitingColon:
                    if (ch is ' ' or '\t' or '\n' or '\r')
                        continue;
                    if (ch == ':')
                    {
                        _expectingKey = false;
                        _literal.Clear();
                        _phase = Phase.AwaitingLiteral;
                    }
                    else
                    {
                        _phase = Phase.Finished;
                        return null;
                    }
                    break;

                case Phase.AwaitingLiteral:
                    if (ch is ' ' or '\t' or '\n' or '\r')
                        continue;
                    if (ch is 't' or 'f')
                    {
                        _literal.Append(ch);
                        _phase = Phase.ReadingLiteral;
                    }
                    else
                    {
                        _phase = Phase.Finished;
                        return null;
                    }
                    break;

                case Phase.ReadingLiteral:
                    _literal.Append(ch);
                    string lit = _literal.ToString();
                    if (lit == "true" || lit == "false")
                    {
                        Value = lit == "true";
                        _phase = Phase.Finished;
                        return Value;
                    }
                    if (!"true".StartsWith(lit, StringComparison.Ordinal) &&
                        !"false".StartsWith(lit, StringComparison.Ordinal))
                    {
                        _phase = Phase.Finished;
                        return null;
                    }
                    break;
            }
        }

        return null;
    }
}

/// <summary>
/// Retry hints returned by a provider in HTTP response headers (<c>retry-after</c>, <c>retry-after-ms</c>, <c>x-should-retry</c>).
/// </summary>
public sealed record LlmRetryHint(double? RetryAfterSeconds = null, bool? ShouldRetry = null)
{
    public bool IsEmpty => RetryAfterSeconds is null && ShouldRetry is null;

    public static LlmRetryHint FromHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers is null || headers.Count == 0)
            return new LlmRetryHint();

        double? retryAfter = null;
        bool? should = null;
        foreach (var (rawKey, rawValue) in headers)
        {
            ApplyHeader(rawKey, rawValue, ref retryAfter, ref should);
        }
        return new LlmRetryHint(retryAfter, should);
    }

    public static LlmRetryHint FromHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        if (headers is null)
            return new LlmRetryHint();

        double? retryAfter = null;
        bool? should = null;
        foreach (var (rawKey, values) in headers)
        {
            string? first = values?.FirstOrDefault();
            if (first is not null)
                ApplyHeader(rawKey, first, ref retryAfter, ref should);
        }
        return new LlmRetryHint(retryAfter, should);
    }

    public static LlmRetryHint FromResponse(HttpResponseMessage? response)
    {
        if (response is null)
            return new LlmRetryHint();

        double? retryAfter = null;
        bool? should = null;
        foreach (var (key, values) in response.Headers)
        {
            string? first = values.FirstOrDefault();
            if (first is not null)
                ApplyHeader(key, first, ref retryAfter, ref should);
        }
        if (response.Content is not null)
        {
            foreach (var (key, values) in response.Content.Headers)
            {
                string? first = values.FirstOrDefault();
                if (first is not null)
                    ApplyHeader(key, first, ref retryAfter, ref should);
            }
        }
        return new LlmRetryHint(retryAfter, should);
    }

    private static void ApplyHeader(string? rawKey, string? rawValue, ref double? retryAfter, ref bool? should)
    {
        if (string.IsNullOrWhiteSpace(rawKey) || rawValue is null)
            return;
        string key = rawKey.Trim().ToLowerInvariant();
        switch (key)
        {
            case "retry-after":
                retryAfter = LlmRetryPolicy.ParseRetryAfter(rawValue);
                break;
            case "retry-after-ms":
                if (double.TryParse(rawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) &&
                    double.IsFinite(ms) && ms >= 0)
                {
                    retryAfter = ms / 1000.0;
                }
                break;
            case "x-should-retry":
                string low = rawValue.Trim().ToLowerInvariant();
                if (low == "true") should = true;
                else if (low == "false") should = false;
                break;
        }
    }
}

/// <summary>
/// Thread-safe holder carrying the latest HTTP retry hint from the transport layer back to the retry loop.
/// </summary>
public sealed class LlmRetryHintBox
{
    private LlmRetryHint? _hint;

    public void Store(LlmRetryHint? hint) => Volatile.Write(ref _hint, hint);

    public LlmRetryHint? Hint => Volatile.Read(ref _hint);
}

/// <summary>
/// Ambient async-local retry context allowing HTTP clients to record <c>Retry-After</c> and <c>x-should-retry</c>
/// headers without changing client method signatures.
/// </summary>
public static class LlmRetryContext
{
    private static readonly AsyncLocal<LlmRetryHintBox?> CurrentBox = new();

    public static LlmRetryHintBox? HintBox => CurrentBox.Value;

    public static async Task<T> WithHintBoxAsync<T>(LlmRetryHintBox box, Func<Task<T>> action)
    {
        var previous = CurrentBox.Value;
        CurrentBox.Value = box;
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            CurrentBox.Value = previous;
        }
    }

    public static void Record(HttpResponseMessage? response)
    {
        var box = CurrentBox.Value;
        if (box is null || response is null)
            return;
        var hint = LlmRetryHint.FromResponse(response);
        box.Store(hint.IsEmpty ? null : hint);
    }
}

public readonly record struct LlmRetryDecision(bool ShouldRetry, double DelaySeconds)
{
    public static LlmRetryDecision Retry(double afterSeconds) => new(true, afterSeconds);
    public static LlmRetryDecision Fail => new(false, 0);
}

/// <summary>
/// Retries transient provider failures (HTTP 408/409/429/5xx including 529, transient stream errors,
/// timeouts, and dropped connections) up to twice with exponential backoff + jitter while honoring
/// <c>Retry-After</c> and <c>x-should-retry</c>, and strictly halting retries once any output or
/// open-mic <c>onIgnoreKnown</c> gate signal has been emitted.
/// </summary>
public static class LlmRetryPolicy
{
    public const int MaxRetries = 2;
    public const double MaxHonoredRetryAfterSeconds = 10.0;
    public const double BaseBackoffSeconds = 0.5;
    public const double MaxBackoffSeconds = 8.0;

    public delegate Task Sleeper(double seconds, CancellationToken ct);

    public static readonly Sleeper DefaultSleeper = static (seconds, ct) =>
        Task.Delay(TimeSpan.FromSeconds(Math.Max(0, seconds)), ct);

    private static readonly string[] HttpDateFormats =
    [
        "R",
        "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
        "ddd, dd MMM yyyy HH:mm:ss zzz"
    ];

    /// <summary>
    /// Parses a <c>Retry-After</c> value in delta seconds (e.g. <c>"3"</c>, <c>"1.5"</c>) or HTTP-date format.
    /// </summary>
    public static double? ParseRetryAfter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double secs))
            return double.IsFinite(secs) && secs >= 0 ? secs : null;

        if (DateTimeOffset.TryParseExact(
                trimmed,
                HttpDateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var date))
        {
            return Math.Max(0, (date - DateTimeOffset.UtcNow).TotalSeconds);
        }

        return null;
    }

    public static bool IsRetryableStatus(int status) =>
        status is 408 or 409 or 429 || status >= 500;

    /// <summary>
    /// Returns <see langword="true"/> for billing or spend-limit errors that will not clear on immediate retry.
    /// </summary>
    public static bool BodySaysDoNotRetry(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return false;
        string low = body.ToLowerInvariant();
        return low.Contains("enforced_spend_limit_reached", StringComparison.Ordinal)
            || low.Contains("insufficient_quota", StringComparison.Ordinal)
            || low.Contains("billing_not_active", StringComparison.Ordinal)
            || low.Contains("billing_error", StringComparison.Ordinal);
    }

    public static bool IsTransient(Exception error, LlmRetryHint? hint = null)
    {
        if (error is OperationCanceledException oce)
            return oce.InnerException is TimeoutException;

        if (error is TimeoutException)
            return true;

        if (error is LLMClientException llm)
        {
            switch (llm.Kind)
            {
                case LLMClientErrorKind.HttpError:
                    if (BodySaysDoNotRetry(llm.Detail))
                        return false;
                    if (hint?.ShouldRetry is { } should)
                        return should;
                    return IsRetryableStatus(llm.StatusCode ?? 0);

                case LLMClientErrorKind.ServerStreamError:
                    if (BodySaysDoNotRetry(llm.Detail))
                        return false;
                    string errType = (llm.ErrorType ?? string.Empty).Trim().ToLowerInvariant();
                    return errType is "overloaded_error"
                        or "api_error"
                        or "server_error"
                        or "timeout_error"
                        or "rate_limit_error"
                        or "rate_limit_exceeded";

                case LLMClientErrorKind.MissingApiKey:
                case LLMClientErrorKind.InvalidEndpoint:
                case LLMClientErrorKind.InvalidResponse:
                case LLMClientErrorKind.Refusal:
                default:
                    return false;
            }
        }

        if (error is HttpRequestException hre)
        {
            if (hre.StatusCode is { } sc)
                return IsRetryableStatus((int)sc);
            return true;
        }

        if (error is SocketException or IOException)
            return true;

        return false;
    }

    /// <summary>
    /// Computes the retry decision for a failed attempt (<paramref name="attempt"/> = 0 on first failure,
    /// <paramref name="jitter"/> in <c>[0, 1]</c>).
    /// </summary>
    public static LlmRetryDecision Decide(
        Exception error,
        int attempt,
        LlmRetryHint? hint,
        bool emittedOutput,
        double jitter = 0.5)
    {
        if (emittedOutput || attempt >= MaxRetries || !IsTransient(error, hint))
            return LlmRetryDecision.Fail;

        if (hint?.RetryAfterSeconds is { } retryAfter)
        {
            if (retryAfter > MaxHonoredRetryAfterSeconds)
                return LlmRetryDecision.Fail;
            return LlmRetryDecision.Retry(Math.Max(0.05, retryAfter));
        }

        double exp = Math.Min(MaxBackoffSeconds, BaseBackoffSeconds * Math.Pow(2.0, attempt));
        double clampedJitter = Math.Clamp(jitter, 0.0, 1.0);
        return LlmRetryDecision.Retry(exp * (0.75 + 0.5 * clampedJitter));
    }

    public static Task<LLMResponseResult> RunStreamingAsync(
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        Func<Action<ActionStep>, Action<string>?, Task<LLMResponseResult>> attempt,
        Sleeper? sleeper = null,
        Action<int, double, Exception>? onRetry = null,
        CancellationToken ct = default)
    {
        return RunStreamingAsync(
            onActionReady,
            onSayDelta,
            onIgnoreKnown: null,
            (onA, onS, _) => attempt(onA, onS),
            sleeper,
            onRetry,
            ct);
    }

    /// <summary>
    /// Runs a streaming attempt with retries and a single-attempt-after-emit barrier.
    /// Once <paramref name="onActionReady"/>, <paramref name="onSayDelta"/>, or <paramref name="onIgnoreKnown"/>
    /// fires, caller state / open-mic gates have transitioned and the request is never repeated.
    /// </summary>
    public static async Task<LLMResponseResult> RunStreamingAsync(
        Action<ActionStep> onActionReady,
        Action<string>? onSayDelta,
        Action<bool>? onIgnoreKnown,
        Func<Action<ActionStep>, Action<string>?, Action<bool>?, Task<LLMResponseResult>> attempt,
        Sleeper? sleeper = null,
        Action<int, double, Exception>? onRetry = null,
        CancellationToken ct = default)
    {
        var effectiveSleeper = sleeper ?? DefaultSleeper;
        int emitted = 0;
        int retries = 0;

        Action<ActionStep> trackedAction = step =>
        {
            Interlocked.Exchange(ref emitted, 1);
            onActionReady(step);
        };

        Action<string>? trackedSay = onSayDelta is null
            ? null
            : delta =>
            {
                Interlocked.Exchange(ref emitted, 1);
                onSayDelta(delta);
            };

        Action<bool>? trackedIgnore = onIgnoreKnown is null
            ? null
            : flag =>
            {
                Interlocked.Exchange(ref emitted, 1);
                onIgnoreKnown(flag);
            };

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var box = new LlmRetryHintBox();
            try
            {
                return await LlmRetryContext.WithHintBoxAsync(
                    box,
                    () => attempt(trackedAction, trackedSay, trackedIgnore)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                    throw;

                var decision = Decide(
                    ex,
                    retries,
                    box.Hint,
                    emittedOutput: Volatile.Read(ref emitted) != 0,
                    jitter: Random.Shared.NextDouble());

                if (!decision.ShouldRetry)
                    throw;

                retries++;
                onRetry?.Invoke(retries, decision.DelaySeconds, ex);
                await effectiveSleeper(decision.DelaySeconds, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs a non-streaming request with transient retries.
    /// </summary>
    public static async Task<LLMResponseResult> RunAsync(
        Func<Task<LLMResponseResult>> attempt,
        Sleeper? sleeper = null,
        Action<int, double, Exception>? onRetry = null,
        CancellationToken ct = default)
    {
        var effectiveSleeper = sleeper ?? DefaultSleeper;
        int retries = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var box = new LlmRetryHintBox();
            try
            {
                return await LlmRetryContext.WithHintBoxAsync(box, attempt).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                    throw;

                var decision = Decide(
                    ex,
                    retries,
                    box.Hint,
                    emittedOutput: false,
                    jitter: Random.Shared.NextDouble());

                if (!decision.ShouldRetry)
                    throw;

                retries++;
                onRetry?.Invoke(retries, decision.DelaySeconds, ex);
                await effectiveSleeper(decision.DelaySeconds, ct).ConfigureAwait(false);
            }
        }
    }
}

public enum LlmErrorKind
{
    MissingKey,
    InvalidKey,
    Billing,
    Permission,
    ModelNotFound,
    RateLimited,
    Overloaded,
    ServerError,
    Timeout,
    Offline,
    Network,
    RequestTooLarge,
    BadRequest,
    Refusal,
    Truncated,
    InvalidOutput,
    InvalidEndpoint,
    Unknown
}

public enum LlmErrorAction
{
    OpenSettings,
    Retry,
    NewSession
}

public sealed record LlmErrorPresentation(
    LlmErrorKind Kind,
    string Message,
    string? ActionLabel = null,
    LlmErrorAction? Action = null);

public static class LlmErrorClassifier
{
    /// <summary>
    /// Extracts <c>error.type</c>, <c>error.message</c>, and <c>error.details.error_code</c> / <c>error.code</c>
    /// from a provider JSON error body.
    /// </summary>
    public static (string? Type, string? Message, string? Code) ParseErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (null, null, null);

        int start = body.IndexOf('{');
        if (start < 0)
            return (null, null, null);

        try
        {
            using var doc = JsonDocument.Parse(body[start..]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, null, null);

            var err = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            string? type = TryGetString(err, "type");
            string? message = TryGetString(err, "message");
            string? code = null;
            if (err.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                code = TryGetString(details, "error_code");
            code ??= TryGetString(err, "code");

            return (type, message, code);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    public static LlmErrorKind KindOf(Exception error)
    {
        if (error is LLMClientException llm)
        {
            switch (llm.Kind)
            {
                case LLMClientErrorKind.MissingApiKey:
                    return LlmErrorKind.MissingKey;
                case LLMClientErrorKind.InvalidEndpoint:
                    return LlmErrorKind.InvalidEndpoint;
                case LLMClientErrorKind.Refusal:
                    return LlmErrorKind.Refusal;
                case LLMClientErrorKind.InvalidResponse:
                {
                    string det = (llm.Detail ?? llm.Message).ToLowerInvariant();
                    return det.Contains("max_tokens", StringComparison.Ordinal) ||
                           det.Contains("incomplete", StringComparison.Ordinal)
                        ? LlmErrorKind.Truncated
                        : LlmErrorKind.InvalidOutput;
                }
                case LLMClientErrorKind.ServerStreamError:
                {
                    string msg = llm.Detail ?? llm.Message;
                    if (LlmRetryPolicy.BodySaysDoNotRetry(msg))
                        return LlmErrorKind.Billing;
                    return (llm.ErrorType ?? string.Empty).Trim().ToLowerInvariant() switch
                    {
                        "overloaded_error" => LlmErrorKind.Overloaded,
                        "rate_limit_error" or "rate_limit_exceeded" => LlmErrorKind.RateLimited,
                        "timeout_error" => LlmErrorKind.Timeout,
                        "authentication_error" or "invalid_api_key" => LlmErrorKind.InvalidKey,
                        "billing_error" or "insufficient_quota" => LlmErrorKind.Billing,
                        "permission_error" => LlmErrorKind.Permission,
                        "invalid_request_error" => LlmErrorKind.BadRequest,
                        _ => LlmErrorKind.ServerError
                    };
                }
                case LLMClientErrorKind.HttpError:
                {
                    int status = llm.StatusCode ?? 0;
                    string body = llm.Detail ?? string.Empty;
                    var parsed = ParseErrorBody(body);
                    string low = body.ToLowerInvariant();

                    if (LlmRetryPolicy.BodySaysDoNotRetry(body) || status == 402)
                        return LlmErrorKind.Billing;

                    return status switch
                    {
                        401 => LlmErrorKind.InvalidKey,
                        403 => LlmErrorKind.Permission,
                        404 => LlmErrorKind.ModelNotFound,
                        408 or 504 => LlmErrorKind.Timeout,
                        413 => LlmErrorKind.RequestTooLarge,
                        429 => LlmErrorKind.RateLimited,
                        529 => LlmErrorKind.Overloaded,
                        400 or 422 => ClassifyBadRequest(parsed.Type, low),
                        _ => parsed.Type == "overloaded_error" || status == 503
                            ? LlmErrorKind.Overloaded
                            : parsed.Type == "timeout_error"
                                ? LlmErrorKind.Timeout
                                : status >= 500
                                    ? LlmErrorKind.ServerError
                                    : LlmErrorKind.Unknown
                    };
                }
            }
        }

        if (error is TimeoutException || (error is OperationCanceledException oce && oce.InnerException is TimeoutException))
            return LlmErrorKind.Timeout;

        if (error is HttpRequestException hre)
        {
            if (hre.InnerException is SocketException se)
                return ClassifySocketError(se.SocketErrorCode);
            string msgLow = (hre.Message ?? string.Empty).ToLowerInvariant();
            if (msgLow.Contains("offline", StringComparison.Ordinal) ||
                msgLow.Contains("not connected", StringComparison.Ordinal) ||
                msgLow.Contains("network is unreachable", StringComparison.Ordinal))
            {
                return LlmErrorKind.Offline;
            }
            return LlmErrorKind.Network;
        }

        if (error is SocketException sockEx)
            return ClassifySocketError(sockEx.SocketErrorCode);

        if (error is JsonException)
            return LlmErrorKind.InvalidOutput;

        if (error is IOException)
            return LlmErrorKind.Network;

        return LlmErrorKind.Unknown;
    }

    public static LlmErrorPresentation Present(
        Exception error,
        string? provider,
        bool actionsAlreadyRan = false)
    {
        var kind = KindOf(error);
        string name = string.IsNullOrWhiteSpace(provider) ? "The model provider" : provider.Trim();
        string retryLabel = actionsAlreadyRan ? "Continue" : "Retry";

        switch (kind)
        {
            case LlmErrorKind.MissingKey:
                return new LlmErrorPresentation(
                    kind,
                    "No API key saved. Add one in Benson's settings.",
                    "Add Key",
                    LlmErrorAction.OpenSettings);

            case LlmErrorKind.InvalidKey:
                return new LlmErrorPresentation(
                    kind,
                    $"{name} rejected your API key. Check or replace it in Settings.",
                    "Open Settings",
                    LlmErrorAction.OpenSettings);

            case LlmErrorKind.Billing:
                return new LlmErrorPresentation(
                    kind,
                    $"Your {name} account is out of credit or has hit its spend limit. Check billing with {name}, then try again.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.Permission:
                return new LlmErrorPresentation(
                    kind,
                    $"Your {name} key is not allowed to use this model. Check the key's permissions, or pick another provider in Settings.",
                    "Open Settings",
                    LlmErrorAction.OpenSettings);

            case LlmErrorKind.ModelNotFound:
                return new LlmErrorPresentation(
                    kind,
                    $"{name} does not recognize the selected model. Check the model name in Settings.",
                    "Open Settings",
                    LlmErrorAction.OpenSettings);

            case LlmErrorKind.RateLimited:
                return new LlmErrorPresentation(
                    kind,
                    $"{name} is rate limiting your key. Benson already retried, so wait a few seconds and try again.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.Overloaded:
                return new LlmErrorPresentation(
                    kind,
                    $"{name} is overloaded right now. Benson already retried, so try again in a moment.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.ServerError:
                return new LlmErrorPresentation(
                    kind,
                    $"{name} had a server error. Benson already retried, so try again in a moment.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.Timeout:
                return new LlmErrorPresentation(
                    kind,
                    $"{name} took too long to answer. Try again.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.Offline:
                return new LlmErrorPresentation(
                    kind,
                    "You appear to be offline. Check your connection and try again.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.Network:
                return new LlmErrorPresentation(
                    kind,
                    $"Benson could not reach {name}. Check your connection and try again.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.RequestTooLarge:
                return new LlmErrorPresentation(
                    kind,
                    $"This session got too large for {name}. Start a new session and try again.",
                    "New Session",
                    LlmErrorAction.NewSession);

            case LlmErrorKind.BadRequest:
            {
                string detail = string.Empty;
                if (error is LLMClientException llmEx)
                {
                    if (llmEx.Kind == LLMClientErrorKind.HttpError)
                    {
                        var parsedMsg = ParseErrorBody(llmEx.Detail).Message;
                        if (!string.IsNullOrEmpty(parsedMsg))
                            detail = $" ({Truncate(parsedMsg, 140)})";
                    }
                    else if (llmEx.Kind == LLMClientErrorKind.ServerStreamError && !string.IsNullOrEmpty(llmEx.Detail))
                    {
                        detail = $" ({Truncate(llmEx.Detail, 140)})";
                    }
                }
                return new LlmErrorPresentation(
                    kind,
                    $"{name} rejected the request{detail}. Start a new session if it keeps happening.",
                    "New Session",
                    LlmErrorAction.NewSession);
            }

            case LlmErrorKind.Refusal:
            {
                string explanation = string.Empty;
                if (error is LLMClientException { Kind: LLMClientErrorKind.Refusal, Detail: { Length: > 0 } text })
                    explanation = " " + Truncate(text, 160);
                return new LlmErrorPresentation(
                    kind,
                    $"{name} declined this request.{explanation} Rephrase it, or start a new session if the screen content caused it.");
            }

            case LlmErrorKind.Truncated:
                return new LlmErrorPresentation(
                    kind,
                    "The model's reply was cut off before it finished. Try again, or split the task into smaller steps.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.InvalidOutput:
                return new LlmErrorPresentation(
                    kind,
                    "The model sent a reply Benson could not read. Try again.",
                    retryLabel,
                    LlmErrorAction.Retry);

            case LlmErrorKind.InvalidEndpoint:
                return new LlmErrorPresentation(
                    kind,
                    string.IsNullOrWhiteSpace(error.Message)
                        ? "The custom endpoint URL is not valid. Check it in Settings."
                        : error.Message,
                    "Open Settings",
                    LlmErrorAction.OpenSettings);

            default:
            {
                string raw = PrivacyRedactor.RedactText(error.Message);
                return new LlmErrorPresentation(
                    kind,
                    $"Something went wrong talking to {name}: {Truncate(raw, 140)}",
                    retryLabel,
                    LlmErrorAction.Retry);
            }
        }
    }

    private static LlmErrorKind ClassifyBadRequest(string? parsedType, string lowBody)
    {
        if (lowBody.Contains("credit balance", StringComparison.Ordinal) ||
            lowBody.Contains("spend limit", StringComparison.Ordinal) ||
            lowBody.Contains("usage limits", StringComparison.Ordinal))
        {
            return LlmErrorKind.Billing;
        }
        if (string.Equals(parsedType, "authentication_error", StringComparison.OrdinalIgnoreCase) ||
            lowBody.Contains("invalid api key", StringComparison.Ordinal) ||
            lowBody.Contains("api key not valid", StringComparison.Ordinal))
        {
            return LlmErrorKind.InvalidKey;
        }
        return LlmErrorKind.BadRequest;
    }

    private static LlmErrorKind ClassifySocketError(SocketError code) => code switch
    {
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => LlmErrorKind.Offline,
        SocketError.TimedOut => LlmErrorKind.Timeout,
        _ => LlmErrorKind.Network
    };

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>
/// Alternate configured provider route used when the primary provider stays overloaded.
/// </summary>
public sealed record LlmFallbackTarget(
    string Label,
    IJarvisLLMClient Client,
    string ApiKey,
    string? CustomBaseUrl,
    string FastModel,
    string VisionModel,
    string DeepModel)
{
    public string ModelIdFor(ModelTier tier) => tier switch
    {
        ModelTier.Fast => FastModel,
        ModelTier.Vision => VisionModel,
        ModelTier.Deep => DeepModel,
        _ => FastModel
    };

    /// <summary>
    /// Re-addresses the conversation to this fallback provider, dropping provider-specific effort/search flags.
    /// </summary>
    public LLMRequestPayload Rewrite(LLMRequestPayload payload)
    {
        bool isLocal = CustomBaseUrl is not null &&
                       CustomOpenAIClient.ResolvedEndpointUrl(CustomBaseUrl) is { } uri &&
                       CustomOpenAIClient.IsLocalEndpoint(uri);
        return new LLMRequestPayload(
            SystemPrompt: payload.SystemPrompt,
            Messages: payload.Messages,
            ModelId: ModelIdFor(payload.Tier),
            ApiKey: ApiKey,
            Tier: payload.Tier,
            ReasoningEffort: payload.ReasoningEffort,
            CustomBaseUrl: CustomBaseUrl,
            IsLocalEndpoint: isLocal,
            EnableWebSearch: false,
            ToolChoiceAuto: payload.ToolChoiceAuto,
            TopLevelEffortToken: null,
            OnServerSearchStarted: payload.OnServerSearchStarted,
            OnIgnoreKnown: payload.OnIgnoreKnown);
    }
}

/// <summary>
/// Wraps a primary <see cref="IJarvisLLMClient"/> with <see cref="LlmRetryPolicy"/> retries and optional
/// overload failover to a backup provider with a 60-second primary cooldown.
/// </summary>
public sealed class ResilientLlmClient : IJarvisLLMClient
{
    public const double OverloadCooldownSeconds = 60.0;

    private static readonly ConcurrentDictionary<string, long> OverloadedUntilMs = new(StringComparer.Ordinal);

    private readonly IJarvisLLMClient _primary;
    private readonly string _primaryLabel;
    private readonly LlmFallbackTarget? _fallback;
    private readonly LlmRetryPolicy.Sleeper _sleeper;
    private readonly Action<string>? _onNotice;

    public ResilientLlmClient(
        IJarvisLLMClient primary,
        string primaryLabel,
        LlmFallbackTarget? fallback = null,
        LlmRetryPolicy.Sleeper? sleeper = null,
        Action<string>? onNotice = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _primaryLabel = primaryLabel ?? string.Empty;
        _fallback = fallback;
        _sleeper = sleeper ?? LlmRetryPolicy.DefaultSleeper;
        _onNotice = onNotice;
    }

    public static void ResetOverloadMemory() => OverloadedUntilMs.Clear();

    private bool PrimaryIsCoolingDown =>
        OverloadedUntilMs.TryGetValue(_primaryLabel, out long until) && until > Environment.TickCount64;

    private void MarkPrimaryOverloaded() =>
        OverloadedUntilMs[_primaryLabel] = Environment.TickCount64 + (long)(OverloadCooldownSeconds * 1000.0);

    private void NoteRetry(int attempt, double delay, Exception error)
    {
        string kind = LlmErrorClassifier.KindOf(error).ToString();
        _onNotice?.Invoke(string.Create(
            CultureInfo.InvariantCulture,
            $"{_primaryLabel} {kind}: retry {attempt} of {LlmRetryPolicy.MaxRetries} in {delay:F1}s"));
    }

    /// <inheritdoc />
    public void PrewarmConnection(string? customBaseUrl = null)
    {
        if (_fallback is not null && PrimaryIsCoolingDown)
            _fallback.Client.PrewarmConnection(_fallback.CustomBaseUrl);
        else
            _primary.PrewarmConnection(customBaseUrl);
    }

    /// <inheritdoc />
    public async Task<LLMResponseResult> ExecutePlanAsync(LLMRequestPayload payload, CancellationToken ct = default)
    {
        if (_fallback is not null && PrimaryIsCoolingDown)
        {
            var rewritten = _fallback.Rewrite(payload);
            return await LlmRetryPolicy.RunAsync(
                () => _fallback.Client.ExecutePlanAsync(rewritten, ct),
                _sleeper,
                ct: ct).ConfigureAwait(false);
        }

        try
        {
            return await LlmRetryPolicy.RunAsync(
                () => _primary.ExecutePlanAsync(payload, ct),
                _sleeper,
                onRetry: NoteRetry,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (_fallback is not null &&
                                   LlmErrorClassifier.KindOf(ex) == LlmErrorKind.Overloaded &&
                                   !ct.IsCancellationRequested)
        {
            MarkPrimaryOverloaded();
            _onNotice?.Invoke($"{_primaryLabel} is overloaded. Using {_fallback.Label} for the next minute.");
            var rewritten = _fallback.Rewrite(payload);
            return await LlmRetryPolicy.RunAsync(
                () => _fallback.Client.ExecutePlanAsync(rewritten, ct),
                _sleeper,
                ct: ct).ConfigureAwait(false);
        }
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
        int emitted = 0;

        Action<ActionStep> trackedAction = step =>
        {
            Interlocked.Exchange(ref emitted, 1);
            onActionReady(step);
        };

        Action<string>? trackedSay = onSayDelta is null
            ? null
            : delta =>
            {
                Interlocked.Exchange(ref emitted, 1);
                onSayDelta(delta);
            };

        // Route both explicit onIgnoreKnown and payload.OnIgnoreKnown through a single tracked gate so
        // firing onIgnoreKnown trips the single-attempt barrier and never leaves a stale/sealed gate on retry.
        Action<bool>? combinedIgnore = CombineIgnoreCallbacks(onIgnoreKnown, payload.OnIgnoreKnown);
        Action<bool>? trackedIgnore = combinedIgnore is null
            ? null
            : flag =>
            {
                Interlocked.Exchange(ref emitted, 1);
                combinedIgnore(flag);
            };

        var cleanPayload = payload.OnIgnoreKnown is not null
            ? payload with { OnIgnoreKnown = null }
            : payload;

        if (_fallback is not null && PrimaryIsCoolingDown)
        {
            var rewritten = _fallback.Rewrite(cleanPayload);
            return await LlmRetryPolicy.RunStreamingAsync(
                trackedAction,
                trackedSay,
                trackedIgnore,
                (onA, onS, onI) => _fallback.Client.ExecutePlanStreamingAsync(rewritten, onA, onS, onI, ct),
                _sleeper,
                ct: ct).ConfigureAwait(false);
        }

        try
        {
            return await LlmRetryPolicy.RunStreamingAsync(
                trackedAction,
                trackedSay,
                trackedIgnore,
                (onA, onS, onI) => _primary.ExecutePlanStreamingAsync(cleanPayload, onA, onS, onI, ct),
                _sleeper,
                onRetry: NoteRetry,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (_fallback is not null &&
                                   LlmErrorClassifier.KindOf(ex) == LlmErrorKind.Overloaded &&
                                   Volatile.Read(ref emitted) == 0 &&
                                   !ct.IsCancellationRequested)
        {
            MarkPrimaryOverloaded();
            _onNotice?.Invoke($"{_primaryLabel} is overloaded. Using {_fallback.Label} for the next minute.");
            var rewritten = _fallback.Rewrite(cleanPayload);
            return await LlmRetryPolicy.RunStreamingAsync(
                trackedAction,
                trackedSay,
                trackedIgnore,
                (onA, onS, onI) => _fallback.Client.ExecutePlanStreamingAsync(rewritten, onA, onS, onI, ct),
                _sleeper,
                ct: ct).ConfigureAwait(false);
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
}
