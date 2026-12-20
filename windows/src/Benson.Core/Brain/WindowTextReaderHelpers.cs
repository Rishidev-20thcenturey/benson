using System.Text;
using Benson.Core.Security;

namespace Benson.Core.Brain;

public enum ReadTextScope
{
    FocusedWindow,
    Page,
    Selection,
    Document
}

public sealed record WindowTextReadResult(
    bool Ok,
    string Text,
    string Source,
    bool Truncated = false);

/// <summary>
/// Pure helpers for <c>read_text</c>: scope parsing, read-only page JS script, fragment cleaning/deduplication,
/// chunking, PrivacyRedactor scrubbing, and prompt formatting.
/// </summary>
public static class WindowTextReaderHelpers
{
    public const int DefaultMaxChars = 8000;

    public static ReadTextScope ParseScope(string? rawScope) =>
        (rawScope ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "page" or "web" or "browser" or "tab" => ReadTextScope.Page,
            "selection" or "selected" => ReadTextScope.Selection,
            "document" or "doc" or "pdf" or "file" => ReadTextScope.Document,
            _ => ReadTextScope.FocusedWindow
        };

    /// <summary>
    /// Fixed read-only JS snippet for reading browser page text via CDP. The model never authors this script.
    /// </summary>
    public static string PageTextScript(int maxChars = DefaultMaxChars)
    {
        int capped = Math.Clamp(maxChars, 1, 64_000);
        return $"(function(){{var b=document.body;if(!b){{return '';}}var t=(b.innerText||'');return t.length>{capped}?t.slice(0,{capped}):t;}})()";
    }

    /// <summary>
    /// Joins text fragments in reading order: trims lines, drops empties and immediate duplicates,
    /// optionally redacts secrets BEFORE capping length (so secrets are never half-sliced), and caps at <paramref name="maxChars"/>.
    /// </summary>
    public static (string Text, bool Truncated) Assemble(
        IEnumerable<string> fragments,
        int maxChars = DefaultMaxChars,
        bool redactSecrets = true)
    {
        if (fragments is null || maxChars <= 0)
            return (string.Empty, false);

        var output = new List<string>();
        int total = 0;
        bool truncated = false;
        string previous = string.Empty;

        foreach (var raw in fragments)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var scrubbed = redactSecrets ? PrivacyRedactor.RedactText(raw) : raw;
            var lines = scrubbed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var cleanedLines = new List<string>(lines.Length);
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                    cleanedLines.Add(trimmed);
            }
            if (cleanedLines.Count == 0)
                continue;

            var piece = string.Join("\n", cleanedLines);
            if (string.Equals(piece, previous, StringComparison.Ordinal))
                continue;
            previous = piece;

            int remaining = maxChars - total;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }
            if (piece.Length > remaining)
            {
                output.Add(piece[..remaining]);
                total = maxChars;
                truncated = true;
                break;
            }

            output.Add(piece);
            total += piece.Length + 1;
        }

        return (string.Join("\n", output), truncated);
    }

    /// <summary>
    /// Splits cleaned text into bounded chunks along newline or whitespace boundaries.
    /// </summary>
    public static List<string> ChunkText(
        string? rawText,
        int chunkSize = DefaultMaxChars,
        int maxChunks = 6,
        bool redactSecrets = true)
    {
        if (string.IsNullOrWhiteSpace(rawText) || chunkSize <= 0 || maxChunks <= 0)
            return [];

        var text = (redactSecrets ? PrivacyRedactor.RedactText(rawText) : rawText).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0)
            return [];

        var chunks = new List<string>();
        int pos = 0;
        while (pos < text.Length && chunks.Count < maxChunks)
        {
            int remaining = text.Length - pos;
            if (remaining <= chunkSize)
            {
                chunks.Add(text[pos..].Trim());
                break;
            }

            int cut = pos + chunkSize;
            int minCut = pos + Math.Max(1, chunkSize / 2);
            int nl = text.LastIndexOf('\n', cut - 1, cut - minCut);
            if (nl >= minCut)
            {
                cut = nl;
            }
            else
            {
                int sp = text.LastIndexOf(' ', cut - 1, cut - minCut);
                if (sp >= minCut)
                    cut = sp;
            }

            var part = text[pos..cut].Trim();
            if (part.Length > 0)
                chunks.Add(part);
            pos = cut;
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                pos++;
        }

        return chunks;
    }

    /// <summary>
    /// Header line plus body as returned to the model (with optional Privacy Shield redaction).
    /// </summary>
    public static string Formatted(
        WindowTextReadResult result,
        string app,
        string? windowTitle,
        bool redactSecrets = true)
    {
        var rawTitle = redactSecrets ? PrivacyRedactor.RedactText(windowTitle) : (windowTitle ?? string.Empty);
        var title = rawTitle.Trim();
        var clippedTitle = title.Length <= 80 ? title : title[..80];
        var place = clippedTitle.Length == 0 ? app : $"{app}: {clippedTitle}";
        var body = redactSecrets ? PrivacyRedactor.RedactText(result.Text) : result.Text;
        var note = result.Truncated ? $", cut off at {body.Length} characters" : string.Empty;
        return $"TEXT OF {place} (from {result.Source}{note}):\n{body}";
    }
}
