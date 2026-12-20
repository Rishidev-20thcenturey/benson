using System.Net;
using System.Net.Sockets;
using Benson.Core.Models;

namespace Benson.Core.Networking;

public enum FriendlyErrorKind
{
    MissingKey,
    RejectedKey,
    NoCredits,
    RateLimited,
    Overloaded,
    Offline,
    TimedOut,
    ModelUnavailable,
    RequestTooLarge,
    Refused,
    ServerError,
    Microphone,
    Generic
}

public enum FriendlyErrorActionKind
{
    OpenSettings,
    OpenUrl
}

public sealed record FriendlyErrorAction(FriendlyErrorActionKind Kind, string? Url = null)
{
    public static FriendlyErrorAction OpenSettings() => new(FriendlyErrorActionKind.OpenSettings);
    public static FriendlyErrorAction OpenUrl(string url) => new(FriendlyErrorActionKind.OpenUrl, url);
}

/// <summary>
/// A failure rewritten for a person: one plain sentence, a short pill label, and an optional single action.
/// </summary>
public sealed record FriendlyError(
    FriendlyErrorKind Kind,
    string Message,
    string PillLabel,
    string? ActionLabel = null,
    FriendlyErrorAction? Action = null);

/// <summary>
/// Turns raw provider failures or classified <see cref="LlmErrorPresentation"/> results into plain sentences
/// with concise pill labels and a single provider-aware action button.
/// </summary>
public static class ErrorPresenter
{
    /// <summary>
    /// A 401 from a custom endpoint is as often a missing key (a local server started with one) as a wrong
    /// key, so the message covers both.
    /// </summary>
    public const string CustomKeyRejectedMessage =
        "Your custom endpoint rejected the request. If the server needs an API key, save the right one in Settings.";

    public static string ProviderName(LLMProviderChoice provider) => provider switch
    {
        LLMProviderChoice.Anthropic or LLMProviderChoice.Auto => "Anthropic",
        LLMProviderChoice.OpenAI => "OpenAI",
        LLMProviderChoice.OpenRouter => "OpenRouter",
        LLMProviderChoice.Custom => "custom endpoint",
        _ => "model provider"
    };

    public static string? BillingUrl(LLMProviderChoice provider) => provider switch
    {
        LLMProviderChoice.Anthropic or LLMProviderChoice.Auto => "https://console.anthropic.com/settings/billing",
        LLMProviderChoice.OpenAI => "https://platform.openai.com/settings/organization/billing/overview",
        LLMProviderChoice.OpenRouter => "https://openrouter.ai/credits",
        LLMProviderChoice.Custom => null,
        _ => null
    };

    /// <summary>
    /// Extracts the 3-digit HTTP status code from <c>"API HTTP 401: ..."</c> style text.
    /// </summary>
    public static int? HttpStatus(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        string low = text.ToLowerInvariant();
        int idx = low.IndexOf("http ", StringComparison.Ordinal);
        if (idx < 0)
            return null;

        int start = idx + 5;
        int end = start;
        while (end < low.Length && char.IsAsciiDigit(low[end]))
            end++;

        if (end - start != 3)
            return null;

        return int.TryParse(low[start..end], out int code) ? code : null;
    }

    /// <summary>
    /// Returns a friendly rewrite for replies that are raw failures, or <see langword="null"/> for ordinary replies.
    /// </summary>
    public static FriendlyError? Present(string? rawReply, LLMProviderChoice provider)
    {
        string trimmed = (rawReply ?? string.Empty).Trim();
        string low = trimmed.ToLowerInvariant();
        string name = ProviderName(provider);

        if (low.StartsWith("no api key", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.MissingKey,
                "Benson needs an API key before it can act. Add an Anthropic, OpenAI, or OpenRouter key in Settings.",
                "No API key",
                "Add Key",
                FriendlyErrorAction.OpenSettings());
        }

        if (!low.StartsWith("api error:", StringComparison.Ordinal) &&
            !low.StartsWith("llm error:", StringComparison.Ordinal))
        {
            return null;
        }

        int? status = HttpStatus(trimmed);

        string[] creditCues =
        [
            "credit balance", "insufficient_quota", "insufficient quota", "billing", "payment required",
            "exceeded your current quota", "enforced_spend_limit_reached", "spend limit"
        ];
        if (status == 402 || creditCues.Any(c => low.Contains(c, StringComparison.Ordinal)))
        {
            string? url = BillingUrl(provider);
            return new FriendlyError(
                FriendlyErrorKind.NoCredits,
                $"Your {name} account is out of credits. Add credits, then try again.",
                "No credits",
                url is null ? null : "Open Billing",
                url is null ? null : FriendlyErrorAction.OpenUrl(url));
        }

        if (status == 401 ||
            low.Contains("invalid x-api-key", StringComparison.Ordinal) ||
            low.Contains("invalid api key", StringComparison.Ordinal) ||
            low.Contains("incorrect api key", StringComparison.Ordinal) ||
            low.Contains("authentication_error", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.RejectedKey,
                provider == LLMProviderChoice.Custom
                    ? CustomKeyRejectedMessage
                    : $"Your {name} API key was rejected. Check that the key is correct and still active.",
                "Key rejected",
                "Fix Key",
                FriendlyErrorAction.OpenSettings());
        }

        if (status == 403 || low.Contains("permission_error", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.RejectedKey,
                $"Your {name} API key is not allowed to do that. Check the key's permissions, or use a different key.",
                "Key not allowed",
                "Fix Key",
                FriendlyErrorAction.OpenSettings());
        }

        if (status == 429 ||
            low.Contains("rate_limit", StringComparison.Ordinal) ||
            low.Contains("rate limit", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.RateLimited,
                $"{name} is rate limiting this key right now. Wait a moment and try again.",
                "Busy");
        }

        if (status is 529 or 503 || low.Contains("overloaded", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.Overloaded,
                $"{name} is overloaded right now. Try again in a moment.",
                "Busy");
        }

        if (status == 404 ||
            low.Contains("model_not_found", StringComparison.Ordinal) ||
            low.Contains("does not exist", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.ModelUnavailable,
                "That model is not available with this key. Check the model and provider in Settings.",
                "Model unavailable",
                "Open Settings",
                FriendlyErrorAction.OpenSettings());
        }

        if (status == 413 ||
            low.Contains("request_too_large", StringComparison.Ordinal) ||
            low.Contains("context length", StringComparison.Ordinal) ||
            low.Contains("too many tokens", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.RequestTooLarge,
                "That task grew too large for the model. Say \"new session\" and try again.",
                "Too large");
        }

        if (low.Contains("refus", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.Refused,
                "The model declined that request.",
                "Declined");
        }

        string[] offlineCues =
        [
            "offline", "internet connection", "network connection was lost", "hostname could not be found",
            "could not connect to the server", "cannot connect to host", "not connected to the internet"
        ];
        if (offlineCues.Any(c => low.Contains(c, StringComparison.Ordinal)))
        {
            return new FriendlyError(
                FriendlyErrorKind.Offline,
                $"Benson can't reach {name}. Check your internet connection and try again.",
                "Offline");
        }

        if (low.Contains("timed out", StringComparison.Ordinal) || low.Contains("timeout", StringComparison.Ordinal))
        {
            return new FriendlyError(
                FriendlyErrorKind.TimedOut,
                $"{name} took too long to answer. Try again.",
                "Timed out");
        }

        if (status is >= 500 and <= 599)
        {
            return new FriendlyError(
                FriendlyErrorKind.ServerError,
                $"{name} had a server problem (HTTP {status.Value}). Try again in a moment.",
                "Provider error");
        }

        return new FriendlyError(
            FriendlyErrorKind.Generic,
            $"Something went wrong talking to {name}. The details are in the activity log.",
            "Error",
            "Open Settings",
            FriendlyErrorAction.OpenSettings());
    }

    /// <summary>
    /// Maps a classified provider failure (<see cref="LlmErrorClassifier.Present"/>) into a concise pill label,
    /// plain message, and single provider-aware action (such as <c>Open Billing</c> or <c>Fix Key</c>).
    /// </summary>
    public static FriendlyError Present(LlmErrorPresentation classification, LLMProviderChoice provider)
    {
        ArgumentNullException.ThrowIfNull(classification);

        string name = ProviderName(provider);
        string classifiedMessage = (classification.Message ?? string.Empty).Trim();
        string Message(string fallback) => classifiedMessage.Length == 0 ? fallback : classifiedMessage;

        switch (classification.Kind)
        {
            case LlmErrorKind.MissingKey:
                return new FriendlyError(
                    FriendlyErrorKind.MissingKey,
                    Message("Benson needs an API key before it can act. Add an Anthropic, OpenAI, or OpenRouter key in Settings."),
                    "No API key",
                    "Add Key",
                    FriendlyErrorAction.OpenSettings());

            case LlmErrorKind.InvalidKey:
                return new FriendlyError(
                    FriendlyErrorKind.RejectedKey,
                    provider == LLMProviderChoice.Custom
                        ? CustomKeyRejectedMessage
                        : Message($"Your {name} API key was rejected. Check that the key is correct and still active."),
                    "Key rejected",
                    "Fix Key",
                    FriendlyErrorAction.OpenSettings());

            case LlmErrorKind.Permission:
                return new FriendlyError(
                    FriendlyErrorKind.RejectedKey,
                    Message($"Your {name} API key is not allowed to use this model. Check the key's permissions in Settings."),
                    "Key rejected",
                    "Fix Key",
                    FriendlyErrorAction.OpenSettings());

            case LlmErrorKind.Billing:
            {
                string? url = BillingUrl(provider);
                return new FriendlyError(
                    FriendlyErrorKind.NoCredits,
                    Message($"Your {name} account is out of credits. Add credits, then try again."),
                    "No credits",
                    url is null ? null : "Open Billing",
                    url is null ? null : FriendlyErrorAction.OpenUrl(url));
            }

            case LlmErrorKind.RateLimited:
                return new FriendlyError(
                    FriendlyErrorKind.RateLimited,
                    Message($"{name} is rate limiting this key right now. Wait a moment and try again."),
                    "Rate limited");

            case LlmErrorKind.Overloaded:
                return new FriendlyError(
                    FriendlyErrorKind.Overloaded,
                    Message($"{name} is overloaded right now. Try again in a moment."),
                    "Busy");

            case LlmErrorKind.Offline:
                return new FriendlyError(
                    FriendlyErrorKind.Offline,
                    Message("You appear to be offline. Check your connection and try again."),
                    "Offline");

            case LlmErrorKind.Network:
                return new FriendlyError(
                    FriendlyErrorKind.Offline,
                    Message($"Benson can't reach {name}. Check your internet connection and try again."),
                    "Offline");

            case LlmErrorKind.Timeout:
                return new FriendlyError(
                    FriendlyErrorKind.TimedOut,
                    Message($"{name} took too long to answer. Try again."),
                    "Timed out");

            case LlmErrorKind.ModelNotFound:
                return new FriendlyError(
                    FriendlyErrorKind.ModelUnavailable,
                    Message($"{name} does not recognize the selected model. Check the model name in Settings."),
                    "Model error",
                    "Open Settings",
                    FriendlyErrorAction.OpenSettings());

            case LlmErrorKind.RequestTooLarge:
                return new FriendlyError(
                    FriendlyErrorKind.RequestTooLarge,
                    Message($"This session got too large for {name}. Start a new session and try again."),
                    "Too large");

            case LlmErrorKind.Refusal:
                return new FriendlyError(
                    FriendlyErrorKind.Refused,
                    Message($"{name} declined this request."),
                    "Refused");

            case LlmErrorKind.ServerError:
                return new FriendlyError(
                    FriendlyErrorKind.ServerError,
                    Message($"{name} had a server error. Try again in a moment."),
                    "Server error");

            case LlmErrorKind.InvalidEndpoint:
                return new FriendlyError(
                    FriendlyErrorKind.Generic,
                    Message("The custom endpoint URL is not valid. Check it in Settings."),
                    "Error",
                    "Open Settings",
                    FriendlyErrorAction.OpenSettings());

            case LlmErrorKind.BadRequest:
            case LlmErrorKind.Truncated:
            case LlmErrorKind.InvalidOutput:
            case LlmErrorKind.Unknown:
            default:
                return new FriendlyError(
                    FriendlyErrorKind.Generic,
                    Message($"Something went wrong talking to {name}. The details are in the activity log."),
                    "Error");
        }
    }
}

public enum ApiKeyCheckStatus
{
    Valid,
    Rejected,
    NoCredits,
    Inconclusive
}

public sealed record ApiKeyCheckResult(ApiKeyCheckStatus Status, string? Detail = null)
{
    public static ApiKeyCheckResult Valid { get; } = new(ApiKeyCheckStatus.Valid);
    public static ApiKeyCheckResult Rejected { get; } = new(ApiKeyCheckStatus.Rejected);
    public static ApiKeyCheckResult NoCredits { get; } = new(ApiKeyCheckStatus.NoCredits);
    public static ApiKeyCheckResult Inconclusive(string why) => new(ApiKeyCheckStatus.Inconclusive, why);

    public string Note => Status switch
    {
        ApiKeyCheckStatus.Valid => "Key saved and verified.",
        ApiKeyCheckStatus.Rejected => "Key saved, but the provider rejected it. Check for a typo or a revoked key.",
        ApiKeyCheckStatus.NoCredits => "Key saved and accepted, but the account has no credits.",
        ApiKeyCheckStatus.Inconclusive => $"Key saved. Could not verify it right now ({Detail ?? "unknown error"}).",
        _ => "Key saved."
    };

    public bool IsProblem => Status is ApiKeyCheckStatus.Rejected or ApiKeyCheckStatus.NoCredits;
}

public sealed record ApiKeyValidationTarget(LLMProviderChoice Provider, string? CustomBaseUrl = null)
{
    public static ApiKeyValidationTarget Anthropic { get; } = new(LLMProviderChoice.Anthropic);
    public static ApiKeyValidationTarget OpenAI { get; } = new(LLMProviderChoice.OpenAI);
    public static ApiKeyValidationTarget OpenRouter { get; } = new(LLMProviderChoice.OpenRouter);
    public static ApiKeyValidationTarget Custom(string baseUrl) => new(LLMProviderChoice.Custom, baseUrl);
}

/// <summary>
/// Live, read-only API key verification using minimal list-models / key-info GET endpoints.
/// Sends no prompt, screenshot, or user data.
/// </summary>
public static class ApiKeyValidator
{
    private const string AnthropicModelsUrl = "https://api.anthropic.com/v1/models";
    private const string OpenAIModelsUrl = "https://api.openai.com/v1/models";
    private const string OpenRouterKeyUrl = "https://openrouter.ai/api/v1/key";

    /// <summary>
    /// Builds the read-only validation GET request, or <see langword="null"/> if the key or endpoint is invalid.
    /// </summary>
    public static HttpRequestMessage? BuildRequest(ApiKeyValidationTarget target, string? key)
    {
        string trimmedKey = (key ?? string.Empty).Trim();
        if (trimmedKey.Length == 0)
            return null;

        HttpRequestMessage req;
        switch (target.Provider)
        {
            case LLMProviderChoice.Anthropic:
            case LLMProviderChoice.Auto:
                req = new HttpRequestMessage(HttpMethod.Get, AnthropicModelsUrl);
                req.Headers.TryAddWithoutValidation("x-api-key", trimmedKey);
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                break;

            case LLMProviderChoice.OpenAI:
                req = new HttpRequestMessage(HttpMethod.Get, OpenAIModelsUrl);
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {trimmedKey}");
                break;

            case LLMProviderChoice.OpenRouter:
                req = new HttpRequestMessage(HttpMethod.Get, OpenRouterKeyUrl);
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {trimmedKey}");
                req.Headers.TryAddWithoutValidation("X-Title", OpenRouterCatalog.AppTitle);
                req.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterCatalog.AppReferer);
                break;

            case LLMProviderChoice.Custom:
            {
                string baseUrl = (target.CustomBaseUrl ?? string.Empty).Trim();
                if (baseUrl.Length == 0)
                    return null;
                string candidate = baseUrl.EndsWith('/') ? $"{baseUrl}models" : $"{baseUrl}/models";
                if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
                    return null;
                if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(uri.Host))
                    return null;
                string scheme = uri.Scheme.ToLowerInvariant();
                bool isLocal = CustomOpenAIClient.IsLocalEndpoint(uri);
                if (scheme != "https" && !(scheme == "http" && isLocal))
                    return null;

                // Same rule as the chat client, so a key that checks out here also reaches the server
                // on a real request: HTTPS anywhere, plain HTTP only to this PC.
                req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (CustomOpenAIClient.ShouldAttachBearerKey(trimmedKey, uri))
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {trimmedKey}");
                break;
            }

            default:
                return null;
        }

        req.Version = HttpVersion.Version20;
        req.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        return req;
    }

    /// <summary>
    /// Interprets the HTTP status and response snippet from a validation probe.
    /// </summary>
    public static ApiKeyCheckResult Interpret(int statusCode, string? body, LLMProviderChoice? provider = null)
    {
        string low = (body ?? string.Empty).ToLowerInvariant();
        switch (statusCode)
        {
            case >= 200 and <= 299:
                return ApiKeyCheckResult.Valid;
            case 401:
                return ApiKeyCheckResult.Rejected;
            case 402:
                return ApiKeyCheckResult.NoCredits;
            case 403:
                if (provider == LLMProviderChoice.OpenRouter)
                    return ApiKeyCheckResult.Rejected;
                return ApiKeyCheckResult.Inconclusive("the key is not allowed to list models");
            case 429:
            {
                string[] spendCues = ["insufficient_quota", "credit", "enforced_spend_limit_reached", "spend limit"];
                return spendCues.Any(c => low.Contains(c, StringComparison.Ordinal))
                    ? ApiKeyCheckResult.NoCredits
                    : ApiKeyCheckResult.Valid;
            }
            default:
                return ApiKeyCheckResult.Inconclusive($"HTTP {statusCode}");
        }
    }

    public static async Task<ApiKeyCheckResult> ValidateAsync(
        ApiKeyValidationTarget target,
        string? key,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        using var request = BuildRequest(target, key);
        if (request is null)
            return ApiKeyCheckResult.Inconclusive("no endpoint to check");

        bool ownsClient = httpClient is null;
        var client = httpClient ?? LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(10));
        try
        {
            using var resp = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            string body = await LlmNetworking.ReadLimitedErrorBodyAsync(resp.Content, 2048, ct).ConfigureAwait(false);
            return Interpret((int)resp.StatusCode, body, target.Provider);
        }
        catch (OperationCanceledException oce) when (!ct.IsCancellationRequested || oce.InnerException is TimeoutException)
        {
            return ApiKeyCheckResult.Inconclusive("timed out");
        }
        catch (TimeoutException)
        {
            return ApiKeyCheckResult.Inconclusive("timed out");
        }
        catch (HttpRequestException hre) when (hre.InnerException is SocketException se &&
                                                se.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown)
        {
            return ApiKeyCheckResult.Inconclusive("offline");
        }
        catch (HttpRequestException)
        {
            return ApiKeyCheckResult.Inconclusive("network error");
        }
        catch
        {
            return ApiKeyCheckResult.Inconclusive("network error");
        }
        finally
        {
            if (ownsClient)
                client.Dispose();
        }
    }
}

/// <summary>
/// Pure screen-reader / UI Automation phase announcement mapper.
/// </summary>
public static class AccessibilityAnnouncer
{
    public static string? PhaseAnnouncement(JarvisPhase oldPhase, JarvisPhase newPhase) => newPhase switch
    {
        JarvisPhase.Listening => "Benson is listening",
        JarvisPhase.Thinking => oldPhase == JarvisPhase.Acting ? null : "Benson is thinking",
        JarvisPhase.Acting => oldPhase is JarvisPhase.Thinking or JarvisPhase.Listening or JarvisPhase.Sleeping
            ? "Benson is working"
            : null,
        JarvisPhase.Confirming => null,
        JarvisPhase.Error => "Benson hit a problem",
        JarvisPhase.Paused => oldPhase == JarvisPhase.Paused ? null : "Benson is paused",
        JarvisPhase.Sleeping => oldPhase is JarvisPhase.Acting or JarvisPhase.Thinking ? "Benson is done" : null,
        _ => null
    };
}
