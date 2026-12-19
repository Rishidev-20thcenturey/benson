using System.Text.RegularExpressions;
using Benson.Core.Models;

namespace Benson.Core.State;

/// <summary>
/// Activity snapshot consulted by <see cref="KeyboardAbortPolicy"/> to decide whether Esc twice or
/// an abort hotkey should do anything. Pressing Esc twice while Benson is idle must remain a silent no-op.
/// </summary>
public sealed record KeyboardAbortActivity(
    JarvisPhase Phase,
    bool HasRunningTask = false,
    bool HasPendingConfirmation = false,
    bool IsSpeaking = false,
    bool IsCommandBarVisible = false,
    bool IsGuideActive = false,
    bool IsRecording = false,
    bool IsReplyStreaming = false,
    bool IsPausedByUserTakeover = false);

public static class KeyboardAbortPolicy
{
    public static bool ShouldAct(KeyboardAbortActivity activity)
    {
        if (activity is null)
            return false;

        if (activity.HasRunningTask
            || activity.HasPendingConfirmation
            || activity.IsSpeaking
            || activity.IsCommandBarVisible
            || activity.IsGuideActive
            || activity.IsRecording
            || activity.IsReplyStreaming
            || activity.IsPausedByUserTakeover)
        {
            return true;
        }

        return activity.Phase switch
        {
            JarvisPhase.Listening or JarvisPhase.Thinking or JarvisPhase.Acting or JarvisPhase.Confirming or JarvisPhase.Paused => true,
            JarvisPhase.Sleeping or JarvisPhase.Error => false,
            _ => false
        };
    }
}

public sealed record LockPauseDecision(
    bool ShouldPause,
    bool ShouldClearSessionAwake,
    bool ShouldStopListening,
    bool RememberWasListening,
    string? LogMessage);

public sealed record LockResumeDecision(
    bool ShouldResumeNow,
    bool ShouldScheduleRetry,
    bool ShouldRestartListening,
    bool ShouldClearPausedFlag,
    string? LogMessage);

/// <summary>
/// Pure lock-screen / display-sleep listening pause and unlock-resume state machine.
/// Keeps Benson from listening while the PC is locked or asleep, and safely handles unlock notifications
/// that arrive slightly before OS lock state clears.
/// </summary>
public static class LockScreenListeningPolicy
{
    public static readonly int[] UnlockRetryDelaysMs = [250, 750];

    public static LockPauseDecision EvaluatePause(
        bool pauseListeningWhenLocked,
        bool isAlreadyPausedForLock,
        bool isWakeCaptureRunning,
        bool isSessionAwake,
        string reason)
    {
        if (!pauseListeningWhenLocked || isAlreadyPausedForLock)
        {
            return new LockPauseDecision(
                ShouldPause: false,
                ShouldClearSessionAwake: false,
                ShouldStopListening: false,
                RememberWasListening: false,
                LogMessage: null);
        }

        var cleanReason = string.IsNullOrWhiteSpace(reason) ? "screen locked" : reason.Trim();
        return new LockPauseDecision(
            ShouldPause: true,
            ShouldClearSessionAwake: isSessionAwake,
            ShouldStopListening: isWakeCaptureRunning,
            RememberWasListening: isWakeCaptureRunning,
            LogMessage: $"Listening paused ({cleanReason})");
    }

    public static LockResumeDecision EvaluateResume(
        bool isPausedForLock,
        bool isScreenStillLocked,
        bool retryIfStillLocked,
        bool wasListeningBeforeLock,
        bool isWakeListeningEnabled,
        bool isWakeCaptureRunning)
    {
        if (!isPausedForLock)
        {
            return new LockResumeDecision(
                ShouldResumeNow: false,
                ShouldScheduleRetry: false,
                ShouldRestartListening: false,
                ShouldClearPausedFlag: false,
                LogMessage: null);
        }

        if (isScreenStillLocked)
        {
            return new LockResumeDecision(
                ShouldResumeNow: false,
                ShouldScheduleRetry: retryIfStillLocked,
                ShouldRestartListening: false,
                ShouldClearPausedFlag: false,
                LogMessage: null);
        }

        bool restart = wasListeningBeforeLock && isWakeListeningEnabled && !isWakeCaptureRunning;
        return new LockResumeDecision(
            ShouldResumeNow: true,
            ShouldScheduleRetry: false,
            ShouldRestartListening: restart,
            ShouldClearPausedFlag: true,
            LogMessage: "Listening resumed");
    }
}

/// <summary>
/// Pure helpers for persisting and restoring the master listening toggle across restarts.
/// </summary>
public static class ListeningPersistencePolicy
{
    public static bool ResolveInitialListeningEnabled(AppSettings? settings) =>
        settings?.ListeningEnabled ?? true;

    public static bool ShouldRunWakeListener(
        bool persistedListeningEnabled,
        bool isPausedForLock,
        bool hasMicrophonePermission) =>
        persistedListeningEnabled && !isPausedForLock && hasMicrophonePermission;
}

public static class ShortAnswerPolicy
{
    private static readonly Regex UrlRegex = new(
        @"https?://[^\s\)\]\>""']+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// True when a reply asks the user a real question, ignoring <c>?</c> inside HTTP(S) URL query strings.
    /// </summary>
    public static bool ReplyInvitesAnswer(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return false;

        string withoutUrls;
        try
        {
            withoutUrls = UrlRegex.Replace(trimmed, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            withoutUrls = trimmed;
        }

        return withoutUrls.Contains('?');
    }
}
