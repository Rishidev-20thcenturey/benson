using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AppLifecyclePolicyTests
{
    [Test]
    public void KeyboardAbortPolicy_IgnoresIdleStatesAndActsOnAnyActiveState()
    {
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping)), Is.False);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Error)), Is.False);

        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Listening)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Thinking)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Acting)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Confirming)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Paused)), Is.True);

        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, HasRunningTask: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, HasPendingConfirmation: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, IsSpeaking: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, IsCommandBarVisible: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, IsGuideActive: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, IsRecording: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, IsReplyStreaming: true)), Is.True);
        Assert.That(KeyboardAbortPolicy.ShouldAct(new KeyboardAbortActivity(JarvisPhase.Sleeping, IsPausedByUserTakeover: true)), Is.True);
    }

    [Test]
    public void LockScreenListeningPolicy_PausesOnLockAndRetriesUnlockWhileStillLocked()
    {
        var disabled = LockScreenListeningPolicy.EvaluatePause(
            pauseListeningWhenLocked: false, isAlreadyPausedForLock: false, isWakeCaptureRunning: true, isSessionAwake: true, reason: "lock");
        Assert.That(disabled.ShouldPause, Is.False);

        var pause = LockScreenListeningPolicy.EvaluatePause(
            pauseListeningWhenLocked: true, isAlreadyPausedForLock: false, isWakeCaptureRunning: true, isSessionAwake: true, reason: "workstation locked");
        Assert.That(pause.ShouldPause, Is.True);
        Assert.That(pause.ShouldClearSessionAwake, Is.True);
        Assert.That(pause.ShouldStopListening, Is.True);
        Assert.That(pause.RememberWasListening, Is.True);
        Assert.That(pause.LogMessage, Is.EqualTo("Listening paused (workstation locked)"));

        // Still locked right after unlock event -> schedules retry.
        var stillLocked = LockScreenListeningPolicy.EvaluateResume(
            isPausedForLock: true, isScreenStillLocked: true, retryIfStillLocked: true,
            wasListeningBeforeLock: true, isWakeListeningEnabled: true, isWakeCaptureRunning: false);
        Assert.That(stillLocked.ShouldResumeNow, Is.False);
        Assert.That(stillLocked.ShouldScheduleRetry, Is.True);

        // Unlocked and was listening before lock -> resumes and restarts listener.
        var resumed = LockScreenListeningPolicy.EvaluateResume(
            isPausedForLock: true, isScreenStillLocked: false, retryIfStillLocked: false,
            wasListeningBeforeLock: true, isWakeListeningEnabled: true, isWakeCaptureRunning: false);
        Assert.That(resumed.ShouldResumeNow, Is.True);
        Assert.That(resumed.ShouldRestartListening, Is.True);
        Assert.That(resumed.ShouldClearPausedFlag, Is.True);
        Assert.That(LockScreenListeningPolicy.UnlockRetryDelaysMs, Is.EqualTo(new[] { 250, 750 }));

        // ListeningPersistencePolicy.
        var settings = new AppSettings { ListeningEnabled = false };
        Assert.That(ListeningPersistencePolicy.ResolveInitialListeningEnabled(settings), Is.False);
        Assert.That(ListeningPersistencePolicy.ShouldRunWakeListener(true, isPausedForLock: false, hasMicrophonePermission: true), Is.True);
        Assert.That(ListeningPersistencePolicy.ShouldRunWakeListener(true, isPausedForLock: true, hasMicrophonePermission: true), Is.False);
    }

    [Test]
    public void StageTimingRecorder_TracksStagesSummaryLinesAndPercentiles()
    {
        double fakeSeconds = 100.0;
        var recorder = new StageTimingRecorder(persistPath: null, nowSeconds: () => fakeSeconds);

        recorder.BeginTurn("wake", wordCount: 4, silenceMsAlreadyElapsed: 200);
        fakeSeconds += 0.25;
        recorder.Mark(TimingStage.Commit);
        fakeSeconds += 0.15;
        recorder.Mark(TimingStage.SttDone, backend: "Parakeet");
        // Marking a stage before Dispatch does not record FirstToken.
        recorder.Mark(TimingStage.FirstToken);
        Assert.That(recorder.HasDispatchedTurn, Is.False);

        fakeSeconds += 0.05;
        recorder.Mark(TimingStage.Dispatch);
        Assert.That(recorder.HasDispatchedTurn, Is.True);

        fakeSeconds += 0.55;
        recorder.Mark(TimingStage.FirstToken);
        fakeSeconds += 0.20;
        recorder.Mark(TimingStage.FirstAction);
        fakeSeconds += 1.00;

        var finished = recorder.FinishTurn();
        Assert.That(finished, Is.Not.Null);
        Assert.That(finished!.CommitMs, Is.EqualTo(450));
        Assert.That(finished.SttDoneMs, Is.EqualTo(600));
        Assert.That(finished.FirstTokenMs, Is.EqualTo(1200));
        Assert.That(finished.FirstActionMs, Is.EqualTo(1400));
        Assert.That(finished.DoneMs, Is.EqualTo(2400));
        Assert.That(finished.SttBackend, Is.EqualTo("Parakeet"));

        var line = StageTimingRecorder.SummaryLine(finished);
        Assert.That(line, Does.Contain("wake 4w:"));
        Assert.That(line, Does.Contain("commit 450 ms"));
        Assert.That(line, Does.Contain("STT 600 ms (Parakeet)"));
        Assert.That(line, Does.Contain("first token 1.2 s"));
        Assert.That(line, Does.Contain("done 2.4 s"));

        var pct = StageTimingRecorder.Percentiles(recorder.Recent(), TimingStage.Done);
        Assert.That(pct, Is.Not.Null);
        Assert.That(pct!.Value.P50, Is.EqualTo(2400));

        recorder.BeginTurn("typed", wordCount: 2);
        recorder.DiscardActiveTurn();
        Assert.That(recorder.FinishTurn(), Is.Null);
    }

    [Test]
    public void DiagnosticsReportShortAnswerAndEffortHelpers_RedactSpeechAndSecrets()
    {
        Assert.That(
            DiagnosticsReport.RedactLogLine("[12:34:56] User: send my bank details to Alice"),
            Is.EqualTo("[12:34:56] User: [6 words]"));
        Assert.That(
            DiagnosticsReport.RedactLogLine("Benson: Sure thing"),
            Is.EqualTo("Benson: [2 words]"));
        Assert.That(
            DiagnosticsReport.RedactLogLine("STT (Parakeet, clipped 'hey benson'): open settings"),
            Is.EqualTo("STT (Parakeet, clipped [text]): [2 words]"));
        Assert.That(
            DiagnosticsReport.RedactLogLine("Auth failed with key sk-ant-api03-1234567890abcdef1234"),
            Does.Contain("[REDACTED_SECRET]").And.Not.Contain("sk-ant-api03"));

        var snapshot = new DiagnosticsSnapshot(
            AppVersion: "0.5.8",
            Build: "100",
            OsVersion: "Windows 11",
            Settings: [("Provider", "Anthropic")],
            Models: [("Fast", "claude-sonnet-4-6")],
            Permissions: [("Mic", "Granted")],
            Timings: [],
            LastError: "Bad key sk-ant-api03-1234567890abcdef1234",
            RecentLog: ["User: confidential message here"]);
        var rendered = DiagnosticsReport.Render(snapshot);
        Assert.That(rendered, Does.Contain("Benson Diagnostics"));
        Assert.That(rendered, Does.Not.Contain("confidential message"));
        Assert.That(rendered, Does.Not.Contain("sk-ant-api03"));
        Assert.That(rendered, Does.Contain("User: [3 words]"));

        // ShortAnswerPolicy ignores '?' inside URLs.
        Assert.That(ShortAnswerPolicy.ReplyInvitesAnswer("Opened https://example.com/search?q=weather"), Is.False);
        Assert.That(ShortAnswerPolicy.ReplyInvitesAnswer("Which tab should I close?"), Is.True);

        // SimpleEffortLevel mapping.
        Assert.That(SimpleEffortLevel.Fast.ToReasoningEffort(), Is.EqualTo(ReasoningEffortLevel.Lowest));
        Assert.That(SimpleEffortLevel.Balanced.ToReasoningEffort(), Is.EqualTo(ReasoningEffortLevel.Medium));
        Assert.That(SimpleEffortLevel.Thorough.ToReasoningEffort(), Is.EqualTo(ReasoningEffortLevel.High));
        Assert.That(SimpleEffortLevelExtensions.FromReasoningEffort(ReasoningEffortLevel.Max), Is.EqualTo(SimpleEffortLevel.Thorough));

        // ProviderReadinessSummary, NeedsSetup, TrayTooltip, TrayAccessibilityLabel.
        Assert.That(
            DiagnosticsReport.ProviderReadinessSummary(LLMProviderChoice.OpenRouter, false, false, true, false, "anthropic/claude-sonnet-4", null, null),
            Is.EqualTo("ready (anthropic/claude-sonnet-4)"));
        Assert.That(
            DiagnosticsReport.ProviderReadinessSummary(LLMProviderChoice.Custom, false, false, false, false, null, "http://127.0.0.1:11434/v1", "llama3"),
            Is.EqualTo("ready (llama3)"));
        Assert.That(
            DiagnosticsReport.NeedsSetup(LLMProviderChoice.Custom, false, false, false, false, "http://127.0.0.1:11434/v1", "llama3"),
            Is.False);

        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var tip = DiagnosticsReport.TrayTooltip(null, null, "Timeout", now.AddMinutes(-5), "v0.5.9", pausedForLock: false, openMicActive: true, now: now);
        Assert.That(tip, Does.Contain("Listening for follow-ups without the wake word"));
        Assert.That(tip, Does.Contain("Last problem (5 min ago): Timeout"));
        Assert.That(tip, Does.Contain("Update available: v0.5.9"));
        Assert.That(DiagnosticsReport.TrayAccessibilityLabel(JarvisPhase.Paused, listening: true), Is.EqualTo("Benson, paused"));
    }
}
