using Benson.Core.Audio;
using Benson.Core.Models;

namespace Benson.Core.Brain;

/// <summary>
/// Rules governing when the model's <c>ignore: true</c> may be honored.
/// Honoring it erases the user's message from session memory and ends the turn, so it is restricted to an
/// open-mic first turn that could be background talk and where no actions have already run.
/// </summary>
public static class IgnorePolicy
{
    /// <summary>
    /// How long after Benson asked something or was told to wait a follow-up counts as part of that exchange.
    /// </summary>
    public const double EngagementWindowSeconds = 120.0;

    private static readonly string[] DirectAddressPhrases =
    [
        "i want you to", "i need you to", "i'd like you to", "i would like you to", "i'm asking you",
        "can you", "could you", "would you", "will you", "won't you",
        "why aren't you", "why arent you", "why are you not", "why didn't you", "why didnt you",
        "why did you", "why won't you", "why wont you", "why can't you", "why cant you",
        "what are you doing", "what did you do", "are you there", "are you listening", "are you still",
        "did you hear", "do you understand", "you there",
        "that's everything", "thats everything", "that is everything", "that's all", "thats all",
        "go ahead", "you can start", "start now", "do it now", "keep going", "carry on"
    ];

    private static readonly string[] HoldPhrases =
    [
        "don't do anything", "dont do anything", "do not do anything", "don't act", "dont act", "do not act",
        "do nothing yet", "nothing yet", "not yet", "hold on", "hang on", "wait for me", "wait until i",
        "wait till i", "wait a second", "wait a sec", "wait a minute", "just wait", "just listen",
        "i'm going to explain", "im going to explain", "i am going to explain", "let me explain",
        "i'll explain", "ill explain", "before you start", "before you do anything", "listen first"
    ];

    private static readonly HashSet<string> Greetings = new(StringComparer.Ordinal)
    {
        "hey", "ok", "okay", "yo", "hi", "hello", "so", "and", "please"
    };

    private static readonly HashSet<string> SecondPersonWords = new(StringComparer.Ordinal)
    {
        "you", "your", "you're", "youre", "you've", "youve", "yourself"
    };

    private static readonly string[] AssistantWaitCues =
    [
        "waiting", "i'll wait", "i will wait", "let me know", "tell me", "go ahead", "ready when you are",
        "i'm listening", "im listening", "standing by", "whenever you're ready", "which one",
        "what would you like"
    ];

    private static string Normalize(string? text) =>
        (text ?? string.Empty).Replace('\u2019', '\'').ToLowerInvariant().Trim();

    private static List<string> SplitWords(string low)
    {
        var result = new List<string>();
        int start = -1;
        for (int i = 0; i <= low.Length; i++)
        {
            bool keep = i < low.Length && (char.IsLetterOrDigit(low[i]) || low[i] == '\'');
            if (keep)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                result.Add(low[start..i]);
                start = -1;
            }
        }
        return result;
    }

    /// <summary>
    /// True when the user told Benson to wait or not act yet. This is always kept, never dropped as side talk.
    /// </summary>
    public static bool IsHoldInstruction(string? command)
    {
        var low = Normalize(command);
        if (low.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low))
            return false;
        foreach (var phrase in HoldPhrases)
        {
            if (low.Contains(phrase, StringComparison.Ordinal))
                return true;
        }
        var tokens = SplitWords(low);
        return tokens.Count > 0 && (tokens[0] == "wait" || (tokens.Count == 2 && tokens[0] == "hold" && tokens[1] == "up"));
    }

    /// <summary>
    /// True when the words plainly address Benson (wake word as a name, second-person request/question, or hold instruction).
    /// Hypothetical talk about Benson ("if I say stop, it stops") does not count.
    /// </summary>
    public static bool DirectlyAddressesBenson(string? command, string wakeWord)
    {
        var low = Normalize(command);
        if (low.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low))
            return false;
        if (IsHoldInstruction(low))
            return true;
        foreach (var phrase in DirectAddressPhrases)
        {
            if (low.Contains(phrase, StringComparison.Ordinal))
                return true;
        }

        var tokens = SplitWords(low);
        if (tokens.Count == 0)
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal) { "benson", "jarvis" };
        var wakeTokens = SplitWords(Normalize(wakeWord));
        if (wakeTokens.Count == 1)
            names.Add(wakeTokens[0]);

        int leadIdx = 0;
        while (leadIdx < tokens.Count - 1 && Greetings.Contains(tokens[leadIdx]))
            leadIdx++;

        if (names.Contains(tokens[leadIdx]))
            return true;
        if (tokens.Count > 1 && names.Contains(tokens[^1]))
            return true;

        // Multi-word custom wake word at start (after any prefix of greetings, including when the
        // wake phrase itself begins with a greeting like "hey computer") or end of utterance.
        if (wakeTokens.Count > 1 && tokens.Count >= wakeTokens.Count)
        {
            for (int startIdx = 0; startIdx <= leadIdx && startIdx + wakeTokens.Count <= tokens.Count; startIdx++)
            {
                if (MatchesSubsequenceAt(tokens, startIdx, wakeTokens))
                    return true;
            }
            int tailStart = tokens.Count - wakeTokens.Count;
            if (tailStart > 0 && MatchesSubsequenceAt(tokens, tailStart, wakeTokens))
                return true;
        }

        foreach (var tok in tokens)
        {
            if (SecondPersonWords.Contains(tok))
                return true;
        }
        return false;
    }

    private static bool MatchesSubsequenceAt(List<string> tokens, int offset, List<string> target)
    {
        for (int i = 0; i < target.Count; i++)
        {
            if (!string.Equals(tokens[offset + i], target[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// True when Benson's last reply asked something or said it was waiting, so the next utterance is an answer.
    /// </summary>
    public static bool AssistantInvitedAReply(string? assistantText)
    {
        var trimmed = (assistantText ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return false;
        if (trimmed.Contains('?'))
            return true;
        var low = trimmed.ToLowerInvariant();
        foreach (var cue in AssistantWaitCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether an <c>ignore: true</c> for this turn could be honored at all. When it could not, an open-mic first
    /// turn has no reason to hold its actions back.
    /// </summary>
    public static bool IgnoreCouldBeHonored(
        bool fromOpenSession,
        int turn,
        bool untrustedOrigin,
        string? command,
        string wakeWord,
        bool engagedRecently,
        bool actionsAlreadyRan = false)
    {
        if (!fromOpenSession || turn != 1 || untrustedOrigin || actionsAlreadyRan)
            return false;
        if (engagedRecently)
            return false;
        return !DirectlyAddressesBenson(command, wakeWord);
    }

    public static bool ShouldHonorIgnore(
        bool planIgnore,
        bool fromOpenSession,
        int turn,
        bool untrustedOrigin,
        string? command,
        string wakeWord,
        bool engagedRecently,
        bool actionsAlreadyRan = false) =>
        planIgnore && IgnoreCouldBeHonored(
            fromOpenSession,
            turn,
            untrustedOrigin,
            command,
            wakeWord,
            engagedRecently,
            actionsAlreadyRan);
}

public enum IdleTurnVerdict
{
    /// <summary>Keep going (a first re-look or a short wait).</summary>
    Proceed,
    /// <summary>Keep going, with a nudge to act or finish.</summary>
    Hint,
    /// <summary>End the task: it is not making progress and nothing is pending.</summary>
    Finish
}

/// <summary>
/// Rules for turns that neither act nor finish. A plan with nothing to do ends cleanly; waiting is allowed for
/// a bounded streak and never raises reasoning effort.
/// </summary>
public static class IdleTurnPolicy
{
    /// <summary>Consecutive turns that only asked for a fresh look before the task is ended.</summary>
    public const int MaxLookOnlyTurns = 3;

    /// <summary>Consecutive turns that only waited before the task is ended.</summary>
    public const int MaxWaitOnlyTurns = 6;

    public const string StalledFallbackReply = "I'm not making progress here. Tell me what to try next.";

    /// <summary>
    /// No actions, not done, and no request for a fresh look or deeper reasoning.
    /// A plan the model wanted ignored (that was kept instead) is idle whenever it has no actions.
    /// </summary>
    public static bool IsIdlePlan(ModelPlanResponse plan)
    {
        if (plan is null || plan.Actions.Count > 0 || plan.Done)
            return false;
        if (plan.Ignore)
            return true;
        return !plan.NeedScreenshot && !plan.EscalateDeep;
    }

    /// <summary>
    /// Whether an idle plan ends the task immediately. After the task has acted, an empty silent plan usually
    /// means "still loading, look again" and goes through the observe-only recovery streak instead.
    /// </summary>
    public static bool IdlePlanEndsTaskNow(ModelPlanResponse plan, bool taskHasActed)
    {
        if (!IsIdlePlan(plan))
            return false;
        if (plan.Ignore)
            return true;
        bool hasSay = !string.IsNullOrWhiteSpace(plan.Say);
        return hasSay || !taskHasActed;
    }

    /// <summary>
    /// True for a turn that only observed: no actions, or nothing but <c>wait_ms</c>.
    /// </summary>
    public static bool IsObserveOnly(ModelPlanResponse plan)
    {
        if (plan is null || plan.Done)
            return false;
        if (plan.Actions.Count == 0)
            return true;
        foreach (var a in plan.Actions)
        {
            if (!string.Equals(a.Op, "wait_ms", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// <paramref name="streak"/> counts consecutive observe-only turns including this one.
    /// </summary>
    public static IdleTurnVerdict ObserveOnlyVerdict(int streak, bool planHasNoActions)
    {
        int limit = planHasNoActions ? MaxLookOnlyTurns : MaxWaitOnlyTurns;
        if (streak >= limit) return IdleTurnVerdict.Finish;
        if (streak == 2) return IdleTurnVerdict.Hint;
        return IdleTurnVerdict.Proceed;
    }

    /// <summary>
    /// Stuck means Benson acted and it did not work: repetition, unchanged screen, or repeated failed turns.
    /// Re-checking or waiting without acting is a stall, which gets a hint but never extra effort.
    /// </summary>
    public static bool CountsAsStuck(
        bool repetitionRecovery,
        bool observeStall,
        int unchangedStreak,
        int consecutiveFailedTurns) =>
        (repetitionRecovery && !observeStall) || unchangedStreak >= 2 || consecutiveFailedTurns >= 2;
}

/// <summary>
/// Thread-safe hold for streamed actions on an open-mic first turn: actions are buffered until the plan's
/// <c>ignore</c> flag is known, released in order when false, and dropped when true.
/// </summary>
public sealed class OpenMicActionGate
{
    private readonly object _lock = new();
    private bool _isOpen;
    private bool _sealed;
    private readonly List<ActionStep> _buffered = [];

    public OpenMicActionGate(bool open)
    {
        _isOpen = open;
    }

    public bool IsOpen
    {
        get { lock (_lock) return _isOpen; }
    }

    public bool IsSealed
    {
        get { lock (_lock) return _sealed; }
    }

    /// <summary>
    /// Returns the steps to run now: the step itself when open, nothing while held or after a seal.
    /// </summary>
    public IReadOnlyList<ActionStep> Offer(ActionStep step)
    {
        lock (_lock)
        {
            if (_sealed) return [];
            if (_isOpen) return [step];
            _buffered.Add(step);
            return [];
        }
    }

    /// <summary>
    /// <c>ignore: false</c> arrived: opens the gate and returns everything buffered so far, in order.
    /// </summary>
    public IReadOnlyList<ActionStep> Release()
    {
        lock (_lock)
        {
            if (_sealed || _isOpen) return [];
            _isOpen = true;
            if (_buffered.Count == 0) return [];
            var held = _buffered.ToArray();
            _buffered.Clear();
            return held;
        }
    }

    /// <summary>
    /// <c>ignore: true</c> arrived: drops all buffered actions and blocks future ones.
    /// </summary>
    public void Seal()
    {
        lock (_lock)
        {
            _sealed = true;
            _isOpen = false;
            _buffered.Clear();
        }
    }
}

/// <summary>
/// Thread-safe hold for streamed <c>say</c> deltas on an open-mic first turn: buffers text while the
/// <c>ignore</c> flag is unresolved so side talk never flashes a reply card, releases accumulated text once
/// <c>ignore: false</c> arrives (subject to the anti-flicker gate), and drops everything on <c>ignore: true</c>.
/// </summary>
public sealed class OpenMicSayGate
{
    private readonly object _lock = new();
    private string _buffer = string.Empty;
    private bool _isOpen;
    private bool _sealed;
    private bool _published;

    public OpenMicSayGate(bool open)
    {
        _isOpen = open;
    }

    public bool IsOpen
    {
        get { lock (_lock) return _isOpen; }
    }

    public bool IsSealed
    {
        get { lock (_lock) return _sealed; }
    }

    public bool DidPublish
    {
        get { lock (_lock) return _published; }
    }

    public string BufferedText
    {
        get { lock (_lock) return _buffer; }
    }

    /// <summary>
    /// Appends a streamed <c>say</c> delta. Returns the accumulated text to display when the gate is open and
    /// passes <see cref="OrchestratorHelpers.ShouldPublishStreamingSay"/>; otherwise returns <c>null</c>.
    /// </summary>
    public string? Offer(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
            return null;

        lock (_lock)
        {
            if (_sealed) return null;
            _buffer += delta;
            if (!_isOpen) return null;
            if (!_published)
            {
                if (!OrchestratorHelpers.ShouldPublishStreamingSay(_buffer))
                    return null;
                _published = true;
            }
            return _buffer;
        }
    }

    /// <summary>
    /// <c>ignore: false</c> arrived: opens the gate and returns any buffered text ready to display.
    /// </summary>
    public string? Release()
    {
        lock (_lock)
        {
            if (_sealed || _isOpen) return null;
            _isOpen = true;
            if (_buffer.Length == 0 || _published) return null;
            if (!OrchestratorHelpers.ShouldPublishStreamingSay(_buffer))
                return null;
            _published = true;
            return _buffer;
        }
    }

    /// <summary>
    /// <c>ignore: true</c> arrived (or an action made streaming say obsolete): suppresses all future output.
    /// </summary>
    public void Seal()
    {
        lock (_lock)
        {
            _sealed = true;
            _isOpen = false;
            _buffer = string.Empty;
        }
    }
}
