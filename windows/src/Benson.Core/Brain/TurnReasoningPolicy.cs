using Benson.Core.Models;

namespace Benson.Core.Brain;

/// <summary>
/// Pure rules for reasoning effort, thinking-aware token budgets, mid-conversation effort markers,
/// and escalation reruns on Anthropic and reasoning-capable models.
/// </summary>
public static class TurnReasoningPolicy
{
    /// <summary>
    /// Beta header for per-message effort (an effort-only <c>system</c> message inside <c>messages</c>).
    /// </summary>
    public const string PerMessageEffortBeta = "mid-conversation-output-config-2026-07-01";

    public const string ToolCallNudge =
        "Your last reply was plain text with no `execute_batch` call, so nothing ran. Call `execute_batch` now: continue with actions, or set done:true and put the message for the user in `say`.";

    private static readonly string[] RejectForcedToolFamilies =
    [
        "sonnet-5-5", "sonnet-5.5",
        "opus-5-5", "opus-5.5",
        "fable-5-1", "fable-5.1", "fable-5-2", "fable-5.2",
        "mythos-5-1", "mythos-5.1", "mythos-5-2", "mythos-5.2"
    ];

    private static readonly string[] PerMessageEffortFamilies =
    [
        "haiku-5-5", "haiku-5.5",
        "sonnet-5-5", "sonnet-5.5",
        "opus-5-5", "opus-5.5",
        "fable-5-1", "fable-5.1", "fable-5-2", "fable-5.2",
        "mythos-5-1", "mythos-5.1", "mythos-5-2", "mythos-5.2"
    ];

    private static readonly string[] EffortOrder = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>
    /// Models documented to return HTTP 400 for <c>tool_choice</c> of type <c>tool</c> or <c>any</c>.
    /// </summary>
    public static bool RejectsForcedToolChoice(string? modelId)
    {
        var m = (modelId ?? string.Empty).ToLowerInvariant();
        foreach (var fam in RejectForcedToolFamilies)
        {
            if (m.Contains(fam, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Models documented to accept a per-message <c>output_config.effort</c>.
    /// </summary>
    public static bool SupportsPerMessageEffort(string? modelId)
    {
        var m = (modelId ?? string.Empty).ToLowerInvariant();
        foreach (var fam in PerMessageEffortFamilies)
        {
            if (m.Contains(fam, StringComparison.Ordinal))
                return true;
        }
        // Claude Opus 5 (Opus 5.5 is handled above; 4.x models do not support it).
        return m.EndsWith("opus-5", StringComparison.Ordinal);
    }

    public static int EffortRank(string? token)
    {
        var low = (token ?? string.Empty).Trim().ToLowerInvariant();
        for (int i = 0; i < EffortOrder.Length; i++)
        {
            if (EffortOrder[i] == low)
                return i;
        }
        return 0;
    }

    /// <summary>
    /// Effort levels where a forced tool call would throw away thinking the user asked for (Medium and up).
    /// Low stays forced: that is the fast routine path.
    /// </summary>
    public static bool EffortAllowsThinking(string? token) =>
        EffortRank(token) >= EffortRank("medium");

    /// <summary>
    /// Whether the request should use <c>tool_choice: auto</c> instead of a forced <c>execute_batch</c> call.
    /// </summary>
    public static bool ShouldUseAutoToolChoice(
        string? modelId,
        string? effectiveEffortToken,
        bool forcedAuto = false,
        bool serverWebSearch = false) =>
        forcedAuto
        || serverWebSearch
        || RejectsForcedToolChoice(modelId)
        || EffortAllowsThinking(effectiveEffortToken);

    /// <summary>
    /// <c>max_tokens</c> for one Anthropic request. Thinking counts toward the limit, so a turn where thinking
    /// can run gets room for it; forced-tool turns never think and keep the small fast budget.
    /// </summary>
    public static int AnthropicMaxTokens(string? effort, bool thinkingPossible)
    {
        int rank = EffortRank(effort);
        if (!thinkingPossible)
            return rank >= EffortRank("high") ? 4096 : 2048;

        return rank switch
        {
            0 => 4096,
            1 => 8192,
            2 => 16384,
            _ => 32000
        };
    }

    /// <summary>
    /// The effort level a reply to the last message would run at: the latest marker, or the top-level value.
    /// </summary>
    public static string EffortInEffect(IReadOnlyList<ConversationMessage> messages, string baseEffort)
    {
        if (messages is not null)
        {
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                var msg = messages[i];
                if (msg.Role == ConversationRole.User && !string.IsNullOrEmpty(msg.EffortMarker))
                    return msg.EffortMarker;
            }
        }
        return baseEffort;
    }

    /// <summary>
    /// Marks the last user message so the reply to it runs at <paramref name="desired"/>, or clears its marker
    /// when the level already in effect matches. Earlier messages are never touched so the cached prefix stays identical.
    /// Returns true when a marker was set.
    /// </summary>
    public static bool ApplyEffortMarker(
        IList<ConversationMessage> messages,
        string baseEffort,
        string desired)
    {
        if (messages is null || messages.Count == 0)
            return false;

        int lastIdx = messages.Count - 1;
        if (messages[lastIdx].Role != ConversationRole.User)
            return false;

        string before = baseEffort;
        for (int i = lastIdx - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg.Role == ConversationRole.User && !string.IsNullOrEmpty(msg.EffortMarker))
            {
                before = msg.EffortMarker;
                break;
            }
        }

        if (string.Equals(before, desired, StringComparison.Ordinal))
        {
            messages[lastIdx].EffortMarker = null;
            return false;
        }

        messages[lastIdx].EffortMarker = desired;
        return true;
    }

    /// <summary>
    /// A reply with no tool call can be a real final answer or a preamble the model forgot to follow with a call.
    /// Mid-task it gets one nudge to call the tool before it is accepted as the final reply.
    /// </summary>
    public static bool ShouldNudgeForToolCall(bool repliedWithoutTool, int turn, int nudgesSoFar) =>
        repliedWithoutTool && turn >= 2 && nudgesSoFar < 1;

    /// <summary>
    /// <c>escalate_deep</c> is only worth a second request when that request would actually differ:
    /// a different model, a different effort level, or thinking switched on.
    /// </summary>
    public static bool ShouldRerunForEscalation(bool modelChanges, bool effortChanges, bool thinkingChanges) =>
        modelChanges || effortChanges || thinkingChanges;

    /// <summary>
    /// Resolves the reasoning effort level for a turn, accounting for stuck/deep escalation without bumping
    /// idle observation stalls.
    /// </summary>
    public static ReasoningEffortLevel ResolveTurnEffort(
        ReasoningEffortLevel configured,
        bool isStuck,
        bool escalateDeep,
        bool autoEffortBump,
        int recoveryCount = 0,
        int unchangedStreak = 0)
    {
        if (escalateDeep && configured < ReasoningEffortLevel.High)
            return ReasoningEffortLevel.High;
        if (!autoEffortBump || !isStuck)
            return configured;
        if (recoveryCount >= 2 || unchangedStreak >= 3)
            return configured < ReasoningEffortLevel.High ? ReasoningEffortLevel.High : configured;
        return configured < ReasoningEffortLevel.Medium ? ReasoningEffortLevel.Medium : configured;
    }
}
