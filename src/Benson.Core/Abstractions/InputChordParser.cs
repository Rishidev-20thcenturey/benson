namespace Benson.Core.Abstractions;

/// <summary>
/// Pure chord token parser (preserves literal "+" in e.g. "ctrl++", "cmd++", auto-adds Shift for "+").
/// Also maps UTF-16 strings into safe chunks without splitting surrogate pairs.
/// </summary>
public static class InputChordParser
{
    public const long SyntheticEventTag = 0x4A52_5653_0001;

    private static readonly HashSet<string> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "command", "meta", "super", "win", "windows", "⌘",
        "ctrl", "control", "⌃",
        "alt", "opt", "option", "⌥",
        "shift", "⇧"
    };

    public static bool IsModifier(string token) => Modifiers.Contains((token ?? string.Empty).Trim());

    public static List<string> ParseChordTokens(IReadOnlyList<string> rawTokens)
    {
        var result = new List<string>();
        foreach (var raw in rawTokens)
        {
            var t = (raw ?? string.Empty).Trim();
            if (t.Length == 0) continue;
            if (t == "+" || t == "plus")
            {
                if (!result.Any(x => x.Equals("shift", StringComparison.OrdinalIgnoreCase)))
                    result.Add("shift");
                result.Add("=");
                continue;
            }
            if (t.Contains('+') && t.Length > 1)
            {
                // Preserve trailing literal '+' like "ctrl++" or "cmd++"
                int trailingPlus = 0;
                int idx = t.Length - 1;
                while (idx >= 0 && t[idx] == '+') { trailingPlus++; idx--; }
                var core = t[..(t.Length - trailingPlus)];
                foreach (var part in core.Split('+', StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = part.Trim().ToLowerInvariant();
                    if (p.Length > 0) result.Add(p);
                }
                if (trailingPlus >= 2)
                {
                    if (!result.Any(x => x.Equals("shift", StringComparison.OrdinalIgnoreCase)))
                        result.Add("shift");
                    result.Add("=");
                }
            }
            else
            {
                result.Add(t.ToLowerInvariant());
            }
        }
        return result;
    }

    public static List<string> Utf16SafeChunks(string text, int maxCodeUnits = 20)
    {
        var chunks = new List<string>();
        if (string.IsNullOrEmpty(text)) return chunks;
        maxCodeUnits = Math.Max(2, maxCodeUnits);
        int i = 0;
        while (i < text.Length)
        {
            int len = Math.Min(maxCodeUnits, text.Length - i);
            if (i + len < text.Length && char.IsHighSurrogate(text[i + len - 1]))
                len = Math.Max(1, len - 1);
            chunks.Add(text.Substring(i, len));
            i += len;
        }
        return chunks;
    }
}
