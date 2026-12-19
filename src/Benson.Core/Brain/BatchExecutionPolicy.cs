using Benson.Core.Models;

namespace Benson.Core.Brain;

/// <summary>
/// Pure rules for running one <c>execute_batch</c> in order:
/// - Every step result is prefixed <c>OK</c> or <c>ERR</c> so the model can tell outcomes apart at a glance.
/// - A batch stops at the first failed or skipped step. Remaining steps are reported as not executed so a
///   failed click can never be followed by typing and Return into whatever happens to have focus.
/// - Key presses are not sent right after a click that changed nothing on screen unless a text input holds focus.
/// </summary>
public static class BatchExecutionPolicy
{
    /// <summary>
    /// Ops that send keystrokes to whatever currently has keyboard focus.
    /// </summary>
    public static readonly HashSet<string> KeyPressOps = new(StringComparer.Ordinal)
    {
        "key",
        "hotkey"
    };

    public const string NotExecutedReason = "not executed: an earlier step in this batch failed";

    public const string UnchangedClickBeforeKeysNote =
        "ERR click: changed nothing on screen, so the following keys were not sent. If the target was already focused or selected, send the keys without clicking again; otherwise re-check the target.";

    public static string ResultLine(string op, string detail, bool failed) =>
        $"{(failed ? "ERR" : "OK")} {op}: {detail}";

    /// <summary>
    /// One line per step that was planned but never ran because the batch stopped early.
    /// </summary>
    public static List<string> NotExecutedLines(IReadOnlyList<ActionStep> actions)
    {
        if (actions is null || actions.Count == 0)
            return [];

        var lines = new List<string>(actions.Count);
        foreach (var action in actions)
            lines.Add($"ERR {action.Op}: {NotExecutedReason}");
        return lines;
    }

    /// <summary>
    /// True when <paramref name="nextOp"/> would press keys right after a click that left the pixels around it
    /// unchanged and no text input took focus. The click most likely missed, so the keys would land elsewhere.
    /// </summary>
    public static bool ShouldStopBeforeKeys(
        bool previousClickUnchanged,
        string nextOp,
        bool focusIsTextInput) =>
        previousClickUnchanged && KeyPressOps.Contains(nextOp) && !focusIsTextInput;
}
