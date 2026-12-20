using Benson.Core.Models;

namespace Benson.Core.Brain;

/// <summary>
/// Pausing instead of killing a running task when the user takes the mouse mid-task.
/// The task, steering queue, and session history are kept until the user clicks Resume, says "continue",
/// gives a new instruction, or the pause expires.
/// </summary>
public static class PausePolicy
{
    /// <summary>Shown in the status pill while paused (part of the pill's fixed vocabulary).</summary>
    public const string PausedStatusLabel = "Paused, you moved the mouse";

    /// <summary>A paused task that nobody resumes is ended quietly after this many seconds.</summary>
    public const double ExpirySeconds = 300.0;

    public const string NotExecutedReason = "not executed: paused because the user took the mouse";

    /// <summary>Trusted note injected on the first turn after resuming.</summary>
    public const string ResumeNote =
        "NOTE: The user took over the mouse, then asked you to continue. The screen may have changed and some planned steps did not run: re-check before acting.";

    private static readonly HashSet<string> ResumePhrases = new(StringComparer.Ordinal)
    {
        "continue", "resume", "proceed", "keep going", "go on", "go ahead", "carry on",
        "continue on", "you can continue", "you may continue", "continue the task", "resume the task",
        "continue what you were doing", "keep going with that", "pick up where you left off",
        "continue where you left off"
    };

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "ok", "okay", "please", "now", "yes", "yeah", "alright", "hey", "so", "and", "then", "benson", "jarvis"
    };

    private static List<string> Tokenize(string? raw)
    {
        var low = (raw ?? string.Empty).Replace('\u2019', '\'').ToLowerInvariant();
        var tokens = new List<string>();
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
                tokens.Add(low[start..i]);
                start = -1;
            }
        }
        return tokens;
    }

    private static List<string> RemoveSubsequence(List<string> sub, List<string> tokens)
    {
        if (sub.Count == 0 || tokens.Count < sub.Count)
            return tokens;

        var output = new List<string>(tokens.Count);
        int i = 0;
        while (i < tokens.Count)
        {
            bool match = false;
            if (i + sub.Count <= tokens.Count)
            {
                match = true;
                for (int j = 0; j < sub.Count; j++)
                {
                    if (!string.Equals(tokens[i + j], sub[j], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
            }
            if (match)
            {
                i += sub.Count;
            }
            else
            {
                output.Add(tokens[i]);
                i++;
            }
        }
        return output;
    }

    /// <summary>
    /// True for a bare "continue" style command, optionally with single- or multi-word custom wake words
    /// and polite fillers.
    /// </summary>
    public static bool IsResumeCommand(string? raw, string wakeWord = "")
    {
        var wakeTokens = Tokenize(wakeWord);
        var rawTokens = Tokenize(raw);
        var stripped = RemoveSubsequence(wakeTokens, rawTokens);
        var filtered = new List<string>(stripped.Count);
        foreach (var tok in stripped)
        {
            if (!Fillers.Contains(tok))
                filtered.Add(tok);
        }

        if (filtered.Count > 0 && filtered.Count <= 7 && ResumePhrases.Contains(string.Join(" ", filtered)))
            return true;

        var nonFillerWakeTokens = new List<string>(wakeTokens.Count);
        foreach (var tok in wakeTokens)
        {
            if (!Fillers.Contains(tok))
                nonFillerWakeTokens.Add(tok);
        }

        if (nonFillerWakeTokens.Count > 0 && nonFillerWakeTokens.Count != wakeTokens.Count)
        {
            var strippedNonFiller = RemoveSubsequence(nonFillerWakeTokens, filtered);
            if (strippedNonFiller.Count > 0 && strippedNonFiller.Count <= 7 &&
                ResumePhrases.Contains(string.Join(" ", strippedNonFiller)))
            {
                return true;
            }
        }

        return false;
    }

    public static List<string> NotExecutedLines(IReadOnlyList<ActionStep> actions)
    {
        if (actions is null || actions.Count == 0)
            return [];

        var lines = new List<string>(actions.Count);
        foreach (var action in actions)
            lines.Add($"ERR {action.Op}: {NotExecutedReason}");
        return lines;
    }
}
