using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class StatusPillPolicyTests
{
    [Test]
    public void ResolvedStatusTitle_EnforcesFixedVocabularyAndPrioritizesPauseAndError()
    {
        // Known target allowed with "Opening".
        Assert.That(
            StatusPillPolicy.ResolvedStatusTitle(
                JarvisPhase.Acting, "Opening", false, null, false, null, liveStatusTarget: "YouTube"),
            Is.EqualTo("Opening YouTube"));

        // Arbitrary transcript text is never echoed in the pill.
        Assert.That(
            StatusPillPolicy.ResolvedStatusTitle(
                JarvisPhase.Acting, "Opening my secret bank account", false, null, false, null),
            Is.EqualTo("Working"));

        // Invalid characters in target are rejected cleanly.
        Assert.That(StatusPillPolicy.SanitizedPillTarget("https://evil.test?x=1"), Is.Null);
        Assert.That(StatusPillPolicy.SanitizedPillTarget("a"), Is.Null);
        Assert.That(StatusPillPolicy.SanitizedPillTarget("Google Chrome"), Is.EqualTo("Google Chrome"));

        // Paused by user takeover owns the pill.
        Assert.That(
            StatusPillPolicy.ResolvedStatusTitle(
                JarvisPhase.Paused, "Working", false, null, false, null, pausedByUserTakeover: true),
            Is.EqualTo(PausePolicy.PausedStatusLabel));
        Assert.That(
            StatusPillPolicy.ResolvedStatusTitle(
                JarvisPhase.Sleeping, "", false, null, false, null, pausedByUserTakeover: true),
            Is.EqualTo(PausePolicy.PausedStatusLabel));

        // Error label owns the pill in Sleeping/Error phases.
        Assert.That(
            StatusPillPolicy.ResolvedStatusTitle(
                JarvisPhase.Sleeping, "", false, null, false, null, errorLabel: "API key rejected"),
            Is.EqualTo("API key rejected"));
    }

    [Test]
    public void AuditFix_ErrorAndPausedStatesAlwaysTakePriorityOverUndoChipAndOpenMicIndicator()
    {
        // Normal sleeping state with undo available shows Undo chip only.
        Assert.That(
            StatusPillPolicy.ShowsUndoChipOnly(
                JarvisPhase.Sleeping,
                canUndoLastTask: true,
                hasPendingConfirmation: false,
                isScreenRecording: false,
                recordingCountdown: null,
                isGuideActive: false,
                errorPillLabel: null,
                pausedByUserTakeover: false),
            Is.True);

        // Audit fix: Error pill ALWAYS suppresses Undo chip!
        Assert.That(
            StatusPillPolicy.ShowsUndoChipOnly(
                JarvisPhase.Sleeping,
                canUndoLastTask: true,
                hasPendingConfirmation: false,
                isScreenRecording: false,
                recordingCountdown: null,
                isGuideActive: false,
                errorPillLabel: "Connection failed",
                pausedByUserTakeover: false),
            Is.False);

        // Audit fix: Paused by user takeover ALWAYS suppresses Undo chip!
        Assert.That(
            StatusPillPolicy.ShowsUndoChipOnly(
                JarvisPhase.Sleeping,
                canUndoLastTask: true,
                hasPendingConfirmation: false,
                isScreenRecording: false,
                recordingCountdown: null,
                isGuideActive: false,
                errorPillLabel: null,
                pausedByUserTakeover: true),
            Is.False);

        // Audit fix: Error pill and user-takeover pause BOTH block open-mic indicator via HasBlockingPillContent!
        bool blockedByError = StatusPillPolicy.HasBlockingPillContent(
            JarvisPhase.Sleeping,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: null,
            canUndoLastTask: false,
            errorPillLabel: "Rate limited",
            pausedByUserTakeover: false,
            isGuideActive: false);
        Assert.That(blockedByError, Is.True);
        Assert.That(
            StatusPillPolicy.ShowsOpenMicIndicator(
                JarvisPhase.Sleeping, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false, hasOtherPillContent: blockedByError),
            Is.False);

        bool blockedByPause = StatusPillPolicy.HasBlockingPillContent(
            JarvisPhase.Sleeping,
            hasPendingConfirmation: false,
            isScreenRecording: false,
            recordingCountdown: null,
            canUndoLastTask: false,
            errorPillLabel: null,
            pausedByUserTakeover: true,
            isGuideActive: false);
        Assert.That(blockedByPause, Is.True);
        Assert.That(
            StatusPillPolicy.ShowsOpenMicIndicator(
                JarvisPhase.Sleeping, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false, hasOtherPillContent: blockedByPause),
            Is.False);

        // Open-mic indicator shows when sleeping, awake, listening, unlocked, and no blocking content.
        Assert.That(
            StatusPillPolicy.ShowsOpenMicIndicator(
                JarvisPhase.Sleeping, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: false, hasOtherPillContent: false),
            Is.True);
        Assert.That(
            StatusPillPolicy.ShowsOpenMicIndicator(
                JarvisPhase.Sleeping, isSessionAwake: true, isListeningEnabled: true, isPausedForLock: true, hasOtherPillContent: false),
            Is.False);
    }

    [Test]
    public void KnownTargetInCommand_AndPlacementGeometry_WorkAcrossMonitors()
    {
        Assert.That(StatusPillPolicy.KnownTargetInCommand("open YouTube"), Is.EqualTo("YouTube"));
        Assert.That(StatusPillPolicy.KnownTargetInCommand("please open Slack and check unread"), Is.EqualTo("Slack"));
        Assert.That(StatusPillPolicy.KnownTargetInCommand("open my secret project"), Is.Null);
        Assert.That(StatusPillPolicy.KnownTargetInCommand("if I say open YouTube it opens it"), Is.Null);

        Assert.That(StatusPillPolicy.ParsePlacement("topLeft"), Is.EqualTo(StatusPillPlacement.TopLeft));
        Assert.That(StatusPillPolicy.ParsePlacement("top_right"), Is.EqualTo(StatusPillPlacement.TopRight));
        Assert.That(StatusPillPolicy.ParsePlacement("anything"), Is.EqualTo(StatusPillPlacement.TopCenter));
        Assert.That(StatusPillPolicy.ToWireValue(StatusPillPlacement.TopLeft), Is.EqualTo("topLeft"));
        Assert.That(StatusPillPolicy.ToWireValue(StatusPillPlacement.TopCenter), Is.EqualTo("topCenter"));
        Assert.That(StatusPillPolicy.ToWireValue(StatusPillPlacement.TopRight), Is.EqualTo("topRight"));

        var primary = new RectD(0, 0, 1920, 1080);
        var secondary = new RectD(1920, 0, 2560, 1440);
        Assert.That(StatusPillPolicy.PanelOriginX(StatusPillPlacement.TopLeft, primary, 200, margin: 10), Is.EqualTo(10.0));
        Assert.That(StatusPillPolicy.PanelOriginX(StatusPillPlacement.TopCenter, primary, 200), Is.EqualTo(860.0));
        Assert.That(StatusPillPolicy.PanelOriginX(StatusPillPlacement.TopRight, primary, 200, margin: 10), Is.EqualTo(1710.0));

        Assert.That(StatusPillPolicy.PlacementForCenterX(200, primary), Is.EqualTo(StatusPillPlacement.TopLeft));
        Assert.That(StatusPillPolicy.PlacementForCenterX(960, primary), Is.EqualTo(StatusPillPlacement.TopCenter));
        Assert.That(StatusPillPolicy.PlacementForCenterX(1700, primary), Is.EqualTo(StatusPillPlacement.TopRight));

        var chosen = StatusPillPolicy.ScreenFrameInUse(new PointD(2200, 300), [primary, secondary]);
        Assert.That(chosen, Is.EqualTo(secondary));
        var fallback = StatusPillPolicy.ScreenFrameInUse(new PointD(-500, -500), [primary, secondary]);
        Assert.That(fallback, Is.EqualTo(primary));
    }
}
