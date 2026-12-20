namespace Benson.Core.Brain;

/// <summary>
/// Honest classification of what Background Mode can do without stealing the front window vs what requires
/// the foreground window.
/// </summary>
public static class BackgroundModePolicy
{
    public static readonly HashSet<string> ForegroundOnlyOps = new(StringComparer.Ordinal)
    {
        "type_text", "replace_selection", "key", "hotkey", "drag", "double_click", "right_click", "hover"
    };

    /// <summary>
    /// Result substrings indicating a click fell back to real pointer input instead of a silent UIA/AX invoke.
    /// </summary>
    private static readonly string[] RealClickMarkers =
    [
        "background click",
        "Background click-and-restore",
        "Background-clicked",
        "Clicked center of AX",
        "OCR clicked",
        "Focused & typed"
    ];

    public static bool NeedsForeground(string op, string? detail)
    {
        if (ForegroundOnlyOps.Contains(op))
            return true;
        var text = detail ?? string.Empty;
        foreach (var marker in RealClickMarkers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Counts successful steps in a turn's result lines (<c>OK &lt;op&gt;: detail</c>) that needed the front window.
    /// </summary>
    public static int ForegroundSteps(IReadOnlyList<string> resultLines)
    {
        if (resultLines is null || resultLines.Count == 0)
            return 0;

        int count = 0;
        foreach (var line in resultLines)
        {
            if (string.IsNullOrEmpty(line) || !line.StartsWith("OK ", StringComparison.Ordinal))
                continue;
            int colon = line.IndexOf(':', 3);
            if (colon < 0)
                continue;
            var op = line[3..colon];
            var detail = line[(colon + 1)..];
            if (NeedsForeground(op, detail))
                count++;
        }
        return count;
    }

    public static string LogLine(int steps) =>
        $"Background Mode: {steps} step{(steps == 1 ? "" : "s")} needed the front window";

    /// <summary>
    /// Shown once per session the first time a task in Background Mode had to use the front window.
    /// </summary>
    public static string Explanation(int steps) =>
        $"Background Mode kept your cursor in place, but {steps} step{(steps == 1 ? "" : "s")} needed the front window. Typing and key presses always go to the app in front.";
}
