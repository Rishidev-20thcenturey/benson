using System.Text;
using System.Text.RegularExpressions;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.State;

namespace Benson.Core.Networking;

/// <summary>
/// Three plainly named effort levels for the main Settings view (Fast / Balanced / Thorough),
/// mapping cleanly onto <see cref="ReasoningEffortLevel"/>.
/// </summary>
public enum SimpleEffortLevel
{
    Fast,
    Balanced,
    Thorough
}

public static class SimpleEffortLevelExtensions
{
    public static string DisplayName(this SimpleEffortLevel level) => level switch
    {
        SimpleEffortLevel.Fast => "Fast",
        SimpleEffortLevel.Balanced => "Balanced",
        SimpleEffortLevel.Thorough => "Thorough",
        _ => level.ToString()
    };

    public static string Detail(this SimpleEffortLevel level) => level switch
    {
        SimpleEffortLevel.Fast => "Acts right away. Best for everyday commands.",
        SimpleEffortLevel.Balanced => "Thinks a little before acting. Better on multi-step tasks.",
        SimpleEffortLevel.Thorough => "Thinks carefully before acting. Slower and costs more.",
        _ => string.Empty
    };

    public static ReasoningEffortLevel ToReasoningEffort(this SimpleEffortLevel level) => level switch
    {
        SimpleEffortLevel.Fast => ReasoningEffortLevel.Lowest,
        SimpleEffortLevel.Balanced => ReasoningEffortLevel.Medium,
        SimpleEffortLevel.Thorough => ReasoningEffortLevel.High,
        _ => ReasoningEffortLevel.Lowest
    };

    public static SimpleEffortLevel ToSimpleEffort(this ReasoningEffortLevel effort) => effort switch
    {
        ReasoningEffortLevel.Lowest or ReasoningEffortLevel.Low => SimpleEffortLevel.Fast,
        ReasoningEffortLevel.Medium => SimpleEffortLevel.Balanced,
        ReasoningEffortLevel.High or ReasoningEffortLevel.Max => SimpleEffortLevel.Thorough,
        _ => SimpleEffortLevel.Fast
    };

    public static SimpleEffortLevel FromReasoningEffort(ReasoningEffortLevel effort) =>
        effort.ToSimpleEffort();
}

/// <summary>
/// Wake phrase picker representation: preset phrases or a custom user phrase.
/// </summary>
public sealed record WakePhraseChoice(bool IsCustom, string? Preset = null)
{
    public static readonly string[] DefaultPresets = ["benson", "hey benson"];

    public static WakePhraseChoice CustomChoice { get; } = new(true, null);
    public static WakePhraseChoice FromPreset(string preset) => new(false, preset);

    public static WakePhraseChoice From(string? wakeWord, IReadOnlyList<string>? presets = null)
    {
        var effectivePresets = presets ?? DefaultPresets;
        string normalized = string.Join(
            " ",
            (wakeWord ?? string.Empty).ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (string preset in effectivePresets)
        {
            if (string.Equals(preset, normalized, StringComparison.OrdinalIgnoreCase))
                return FromPreset(preset.ToLowerInvariant());
        }
        return CustomChoice;
    }

    public static string DisplayNameForPreset(string preset)
    {
        if (string.IsNullOrWhiteSpace(preset))
            return string.Empty;
        string[] words = preset.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            words[i] = char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..] : string.Empty);
        }
        return string.Join(" ", words);
    }
}

/// <summary>
/// Readiness verdict and plain-language "what is wrong" guidance for the active LLM provider configuration.
/// </summary>
public sealed record ProviderDiagnosticStatus(
    bool IsReady,
    string Summary,
    string? ProblemMessage = null);

/// <summary>
/// Structured diagnostics snapshot with typed stage timings for share-safe "Copy Diagnostics" export.
/// </summary>
public sealed record DiagnosticsSnapshot(
    string AppVersion,
    string Build,
    string OsVersion,
    IReadOnlyList<(string Key, string Value)> Settings,
    IReadOnlyList<(string Key, string Value)> Models,
    IReadOnlyList<(string Key, string Value)> Permissions,
    IReadOnlyList<VoiceTurnTiming> Timings,
    string? LastError,
    IReadOnlyList<string> RecentLog,
    IReadOnlyList<(string Key, string Value)>? Memory = null);

/// <summary>
/// Provider readiness diagnostics and share-safe "Copy Diagnostics" report builder.
/// Never includes API keys or private custom endpoint hostnames, and reduces spoken/replied log text to word counts.
/// </summary>
public static class DiagnosticsReport
{
    private static readonly string[] SpokenPrefixes =
    [
        "User:", "Jarvis:", "Jarvis (hidden):", "Benson:", "Steer:", "Steering:",
        "STT", "Live dictated", "Live scrolled", "Mid-task triage", "Speculative"
    ];

    private static readonly Regex ClippedQuoteRegex = new(
        @"clipped '[^']*'",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public sealed record Snapshot(
        string AppVersion,
        string Build,
        string OsVersion,
        IReadOnlyList<(string Key, string Value)> Settings,
        IReadOnlyList<(string Key, string Value)> Models,
        IReadOnlyList<(string Key, string Value)> Permissions,
        IReadOnlyList<string> TimingLines,
        string? LastError,
        IReadOnlyList<string> RecentLog);

    /// <summary>
    /// Replaces spoken or replied content in a log line with a word count and scrubs any secrets.
    /// </summary>
    public static string RedactLogLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return string.Empty;

        string stamp = string.Empty;
        string body = line;
        if (line.StartsWith('['))
        {
            int close = line.IndexOf(']');
            if (close >= 0)
            {
                stamp = line[..(close + 1)] + " ";
                body = line[(close + 1)..].Trim();
            }
        }

        foreach (string prefix in SpokenPrefixes)
        {
            if (!body.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            int colon = body.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0)
                break;

            string head = body[..colon];
            try
            {
                if (ClippedQuoteRegex.IsMatch(head))
                {
                    head = ClippedQuoteRegex.Replace(head, "clipped [text]");
                }
                else
                {
                    int quote = head.IndexOf('\'');
                    if (quote >= 0)
                        head = head[..quote].Trim() + " [text])";
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return "[REDACTED_LOG_LINE]";
            }

            string text = body[(colon + 2)..];
            int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            string redactedHead = PrivacyRedactor.RedactText(head);
            string unit = words == 1 ? "word" : "words";
            return $"{stamp}{redactedHead}: [{words} {unit}]";
        }

        return PrivacyRedactor.RedactText(stamp + body);
    }

    /// <summary>
    /// Pure provider setup/readiness summary for diagnostics (never exposes API keys or private custom URLs).
    /// </summary>
    public static string ProviderReadinessSummary(
        LLMProviderChoice providerChoice,
        bool hasAnthropicKey,
        bool hasOpenAIKey,
        bool hasOpenRouterKey,
        bool hasCustomKey,
        string? openRouterModelId,
        string? customBaseUrl,
        string? customModelId,
        string? anthropicModelId = null,
        string? openAIModelId = null)
    {
        return DiagnoseProvider(
            providerChoice,
            hasAnthropicKey,
            hasOpenAIKey,
            hasOpenRouterKey,
            hasCustomKey,
            openRouterModelId,
            customBaseUrl,
            customModelId,
            anthropicModelId,
            openAIModelId).Summary;
    }

    /// <summary>
    /// Evaluates whether the selected provider is ready to act and provides a plain-language message
    /// explaining what is missing or invalid when it is not ready.
    /// </summary>
    public static ProviderDiagnosticStatus DiagnoseProvider(
        LLMProviderChoice providerChoice,
        bool hasAnthropicKey,
        bool hasOpenAIKey,
        bool hasOpenRouterKey,
        bool hasCustomKey,
        string? openRouterModelId,
        string? customBaseUrl,
        string? customModelId,
        string? anthropicModelId = null,
        string? openAIModelId = null)
    {
        switch (providerChoice)
        {
            case LLMProviderChoice.Anthropic:
            case LLMProviderChoice.Auto:
                return hasAnthropicKey
                    ? new ProviderDiagnosticStatus(
                        true,
                        string.IsNullOrWhiteSpace(anthropicModelId) ? "ready" : $"ready ({anthropicModelId.Trim()})")
                    : new ProviderDiagnosticStatus(
                        false,
                        "missing key",
                        "Add an Anthropic API key in Settings to get started.");

            case LLMProviderChoice.OpenAI:
                return hasOpenAIKey
                    ? new ProviderDiagnosticStatus(
                        true,
                        string.IsNullOrWhiteSpace(openAIModelId) ? "ready" : $"ready ({openAIModelId.Trim()})")
                    : new ProviderDiagnosticStatus(
                        false,
                        "missing key",
                        "Add an OpenAI API key in Settings to get started.");

            case LLMProviderChoice.OpenRouter:
            {
                if (!hasOpenRouterKey)
                {
                    return new ProviderDiagnosticStatus(
                        false,
                        "missing key",
                        "Add an OpenRouter API key in Settings to get started.");
                }
                string model = (openRouterModelId ?? string.Empty).Trim();
                if (model.Length == 0)
                {
                    return new ProviderDiagnosticStatus(
                        false,
                        "missing model",
                        "Choose an OpenRouter model in Settings.");
                }
                return new ProviderDiagnosticStatus(true, $"ready ({model})");
            }

            case LLMProviderChoice.Custom:
            {
                string model = (customModelId ?? string.Empty).Trim();
                if (model.Length == 0)
                {
                    return new ProviderDiagnosticStatus(
                        false,
                        "missing model",
                        "Enter a custom model ID in Settings.");
                }

                var endpointUri = CustomOpenAIClient.ResolvedEndpointUrl(customBaseUrl);
                if (endpointUri is null)
                {
                    return new ProviderDiagnosticStatus(
                        false,
                        "invalid endpoint",
                        "Enter a valid HTTPS endpoint URL (or http://localhost) in Settings.");
                }

                bool isLocal = CustomOpenAIClient.IsLocalEndpoint(endpointUri);
                string scheme = endpointUri.Scheme.ToLowerInvariant();
                if (scheme != "https" && !(scheme == "http" && isLocal))
                {
                    return new ProviderDiagnosticStatus(
                        false,
                        "invalid endpoint",
                        "HTTPS is required for non-local custom endpoints.");
                }

                if (hasCustomKey || isLocal)
                {
                    return new ProviderDiagnosticStatus(true, $"ready ({model})");
                }

                return new ProviderDiagnosticStatus(
                    false,
                    "missing key",
                    "Add an API key for your custom endpoint in Settings.");
            }

            default:
                return new ProviderDiagnosticStatus(false, "missing key", "Select a provider and add an API key in Settings.");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the selected provider still needs setup before Benson can run commands.
    /// OpenRouter requires its own API key independent of Anthropic, OpenAI, or Custom keys.
    /// </summary>
    public static bool NeedsProviderSetup(
        LLMProviderChoice providerChoice,
        bool hasAnthropicKey,
        bool hasOpenAIKey,
        bool hasOpenRouterKey,
        bool hasCustomKey,
        string? openRouterModelId = OpenRouterCatalog.DefaultModel,
        string? customBaseUrl = null,
        string? customModelId = null)
    {
        return !DiagnoseProvider(
            providerChoice,
            hasAnthropicKey,
            hasOpenAIKey,
            hasOpenRouterKey,
            hasCustomKey,
            openRouterModelId,
            customBaseUrl,
            customModelId).IsReady;
    }

    /// <summary>
    /// Returns <see langword="true"/> when provider keys or required OS permissions still need setup.
    /// </summary>
    public static bool NeedsSetup(
        LLMProviderChoice providerChoice,
        bool hasAnthropicKey,
        bool hasOpenAIKey,
        bool hasCustomKey,
        bool hasOpenRouterKey,
        string? customBaseUrl,
        string? customModelId,
        bool hasAccessibility = true,
        bool hasScreenRecording = true)
    {
        bool hasLocalCustomEndpoint = providerChoice == LLMProviderChoice.Custom
            && !string.IsNullOrWhiteSpace(customModelId)
            && CustomOpenAIClient.ResolvedEndpointUrl(customBaseUrl ?? string.Empty) is { } uri
            && CustomOpenAIClient.IsLocalEndpoint(uri);

        bool hasConfiguredProvider = providerChoice == LLMProviderChoice.OpenRouter
            ? hasOpenRouterKey
            : hasAnthropicKey || hasOpenAIKey || hasCustomKey || hasLocalCustomEndpoint;

        return !hasConfiguredProvider || !hasAccessibility || !hasScreenRecording;
    }

    /// <summary>
    /// Renders a typed <see cref="DiagnosticsSnapshot"/> as plain share-safe text with stage percentiles.
    /// </summary>
    public static string Render(DiagnosticsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sb = new StringBuilder(1024);
        sb.AppendLine("Benson Diagnostics");
        sb.AppendLine($"Version: {snapshot.AppVersion} ({snapshot.Build})");
        sb.AppendLine($"OS: {snapshot.OsVersion}");

        if (snapshot.Settings is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Settings:");
            foreach (var (k, v) in snapshot.Settings)
                sb.AppendLine($"  {k}: {PrivacyRedactor.RedactText(v)}");
        }

        if (snapshot.Models is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Models:");
            foreach (var (k, v) in snapshot.Models)
                sb.AppendLine($"  {k}: {PrivacyRedactor.RedactText(v)}");
        }

        if (snapshot.Permissions is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Permissions:");
            foreach (var (k, v) in snapshot.Permissions)
                sb.AppendLine($"  {k}: {v}");
        }

        if (snapshot.Memory is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Memory:");
            foreach (var (k, v) in snapshot.Memory)
                sb.AppendLine($"  {k}: {v}");
        }

        if (snapshot.Timings is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Stage Timings:");
            AppendPercentileLine(sb, "commit", snapshot.Timings, TimingStage.Commit);
            AppendPercentileLine(sb, "stt", snapshot.Timings, TimingStage.SttDone);
            AppendPercentileLine(sb, "first_token", snapshot.Timings, TimingStage.FirstToken);
            AppendPercentileLine(sb, "first_action", snapshot.Timings, TimingStage.FirstAction);
            AppendPercentileLine(sb, "done", snapshot.Timings, TimingStage.Done);

            var recent = snapshot.Timings.Count <= 10
                ? snapshot.Timings
                : snapshot.Timings.Skip(snapshot.Timings.Count - 10).ToList();
            foreach (var t in recent)
                sb.AppendLine($"  - {StageTimingRecorder.SummaryLine(t)}");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.LastError))
        {
            sb.AppendLine();
            sb.AppendLine($"Last problem: {PrivacyRedactor.RedactText(snapshot.LastError.Trim())}");
        }

        if (snapshot.RecentLog is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Recent Log (speech redacted):");
            foreach (var line in snapshot.RecentLog)
                sb.AppendLine($"  {RedactLogLine(line)}");
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendPercentileLine(
        StringBuilder sb,
        string label,
        IReadOnlyList<VoiceTurnTiming> timings,
        TimingStage stage)
    {
        var pct = StageTimingRecorder.Percentiles(timings, stage);
        if (pct is not { } p)
            return;

        int count = timings.Count(t => stage switch
        {
            TimingStage.Commit => t.CommitMs.HasValue,
            TimingStage.SttDone => t.SttDoneMs.HasValue,
            TimingStage.Dispatch => t.DispatchMs.HasValue,
            TimingStage.FirstToken => t.FirstTokenMs.HasValue,
            TimingStage.FirstAction => t.FirstActionMs.HasValue,
            TimingStage.Done => t.DoneMs.HasValue,
            _ => false
        });
        sb.AppendLine($"  {label}: p50 {p.P50}, p95 {p.P95} (n={count})");
    }

    /// <summary>
    /// Renders a string-timed diagnostics snapshot as plain share-safe text.
    /// </summary>
    public static string Render(Snapshot snapshot, int logLineLimit = 40, int timingLimit = 10)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sb = new StringBuilder(1024);
        sb.AppendLine("Benson diagnostics");
        sb.AppendLine($"Version: {snapshot.AppVersion} ({snapshot.Build})");
        sb.AppendLine($"OS: {snapshot.OsVersion}");
        sb.AppendLine();

        void AppendSection(string title, IReadOnlyList<(string Key, string Value)> rows)
        {
            if (rows is null || rows.Count == 0)
                return;
            sb.AppendLine($"{title}:");
            foreach (var (key, value) in rows)
                sb.AppendLine($"  {key}: {PrivacyRedactor.RedactText(value)}");
            sb.AppendLine();
        }

        AppendSection("Settings", snapshot.Settings);
        AppendSection("Models", snapshot.Models);
        AppendSection("Permissions", snapshot.Permissions);

        sb.AppendLine("Stage timings (ms after end of speech):");
        if (snapshot.TimingLines is null || snapshot.TimingLines.Count == 0)
        {
            sb.AppendLine("  none recorded yet");
        }
        else
        {
            int limit = Math.Max(0, timingLimit);
            int start = Math.Max(0, snapshot.TimingLines.Count - limit);
            for (int i = start; i < snapshot.TimingLines.Count; i++)
                sb.AppendLine("  " + PrivacyRedactor.RedactText(snapshot.TimingLines[i]));
        }
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(snapshot.LastError))
        {
            sb.AppendLine($"Last problem: {PrivacyRedactor.RedactText(snapshot.LastError)}");
            sb.AppendLine();
        }

        sb.AppendLine("Recent log (what was said or replied is shown as word counts):");
        if (snapshot.RecentLog is null || snapshot.RecentLog.Count == 0 || logLineLimit <= 0)
        {
            sb.AppendLine("  empty");
        }
        else
        {
            int start = Math.Max(0, snapshot.RecentLog.Count - logLineLimit);
            for (int i = start; i < snapshot.RecentLog.Count; i++)
                sb.AppendLine("  " + RedactLogLine(snapshot.RecentLog[i]));
        }

        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static string? TrayTooltip(
        string? watcher,
        string? micFailure,
        string? lastError,
        DateTimeOffset? lastErrorAt,
        string? updateTag,
        bool pausedForLock,
        bool openMicActive,
        string? voicePackProgress = null,
        DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(micFailure))
            lines.Add($"Microphone: {micFailure.Trim()}");
        if (!string.IsNullOrWhiteSpace(watcher))
            lines.Add(watcher.Trim());
        if (pausedForLock)
            lines.Add("Listening is paused while the PC is locked or asleep");
        else if (openMicActive)
            lines.Add("Listening for follow-ups without the wake word");

        if (!string.IsNullOrWhiteSpace(lastError) &&
            lastErrorAt is { } at &&
            (current - at).TotalSeconds is >= 0 and < 3600)
        {
            int minutes = Math.Max(0, (int)((current - at).TotalSeconds / 60.0));
            string when = minutes == 0 ? "just now" : $"{minutes} min ago";
            lines.Add($"Last problem ({when}): {lastError.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(voicePackProgress))
            lines.Add(voicePackProgress.Trim());
        if (!string.IsNullOrWhiteSpace(updateTag))
            lines.Add($"Update available: {updateTag.Trim()}");

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    public static string TrayAccessibilityLabel(JarvisPhase phase, bool listening) => phase switch
    {
        JarvisPhase.Sleeping => listening ? "Benson, ready" : "Benson, listening off",
        JarvisPhase.Listening => "Benson, listening",
        JarvisPhase.Thinking => "Benson, thinking",
        JarvisPhase.Acting => "Benson, working",
        JarvisPhase.Confirming => "Benson, waiting for confirmation",
        JarvisPhase.Paused => "Benson, paused",
        JarvisPhase.Error => "Benson, problem",
        _ => "Benson"
    };
}
