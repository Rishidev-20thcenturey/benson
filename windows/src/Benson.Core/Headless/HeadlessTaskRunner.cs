using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.State;

namespace Benson.Core.Headless;

/// <summary>The desktop engines a headless run drives. The app that hosts the run builds them.</summary>
public sealed record HeadlessPlatform(
    IAccessibilityEngine Accessibility,
    IInputInjector Input,
    IScreenVisionEngine Vision,
    ISystemToolsEngine Tools,
    IScreenRecorderEngine? Recorder = null,
    IWindowTextReader? WindowTextReader = null);

public sealed record HeadlessRunReport(
    string Status,
    int Turns,
    int Actions,
    double ElapsedSeconds,
    double? CostUsd,
    int InputTokens,
    int OutputTokens,
    int DeclinedConfirmations,
    bool HandledLocally,
    string Provider,
    string Model,
    string? Reply,
    string? Detail,
    string? LogPath)
{
    public const string Completed = "completed";

    /// <summary>0 when the task completed, 1 otherwise. Usage and configuration errors exit with 2 before a run starts.</summary>
    public int ExitCode => Status == Completed ? 0 : 1;

    public static string StatusFor(TaskRunOutcome outcome) => outcome switch
    {
        TaskRunOutcome.Completed => Completed,
        TaskRunOutcome.Stalled => "stalled",
        TaskRunOutcome.TurnLimit => "turn_limit",
        TaskRunOutcome.Declined => "declined",
        TaskRunOutcome.Blocked => "blocked",
        TaskRunOutcome.Cancelled => "cancelled",
        TaskRunOutcome.Error => "error",
        TaskRunOutcome.NoProvider => "no_provider",
        _ => "stopped"
    };

    public string ToJson()
    {
        var o = new JsonObject
        {
            ["status"] = Status,
            ["turns"] = Turns,
            ["actions"] = Actions,
            ["elapsed_seconds"] = Math.Round(ElapsedSeconds, 2),
            ["cost_usd"] = CostUsd is { } c ? Math.Round(c, 6) : null,
            ["input_tokens"] = InputTokens,
            ["output_tokens"] = OutputTokens,
            ["declined_confirmations"] = DeclinedConfirmations,
            ["handled_locally"] = HandledLocally,
            ["provider"] = Provider,
            ["model"] = Model,
            ["reply"] = Reply,
            ["detail"] = Detail,
            ["log"] = LogPath
        };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    public string ToText()
    {
        var parts = new List<string>
        {
            $"Status: {Status}",
            $"Turns: {Turns}, actions: {Actions}, elapsed: {ElapsedSeconds.ToString("F1", CultureInfo.InvariantCulture)} s",
            CostUsd is { } c ? $"Model cost: ${c.ToString("F4", CultureInfo.InvariantCulture)} ({Provider}, {Model})" : $"Model: {Provider}, {Model}"
        };
        if (DeclinedConfirmations > 0) parts.Add($"Declined confirmations: {DeclinedConfirmations}");
        if (!string.IsNullOrWhiteSpace(Reply)) parts.Add($"Reply: {Reply}");
        if (!string.IsNullOrWhiteSpace(Detail)) parts.Add($"Detail: {Detail}");
        if (!string.IsNullOrWhiteSpace(LogPath)) parts.Add($"Log: {LogPath}");
        return string.Join(Environment.NewLine, parts);
    }
}

/// <summary>
/// Runs one instruction end to end with the normal agent loop and no UI: no onboarding, no wake word,
/// no microphone. Settings and memory live in a fresh temporary folder so the run never reads or changes
/// the user's own settings, and the key stays in memory. Every confirmation is declined and logged.
/// </summary>
public static class HeadlessTaskRunner
{
    public static async Task<HeadlessRunReport> RunAsync(
        HeadlessRunOptions options,
        HeadlessProviderConfig provider,
        HeadlessPlatform platform,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(platform);

        var sw = Stopwatch.StartNew();
        string workDir = Path.Combine(Path.GetTempPath(), $"benson-run-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        string settingsPath = Path.Combine(workDir, "settings.json");
        string eventsLog = Path.Combine(workDir, "events.log");

        var secrets = new InMemorySecretStore();
        if (provider.ApiKey.Length > 0)
            secrets.Save(provider.ApiKey, provider.Account);

        var state = new AppState(secrets, earlybirdAvailable: false, settingsPath: settingsPath, eventsLogPath: eventsLog);
        ApplyHeadlessSettings(state, provider);
        state.RefreshSecretStatus();
        string modelLabel = ResolvedModel(state, provider);

        var safety = new SafetyGate();
        var journal = new ActionJournal();
        var memory = new JarvisMemoryStore(Path.Combine(workDir, "memory.md"));
        var cues = new SilentSoundCuePlayer();
        var tts = new SilentTtsPlayer();
        var parakeet = new UnavailableParakeetStt();
        var overlay = new HeadlessOverlayHost();
        var watcher = new LocalWatcherManager(state, platform.Vision, cues);
        var guide = new GuideModeController(state, platform.Vision, cues, overlay);

        using var orchestrator = new JarvisOrchestrator(
            state,
            secrets,
            safety,
            journal,
            memory,
            watcher,
            guide,
            platform.Accessibility,
            platform.Input,
            platform.Vision,
            platform.Recorder ?? new UnavailableScreenRecorder(),
            platform.Tools,
            parakeet,
            EarlybirdLocalStt.Shared,
            tts,
            cues,
            overlay,
            consumeLatestWav: () => null,
            resetSttForConfirmation: () => { },
            markEmergencyStop: () => { },
            resetOpenSessionTimer: () => { },
            forceSleepStt: () => { },
            setMicMuted: _ => { },
            setBargeIn: _ => false)
        {
            TurnLimitOverride = options.MaxTurns,
            WindowTextReader = platform.WindowTextReader
        };

        var finished = new TaskCompletionSource<TaskRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lastReply = null;
        int declinedLogged = 0;

        void OnStateChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AppState.PendingConfirmation):
                    if (state.PendingConfirmation is { } pending)
                    {
                        Interlocked.Increment(ref declinedLogged);
                        string summary = PrivacyRedactor.RedactText(pending.Summary);
                        log?.Invoke($"Declined a step that needs confirmation: {summary}");
                        state.AppendLog($"Headless run declined confirmation: {summary}");
                        // Resolve off the property-change callback so the gate is never re-entered mid-update.
                        _ = Task.Run(() => safety.ResolveConfirmation(false, false, p => state.PendingConfirmation = p));
                    }
                    break;
                case nameof(AppState.ReplyText):
                    if (!string.IsNullOrWhiteSpace(state.ReplyText) && !state.IsReplyStreaming)
                        lastReply = state.ReplyText;
                    break;
                case nameof(AppState.IsReplyStreaming):
                    if (!state.IsReplyStreaming && !string.IsNullOrWhiteSpace(state.ReplyText))
                        lastReply = state.ReplyText;
                    break;
            }
        }

        void OnFinished(TaskRunSummary summary) => finished.TrySetResult(summary);

        state.PropertyChanged += OnStateChanged;
        orchestrator.TaskFinished += OnFinished;
        string status;
        TaskRunSummary? result = null;
        string? detail = null;
        try
        {
            log?.Invoke($"Running with {provider.Provider.ToWireValue()} ({modelLabel}), turn budget {TurnBudgetPolicy.InitialLimit(options.MaxTurns)}.");
            orchestrator.HandleUserCommand(options.Instruction, fromOpenSession: false);

            if (!orchestrator.HasRunningTask && !finished.Task.IsCompleted)
            {
                status = "ignored";
                detail = "The instruction was not run (it reads as a sleep, resume or noise command).";
            }
            else
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
                try
                {
                    result = await finished.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    status = HeadlessRunReport.StatusFor(result.Outcome);
                    detail = result.Detail;
                }
                catch (OperationCanceledException)
                {
                    orchestrator.EmergencyStop();
                    try { result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch { }
                    status = ct.IsCancellationRequested ? "cancelled" : "timeout";
                    detail = ct.IsCancellationRequested ? "Cancelled." : $"Stopped after {options.TimeoutSeconds} s.";
                }
            }
        }
        finally
        {
            orchestrator.TaskFinished -= OnFinished;
            state.PropertyChanged -= OnStateChanged;
            try { watcher.StopWatcher(silent: true); } catch { }
            try { guide.Stop(completed: false); } catch { }
            try { state.FlushLogNow(); } catch { }
        }

        var usage = state.UsageStats;
        string? reply = lastReply ?? state.ReplyText;
        if (reply is not null)
        {
            reply = PrivacyRedactor.RedactText(reply).Trim();
            if (reply.Length > 2000) reply = reply[..2000];
            if (reply.Length == 0) reply = null;
        }

        try { watcher.Dispose(); } catch { }
        try { guide.Dispose(); } catch { }

        return new HeadlessRunReport(
            Status: status,
            Turns: result?.Turns ?? 0,
            Actions: result?.Actions ?? 0,
            ElapsedSeconds: sw.Elapsed.TotalSeconds,
            CostUsd: usage.TotalEstimatedUsd > 0 || usage.TotalInputTokens > 0 ? usage.TotalEstimatedUsd : null,
            InputTokens: usage.TotalInputTokens + usage.TotalCachedReadTokens,
            OutputTokens: usage.TotalOutputTokens,
            DeclinedConfirmations: Math.Max(result?.DeclinedConfirmations ?? 0, Volatile.Read(ref declinedLogged)),
            HandledLocally: result?.HandledLocally ?? false,
            Provider: provider.Provider.ToWireValue(),
            Model: modelLabel,
            Reply: reply,
            Detail: detail is null ? null : PrivacyRedactor.RedactText(detail),
            LogPath: File.Exists(eventsLog) ? eventsLog : null);
    }

    /// <summary>Fresh settings for a run: no listening, no sounds or voice, confirmations on (and then declined).</summary>
    public static void ApplyHeadlessSettings(AppState state, HeadlessProviderConfig provider)
    {
        state.HasCompletedOnboarding = true;
        state.ListeningEnabled = false;
        state.VoiceReplyChoice = DarianVoiceChoice.Off;
        state.EnableChimes = false;
        state.RequireVoiceConfirmation = true;
        state.ProviderChoice = provider.Provider;

        if (provider.Model is { } model)
        {
            switch (provider.Provider)
            {
                case LLMProviderChoice.Anthropic:
                    state.AnthropicFastModel = model;
                    state.AnthropicDeepModel = model;
                    break;
                case LLMProviderChoice.OpenAI:
                    state.OpenAIFastModel = model;
                    state.OpenAIVisionModel = model;
                    state.OpenAIDeepModel = model;
                    break;
                case LLMProviderChoice.OpenRouter:
                    state.OpenRouterModelId = model;
                    break;
                case LLMProviderChoice.Custom:
                    state.CustomModelId = model;
                    break;
            }
        }
        if (provider.Provider == LLMProviderChoice.Custom && provider.BaseUrl is { } url)
            state.CustomBaseUrl = url;
    }

    public static string ResolvedModel(AppState state, HeadlessProviderConfig provider) => provider.Provider switch
    {
        LLMProviderChoice.OpenAI => state.OpenAIFastModel,
        LLMProviderChoice.OpenRouter => state.OpenRouterModelId,
        LLMProviderChoice.Custom => state.CustomModelId,
        _ => state.AnthropicFastModel
    };
}
