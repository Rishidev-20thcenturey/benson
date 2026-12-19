using System.Globalization;
using Benson.Core.Models;

namespace Benson.Core.Brain;

/// <summary>
/// Pure screenshot policy: every-turn default, reading/vision cues, high-resolution tier sizing,
/// and byte/token estimation for diagnostics and telemetry.
/// </summary>
public static class ScreenshotPolicy
{
    /// <summary>Long-edge and visual-token limits of Anthropic's high-resolution image tier.</summary>
    public const int HighResMaxLongEdge = 2576;
    public const int HighResMaxImageTokens = 4784;

    /// <summary>JPEG quality (1-100) for standard and high-resolution screenshot tiers.</summary>
    public const int StandardJpegQuality = 65;
    public const int HighResJpegQuality = 80;

    /// <summary>Fractional JPEG quality (0.0-1.0) matching cross-platform encoder formulas.</summary>
    public const double StandardJpegQualityFraction = 0.65;
    public const double HighResJpegQualityFraction = 0.80;

    private static readonly string[] HighResTierFamilies =
    [
        "haiku-5", "sonnet-5", "opus-5", "fable-5", "mythos-5",
        "opus-4-7", "opus-4.7", "opus-4-8", "opus-4.8"
    ];

    private static readonly string[] VisualCommandCues =
    [
        "what's on", "what is on", "what's going on", "whats going on", "look at", "see on",
        "screen", "circle", "highlight", "point to", "arrow", "draw", "annotate", "describe",
        "explain this", "this page", "this screen", "this window", "this tab",
        "this image", "this graph", "this chart", "figma", "photoshop", "whatsapp", "twitter", " on x"
    ];

    private static readonly string[] ReadingCommandCues =
    [
        "what does", "what do ", "what did", "what's this say", "whats this say", "what is this say",
        "read this", "read the", "read me", "read out", "read it",
        "summarize", "summarise", "summary of", "tl;dr", "tldr",
        "what's in", "what is in", "whats in", "what's written", "what is written",
        "tell me what", "tell me about this", "what am i looking at",
        "translate", "proofread", "review this", "check this", "check my",
        "this email", "this message", "this mail", "this document", "this doc", "this article",
        "this pdf", "this note", "this file", "this error", "this code", "this text", "this paragraph",
        "this sentence", "this reply", "this thread", "this invoice", "this form", "this list", "this table",
        "who sent", "who wrote", "when is this", "how much is this", "is this correct", "what's wrong with this",
        "whats wrong with this", "what is wrong with this"
    ];

    /// <summary>
    /// Models on the high-resolution image tier (Claude Opus 4.7 and Claude 5 families).
    /// </summary>
    public static bool SupportsHighResTier(string? modelId)
    {
        var m = (modelId ?? string.Empty).ToLowerInvariant();
        foreach (var fam in HighResTierFamilies)
        {
            if (m.Contains(fam, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Anthropic's visual-token count for an image: one token per 28x28 pixel patch, rounded up per side.
    /// </summary>
    public static int EstimatedImageTokens(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return 0;
        int cols = (int)Math.Ceiling(width / 28.0);
        int rows = (int)Math.Ceiling(height / 28.0);
        return cols * rows;
    }

    /// <summary>
    /// Estimated base64 upload payload size in bytes for a JPEG byte length.
    /// </summary>
    public static int EstimatedBase64UploadBytes(int jpegBytes)
    {
        if (jpegBytes <= 0)
            return 0;
        return ((jpegBytes + 2) / 3) * 4;
    }

    /// <summary>
    /// Widest screenshot the high-resolution tier takes for this display: one image pixel per logical point,
    /// reduced only as far as the long-edge and visual-token limits require.
    /// </summary>
    public static int HighResMaxWidth(SizeD displayLogicalSize)
    {
        double w = Math.Max(1.0, displayLogicalSize.Width);
        double h = Math.Max(1.0, displayLogicalSize.Height);
        double scale = Math.Min(1.0, HighResMaxLongEdge / Math.Max(w, h));
        int width = (int)Math.Floor(w * scale);
        int height = (int)Math.Floor(h * scale);

        while (EstimatedImageTokens(width, height) > HighResMaxImageTokens && scale > 0.2)
        {
            scale -= 0.01;
            width = (int)Math.Floor(w * scale);
            height = (int)Math.Floor(h * scale);
        }

        return Math.Max(320, width);
    }

    /// <summary>
    /// A screenshot goes with every interactive turn by default, or only in visual-first apps / forced turns
    /// when <paramref name="everyTurn"/> is false. Pure factual first-turn commands never need a screenshot.
    /// </summary>
    public static bool TurnWantsScreenshot(
        bool pureNonVisual,
        bool everyTurn,
        bool appIsVisual,
        bool forced)
    {
        if (pureNonVisual)
            return false;
        return everyTurn || appIsVisual || forced;
    }

    /// <summary>
    /// True when the first turn should carry a screenshot because the command is about what is on screen.
    /// </summary>
    public static bool CommandWantsVision(string? command)
    {
        var low = (command ?? string.Empty).Replace('\u2019', '\'').ToLowerInvariant();
        foreach (var cue in VisualCommandCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal))
                return true;
        }
        foreach (var cue in ReadingCommandCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// One log line per attached screenshot so sizes, timings, and image tokens can be compared across settings.
    /// </summary>
    public static string MetricsLine(
        int width,
        int height,
        int bytes,
        int captureMs,
        double? encodeMs,
        bool highRes,
        bool reused)
    {
        int tokens = EstimatedImageTokens(width, height);
        string kb = Math.Round(bytes / 1024.0, MidpointRounding.AwayFromZero).ToString("F0", CultureInfo.InvariantCulture);
        string encode = encodeMs.HasValue
            ? $"encode {Math.Round(encodeMs.Value, MidpointRounding.AwayFromZero).ToString("F0", CultureInfo.InvariantCulture)} ms"
            : "encode cached";
        string source = reused ? "reused" : $"capture {captureMs} ms";
        string highResSuffix = highRes ? ", high-res" : string.Empty;
        return $"Screenshot {width}x{height} px, {source}, {encode}, {kb} KB, about {tokens} image tokens{highResSuffix}";
    }
}
