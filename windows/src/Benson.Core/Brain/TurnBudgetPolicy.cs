namespace Benson.Core.Brain;

/// <summary>
/// Adaptive turn limit replacing the fixed 30-turn ceiling: the budget extends in 10-turn increments
/// up to 60 turns while the model keeps reporting distinct progress, and asks the user at the limit.
/// </summary>
public static class TurnBudgetPolicy
{
    public const int BaseTurns = 30;
    public const int ExtensionTurns = 10;
    public const int HardCapTurns = 60;

    /// <summary>How many recent turns are examined for progress.</summary>
    public const int ProgressWindow = 6;

    /// <summary>Distinct progress lines needed inside the window to earn more turns.</summary>
    public const int MinDistinctProgress = 3;

    /// <summary>What the Continue button and a spoken "continue" send after the limit.</summary>
    public const string ContinueCommand = "Continue the previous task from where it stopped.";

    public static string CleanedProgress(string? raw, int maxLength = 160)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLength <= 0)
            return string.Empty;

        var parts = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var flat = string.Join(" ", parts).Trim();
        return flat.Length > maxLength ? flat[..maxLength] : flat;
    }

    /// <summary>
    /// Assistant memo for session memory. Always starts with <c>Ran:</c> when there is progress to keep,
    /// because compaction carries forward lines it recognizes by their trusted prefix.
    /// </summary>
    public static string Memo(string? actions, string? progress)
    {
        var act = actions ?? string.Empty;
        var prog = progress ?? string.Empty;
        if (prog.Length == 0)
            return act.Length == 0 ? "Observed screen." : act;

        var head = act.Length == 0 ? "Ran: nothing" : act;
        return $"{head} | Progress: {prog}";
    }

    private static string NormalizeNote(string note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return string.Empty;
        var parts = note.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts);
    }

    /// <summary>
    /// True at the current limit when the task is visibly still moving: at least three distinct progress notes
    /// in the last six turns and nothing looks stuck. A model that writes no progress line never earns an extension.
    /// </summary>
    public static bool ShouldExtend(
        int turn,
        int limit,
        IReadOnlyList<string> progressNotes,
        int consecutiveFailedTurns,
        int unchangedStreak)
    {
        if (turn < limit || limit >= HardCapTurns)
            return false;
        if (consecutiveFailedTurns >= 2 || unchangedStreak >= 2)
            return false;
        if (progressNotes is null || progressNotes.Count == 0)
            return false;

        int start = Math.Max(0, progressNotes.Count - ProgressWindow);
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < progressNotes.Count; i++)
        {
            var norm = NormalizeNote(progressNotes[i]);
            if (norm.Length > 0)
                distinct.Add(norm);
        }
        return distinct.Count >= MinDistinctProgress;
    }

    public static int NextLimit(int currentLimit) =>
        Math.Min(HardCapTurns, Math.Max(BaseTurns, currentLimit) + ExtensionTurns);

    /// <summary>Upper bound for an explicit turn budget (headless runs such as benchmarks).</summary>
    public const int MaxOverrideTurns = 500;

    /// <summary>
    /// Starting limit for a task. Without an override this is <see cref="BaseTurns"/>; an explicit budget
    /// replaces it (clamped to 1..<see cref="MaxOverrideTurns"/>) and may go above the usual 60-turn cap.
    /// </summary>
    public static int InitialLimit(int? overrideTurns) =>
        overrideTurns is { } n ? Math.Clamp(n, 1, MaxOverrideTurns) : BaseTurns;

    /// <summary>An explicit budget is fixed: the adaptive extension only applies to the default budget.</summary>
    public static bool AllowsAdaptiveExtension(int? overrideTurns) => overrideTurns is null;

    public static string LimitReply(int turns, string? lastProgress, string? pendingSay)
    {
        var progress = (lastProgress ?? string.Empty).Trim();
        var said = (pendingSay ?? string.Empty).Trim();
        var text = $"I have taken {turns} steps and this is not finished yet.";

        if (progress.Length > 0)
        {
            var snippet = progress.Length > 140 ? progress[..140] : progress;
            text += $" So far: {snippet}";
            if (!text.EndsWith('.'))
                text += ".";
        }
        else if (said.Length > 0)
        {
            var snippet = said.Length > 140 ? said[..140] : said;
            text += $" {snippet}";
            if (!text.EndsWith('.') && !text.EndsWith('?'))
                text += ".";
        }

        return text + " Want me to keep going?";
    }
}
