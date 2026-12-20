using Benson.Core.Brain;
using Benson.Core.Models;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreIgnoreTests
{
    [Test]
    public void IgnorePolicy_HonorsOnlyOpenMicTurnOneSideTalkNeverAfterActionsRan()
    {
        // Background side talk on open-mic turn 1 can be ignored.
        Assert.That(
            IgnorePolicy.ShouldHonorIgnore(
                planIgnore: true,
                fromOpenSession: true,
                turn: 1,
                untrustedOrigin: false,
                command: "oh man that coffee is hot",
                wakeWord: "Benson",
                engagedRecently: false,
                actionsAlreadyRan: false),
            Is.True);

        // Audit fix: NEVER honor ignore once actions already ran!
        Assert.That(
            IgnorePolicy.ShouldHonorIgnore(
                planIgnore: true,
                fromOpenSession: true,
                turn: 1,
                untrustedOrigin: false,
                command: "oh man that coffee is hot",
                wakeWord: "Benson",
                engagedRecently: false,
                actionsAlreadyRan: true),
            Is.False);

        // Wake-word / typed turn (not open session) is never ignored.
        Assert.That(
            IgnorePolicy.ShouldHonorIgnore(
                planIgnore: true,
                fromOpenSession: false,
                turn: 1,
                untrustedOrigin: false,
                command: "oh man that coffee is hot",
                wakeWord: "Benson",
                engagedRecently: false),
            Is.False);

        // Turn >= 2 is never ignored.
        Assert.That(
            IgnorePolicy.ShouldHonorIgnore(
                planIgnore: true,
                fromOpenSession: true,
                turn: 2,
                untrustedOrigin: false,
                command: "oh man that coffee is hot",
                wakeWord: "Benson",
                engagedRecently: false),
            Is.False);

        // Untrusted origin (scheduled/watcher) is never ignored.
        Assert.That(
            IgnorePolicy.ShouldHonorIgnore(
                planIgnore: true,
                fromOpenSession: true,
                turn: 1,
                untrustedOrigin: true,
                command: "oh man that coffee is hot",
                wakeWord: "Benson",
                engagedRecently: false),
            Is.False);

        // Recent engagement window blocks ignore.
        Assert.That(
            IgnorePolicy.ShouldHonorIgnore(
                planIgnore: true,
                fromOpenSession: true,
                turn: 1,
                untrustedOrigin: false,
                command: "the second one",
                wakeWord: "Benson",
                engagedRecently: true),
            Is.False);
    }

    [Test]
    public void IgnorePolicy_DirectlyAddressesBenson_HandlesHoldMultiWordWakeWordAndHypotheticals()
    {
        Assert.That(IgnorePolicy.IsHoldInstruction("hold on, let me explain"), Is.True);
        Assert.That(IgnorePolicy.IsHoldInstruction("wait a second"), Is.True);
        Assert.That(IgnorePolicy.IsHoldInstruction("hold up"), Is.True);
        Assert.That(IgnorePolicy.IsHoldInstruction("if I say wait a second it pauses"), Is.False);

        Assert.That(IgnorePolicy.DirectlyAddressesBenson("can you open Notepad", "Benson"), Is.True);
        Assert.That(IgnorePolicy.DirectlyAddressesBenson("hey Friday open Chrome", "Friday"), Is.True);
        Assert.That(IgnorePolicy.DirectlyAddressesBenson("ok hey computer open Chrome", "Hey Computer"), Is.True);
        Assert.That(IgnorePolicy.DirectlyAddressesBenson("open Chrome hey computer", "Hey Computer"), Is.True);
        Assert.That(IgnorePolicy.DirectlyAddressesBenson("if I say hey Benson it wakes up", "Benson"), Is.False);
        Assert.That(IgnorePolicy.DirectlyAddressesBenson("that meeting went well", "Benson"), Is.False);

        Assert.That(IgnorePolicy.AssistantInvitedAReply("Want me to keep going?"), Is.True);
        Assert.That(IgnorePolicy.AssistantInvitedAReply("Standing by whenever you are ready."), Is.True);
        Assert.That(IgnorePolicy.AssistantInvitedAReply("Opened Notepad."), Is.False);
    }

    [Test]
    public void IdleTurnPolicy_DistinguishesImmediateEndFromMidTaskRecoveryAndObserveStreaks()
    {
        var silentEmpty = new ModelPlanResponse { Done = false, Actions = [] };
        Assert.That(IdleTurnPolicy.IsIdlePlan(silentEmpty), Is.True);
        Assert.That(IdleTurnPolicy.IdlePlanEndsTaskNow(silentEmpty, taskHasActed: false), Is.True);
        // Mid-task empty silent plan recovers via observe-only streak instead of quitting immediately.
        Assert.That(IdleTurnPolicy.IdlePlanEndsTaskNow(silentEmpty, taskHasActed: true), Is.False);

        var spokenEmpty = new ModelPlanResponse { Done = false, Say = "I am ready.", Actions = [] };
        Assert.That(IdleTurnPolicy.IdlePlanEndsTaskNow(spokenEmpty, taskHasActed: true), Is.True);

        var ignoredEmpty = new ModelPlanResponse { Done = false, Ignore = true, Actions = [] };
        Assert.That(IdleTurnPolicy.IsIdlePlan(ignoredEmpty), Is.True);
        Assert.That(IdleTurnPolicy.IdlePlanEndsTaskNow(ignoredEmpty, taskHasActed: true), Is.True);

        var needShot = new ModelPlanResponse { Done = false, NeedScreenshot = true, Actions = [] };
        Assert.That(IdleTurnPolicy.IsIdlePlan(needShot), Is.False);
        Assert.That(IdleTurnPolicy.IsObserveOnly(needShot), Is.True);

        var waitOnly = new ModelPlanResponse { Done = false, Actions = [new ActionStep { Op = "wait_ms", Ms = 500 }] };
        Assert.That(IdleTurnPolicy.IsObserveOnly(waitOnly), Is.True);

        Assert.That(IdleTurnPolicy.ObserveOnlyVerdict(1, planHasNoActions: true), Is.EqualTo(IdleTurnVerdict.Proceed));
        Assert.That(IdleTurnPolicy.ObserveOnlyVerdict(2, planHasNoActions: true), Is.EqualTo(IdleTurnVerdict.Hint));
        Assert.That(IdleTurnPolicy.ObserveOnlyVerdict(IdleTurnPolicy.MaxLookOnlyTurns, planHasNoActions: true), Is.EqualTo(IdleTurnVerdict.Finish));
        Assert.That(IdleTurnPolicy.ObserveOnlyVerdict(5, planHasNoActions: false), Is.EqualTo(IdleTurnVerdict.Proceed));
        Assert.That(IdleTurnPolicy.ObserveOnlyVerdict(IdleTurnPolicy.MaxWaitOnlyTurns, planHasNoActions: false), Is.EqualTo(IdleTurnVerdict.Finish));

        // Observe stalls never count as stuck (no effort escalation).
        Assert.That(IdleTurnPolicy.CountsAsStuck(repetitionRecovery: true, observeStall: true, unchangedStreak: 0, consecutiveFailedTurns: 0), Is.False);
        Assert.That(IdleTurnPolicy.CountsAsStuck(repetitionRecovery: true, observeStall: false, unchangedStreak: 0, consecutiveFailedTurns: 0), Is.True);
        Assert.That(IdleTurnPolicy.CountsAsStuck(repetitionRecovery: false, observeStall: false, unchangedStreak: 2, consecutiveFailedTurns: 0), Is.True);
        Assert.That(IdleTurnPolicy.CountsAsStuck(repetitionRecovery: false, observeStall: false, unchangedStreak: 0, consecutiveFailedTurns: 2), Is.True);
    }

    [Test]
    public void OpenMicActionGate_BuffersUntilReleasedAndDropsOnSeal()
    {
        var gate = new OpenMicActionGate(open: false);
        var step1 = new ActionStep { Op = "open_app", Target = "Notepad" };
        var step2 = new ActionStep { Op = "type_text", Text = "hi" };

        Assert.That(gate.IsOpen, Is.False);
        Assert.That(gate.Offer(step1), Is.Empty);
        Assert.That(gate.Offer(step2), Is.Empty);

        var released = gate.Release();
        Assert.That(gate.IsOpen, Is.True);
        Assert.That(released, Has.Count.EqualTo(2));
        Assert.That(released[0].Op, Is.EqualTo("open_app"));
        Assert.That(released[1].Op, Is.EqualTo("type_text"));

        var step3 = new ActionStep { Op = "key", Key = "return" };
        Assert.That(gate.Offer(step3), Has.Count.EqualTo(1));

        var sealedGate = new OpenMicActionGate(open: false);
        sealedGate.Offer(step1);
        sealedGate.Seal();
        Assert.That(sealedGate.IsSealed, Is.True);
        Assert.That(sealedGate.Release(), Is.Empty);
        Assert.That(sealedGate.Offer(step2), Is.Empty);
    }

    [Test]
    public void OpenMicSayGate_HoldsUntilReleasedHonorsAntiFlickerAndDropsOnSeal()
    {
        var gate = new OpenMicSayGate(open: false);
        Assert.That(gate.Offer("Here is the answer to your question right away."), Is.Null);
        Assert.That(gate.DidPublish, Is.False);

        var released = gate.Release();
        Assert.That(released, Is.EqualTo("Here is the answer to your question right away."));
        Assert.That(gate.DidPublish, Is.True);

        var next = gate.Offer(" More detail.");
        Assert.That(next, Is.EqualTo("Here is the answer to your question right away. More detail."));

        // Short trivial phrase stays held by anti-flicker even when released.
        var shortGate = new OpenMicSayGate(open: false);
        shortGate.Offer("Done");
        Assert.That(shortGate.Release(), Is.Null);
        Assert.That(shortGate.DidPublish, Is.False);

        // Seal drops buffered text and suppresses further deltas.
        var sealedGate = new OpenMicSayGate(open: false);
        sealedGate.Offer("Background talk should never appear on screen.");
        sealedGate.Seal();
        Assert.That(sealedGate.IsSealed, Is.True);
        Assert.That(sealedGate.BufferedText, Is.Empty);
        Assert.That(sealedGate.Release(), Is.Null);
        Assert.That(sealedGate.Offer("More text after seal."), Is.Null);
    }
}
