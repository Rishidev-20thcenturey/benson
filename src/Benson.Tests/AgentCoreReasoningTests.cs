using Benson.Core.Brain;
using Benson.Core.Models;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreReasoningTests
{
    [Test]
    public void ModelCapabilitiesAndEffortRules_MatchClaude5AndLegacyFamilies()
    {
        Assert.That(TurnReasoningPolicy.RejectsForcedToolChoice("claude-sonnet-5-5-20260701"), Is.True);
        Assert.That(TurnReasoningPolicy.RejectsForcedToolChoice("claude-opus-5.5"), Is.True);
        Assert.That(TurnReasoningPolicy.RejectsForcedToolChoice("claude-sonnet-4-6"), Is.False);

        Assert.That(TurnReasoningPolicy.SupportsPerMessageEffort("claude-haiku-5-5"), Is.True);
        Assert.That(TurnReasoningPolicy.SupportsPerMessageEffort("claude-sonnet-5-5"), Is.True);
        Assert.That(TurnReasoningPolicy.SupportsPerMessageEffort("claude-opus-5"), Is.True);
        Assert.That(TurnReasoningPolicy.SupportsPerMessageEffort("claude-opus-4-6"), Is.False);

        Assert.That(TurnReasoningPolicy.EffortRank("low"), Is.EqualTo(0));
        Assert.That(TurnReasoningPolicy.EffortRank("medium"), Is.EqualTo(1));
        Assert.That(TurnReasoningPolicy.EffortRank("high"), Is.EqualTo(2));
        Assert.That(TurnReasoningPolicy.EffortRank("xhigh"), Is.EqualTo(3));
        Assert.That(TurnReasoningPolicy.EffortRank("max"), Is.EqualTo(4));

        Assert.That(TurnReasoningPolicy.EffortAllowsThinking("low"), Is.False);
        Assert.That(TurnReasoningPolicy.EffortAllowsThinking("medium"), Is.True);
        Assert.That(TurnReasoningPolicy.EffortAllowsThinking("high"), Is.True);

        Assert.That(TurnReasoningPolicy.ShouldUseAutoToolChoice("claude-sonnet-4-6", "low"), Is.False);
        Assert.That(TurnReasoningPolicy.ShouldUseAutoToolChoice("claude-sonnet-4-6", "medium"), Is.True);
        Assert.That(TurnReasoningPolicy.ShouldUseAutoToolChoice("claude-sonnet-5-5", "low"), Is.True);
        Assert.That(TurnReasoningPolicy.ShouldUseAutoToolChoice("claude-sonnet-4-6", "low", serverWebSearch: true), Is.True);
        Assert.That(TurnReasoningPolicy.ShouldUseAutoToolChoice("claude-sonnet-4-6", "low", forcedAuto: true), Is.True);
    }

    [Test]
    public void AnthropicMaxTokens_ScalesForThinkingBudgets()
    {
        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("low", thinkingPossible: false), Is.EqualTo(2048));
        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("medium", thinkingPossible: false), Is.EqualTo(2048));
        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("high", thinkingPossible: false), Is.EqualTo(4096));

        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("low", thinkingPossible: true), Is.EqualTo(4096));
        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("medium", thinkingPossible: true), Is.EqualTo(8192));
        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("high", thinkingPossible: true), Is.EqualTo(16384));
        Assert.That(TurnReasoningPolicy.AnthropicMaxTokens("max", thinkingPossible: true), Is.EqualTo(32000));
    }

    [Test]
    public void ApplyEffortMarker_PreservesPrefixCacheAndTracksEffectiveEffort()
    {
        var messages = new List<ConversationMessage>
        {
            new(ConversationRole.User, "USER COMMAND: Open Excel"),
            new(ConversationRole.Assistant, "Ran: open_app Excel"),
            new(ConversationRole.User, "OBSERVATION AFTER TURN 1:")
        };

        // Matches baseEffort ("low"): no marker needed.
        Assert.That(TurnReasoningPolicy.ApplyEffortMarker(messages, baseEffort: "low", desired: "low"), Is.False);
        Assert.That(messages[2].EffortMarker, Is.Null);
        Assert.That(TurnReasoningPolicy.EffortInEffect(messages, "low"), Is.EqualTo("low"));

        // Bump to "high" marks ONLY the last user message.
        Assert.That(TurnReasoningPolicy.ApplyEffortMarker(messages, baseEffort: "low", desired: "high"), Is.True);
        Assert.That(messages[0].EffortMarker, Is.Null);
        Assert.That(messages[2].EffortMarker, Is.EqualTo("high"));
        Assert.That(TurnReasoningPolicy.EffortInEffect(messages, "low"), Is.EqualTo("high"));

        // Later turn staying at "high" adds no redundant marker and never alters earlier messages.
        messages.Add(new ConversationMessage(ConversationRole.Assistant, "Ran: click"));
        messages.Add(new ConversationMessage(ConversationRole.User, "OBSERVATION AFTER TURN 2:"));
        Assert.That(TurnReasoningPolicy.ApplyEffortMarker(messages, baseEffort: "low", desired: "high"), Is.False);
        Assert.That(messages[2].EffortMarker, Is.EqualTo("high"));
        Assert.That(messages[4].EffortMarker, Is.Null);
        Assert.That(TurnReasoningPolicy.EffortInEffect(messages, "low"), Is.EqualTo("high"));

        // Stepping back down to "low" sets marker on the newest user message only.
        Assert.That(TurnReasoningPolicy.ApplyEffortMarker(messages, baseEffort: "low", desired: "low"), Is.True);
        Assert.That(messages[2].EffortMarker, Is.EqualTo("high"));
        Assert.That(messages[4].EffortMarker, Is.EqualTo("low"));
        Assert.That(TurnReasoningPolicy.EffortInEffect(messages, "low"), Is.EqualTo("low"));
    }

    [Test]
    public void NudgeEscalationAndResolveTurnEffort_BehaveCorrectly()
    {
        Assert.That(TurnReasoningPolicy.ShouldNudgeForToolCall(repliedWithoutTool: true, turn: 1, nudgesSoFar: 0), Is.False);
        Assert.That(TurnReasoningPolicy.ShouldNudgeForToolCall(repliedWithoutTool: true, turn: 2, nudgesSoFar: 0), Is.True);
        Assert.That(TurnReasoningPolicy.ShouldNudgeForToolCall(repliedWithoutTool: true, turn: 2, nudgesSoFar: 1), Is.False);
        Assert.That(TurnReasoningPolicy.ShouldNudgeForToolCall(repliedWithoutTool: false, turn: 3, nudgesSoFar: 0), Is.False);

        Assert.That(TurnReasoningPolicy.ShouldRerunForEscalation(false, false, false), Is.False);
        Assert.That(TurnReasoningPolicy.ShouldRerunForEscalation(true, false, false), Is.True);
        Assert.That(TurnReasoningPolicy.ShouldRerunForEscalation(false, true, false), Is.True);
        Assert.That(TurnReasoningPolicy.ShouldRerunForEscalation(false, false, true), Is.True);

        Assert.That(
            TurnReasoningPolicy.ResolveTurnEffort(ReasoningEffortLevel.Low, isStuck: false, escalateDeep: false, autoEffortBump: true),
            Is.EqualTo(ReasoningEffortLevel.Low));
        Assert.That(
            TurnReasoningPolicy.ResolveTurnEffort(ReasoningEffortLevel.Low, isStuck: true, escalateDeep: false, autoEffortBump: true),
            Is.EqualTo(ReasoningEffortLevel.Medium));
        Assert.That(
            TurnReasoningPolicy.ResolveTurnEffort(ReasoningEffortLevel.Low, isStuck: true, escalateDeep: false, autoEffortBump: true, recoveryCount: 2),
            Is.EqualTo(ReasoningEffortLevel.High));
        Assert.That(
            TurnReasoningPolicy.ResolveTurnEffort(ReasoningEffortLevel.Low, isStuck: false, escalateDeep: true, autoEffortBump: false),
            Is.EqualTo(ReasoningEffortLevel.High));
        Assert.That(
            TurnReasoningPolicy.ResolveTurnEffort(ReasoningEffortLevel.Max, isStuck: true, escalateDeep: true, autoEffortBump: true),
            Is.EqualTo(ReasoningEffortLevel.Max));
    }
}
