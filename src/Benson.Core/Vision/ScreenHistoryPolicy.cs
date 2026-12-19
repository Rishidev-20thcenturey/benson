using Benson.Core.Models;

namespace Benson.Core.Vision;

/// <summary>
/// Compressed JPEG keyframe stored inside the rolling 10-second screen history ring buffer (~30-60 KB each).
/// </summary>
public sealed record ScreenHistoryKeyframe(
    double CapturedAtSeconds,
    ulong DHash,
    byte[] JpegData,
    int Width,
    int Height,
    string ExcludedAppsKey);

/// <summary>
/// Stitched multi-frame contact-sheet JPEG synthesized on demand from the rolling 10-second ring buffer.
/// </summary>
public sealed record ScreenFilmstrip(
    byte[] JpegData,
    SizeD EncodedSize,
    int FrameCount,
    double SpanSeconds,
    IReadOnlyList<string> TileLabels,
    int RedactedCount,
    int StitchMs);

public readonly record struct ScreenFilmstripTileLayout(int Index, RectD Rect);

public sealed record ScreenFilmstripGridLayout(
    SizeD CanvasSize,
    int Columns,
    int Rows,
    IReadOnlyList<ScreenFilmstripTileLayout> Tiles);

/// <summary>
/// Pure policy for the rolling 10-second local screen keyframe ring buffer and on-demand filmstrip grid.
/// Keeps total RAM under ~0.6 MB (max 10 small compressed JPEGs) and adds $0 cost on normal turns.
/// </summary>
public static class ScreenHistoryPolicy
{
    public const int MaxFrames = 10;
    public const double MaxAgeSeconds = 10.0;
    public const double MinWindowSeconds = 2.0;
    public const double MinCaptureIntervalSeconds = 1.0;
    public const double MaxStaticIntervalSeconds = 3.5;
    public const int MinChangeHammingBits = 3;
    public const int MaxFilmstripTiles = 6;
    public const int KeyframeMaxWidth = 640;
    public const int KeyframeJpegQuality = 62;
    public const int FilmstripMaxWidth = 1280;
    public const int FilmstripJpegQuality = 65;

    private static readonly string[] DirectActionExclusions =
    [
        " click ", " tap ", " press ", " type ", " open ", " close ", " scroll ",
        " drag ", " delete ", " send ", " reply ", " compose ", " go to ", " navigate ",
        " circle ", " highlight ", " underline ", " draw ", " arrow "
    ];

    private static readonly string[] TemporalCues =
    [
        "what just happened", "what happened just now", "what happened",
        "just happened", "what was that", "what popped up", "what just popped up",
        "what flashed", "what just flashed", "what disappeared", "what just disappeared",
        "what changed", "just changed", "a second ago", "few seconds ago",
        "last few seconds", "last 10 seconds", "last ten seconds", "moment ago",
        "what moved", "what is happening in this video", "what's happening in this video",
        "whats happening in this video", "what is happening on screen",
        "what's happening on screen", "whats happening on screen", "watch this",
        "did that finish", "did it finish", "is it still loading", "is that still loading",
        "has anything changed", "what did it just"
    ];

    public static double ClampedWindowSeconds(int? requested) =>
        Math.Clamp(requested ?? MaxAgeSeconds, MinWindowSeconds, MaxAgeSeconds);

    /// <summary>
    /// Returns true when the live capture loop should append a compressed keyframe to the 10-second ring.
    /// Throttled to at most 1/sec when pixels change, or once every 3.5s while static so idle screens do ~0 work.
    /// </summary>
    public static bool ShouldRecordKeyframe(
        double? lastRecordedAtSeconds,
        ulong? lastDHash,
        double nowSeconds,
        ulong currentDHash)
    {
        if (lastRecordedAtSeconds is not { } lastAt) return true;
        double elapsed = nowSeconds - lastAt;
        if (elapsed < MinCaptureIntervalSeconds) return false;
        if (elapsed >= MaxStaticIntervalSeconds) return true;
        if (lastDHash is not { } prevHash || prevHash == 0 || currentDHash == 0) return true;
        return VisionMath.HammingDistance(prevHash, currentDHash) >= MinChangeHammingBits;
    }

    /// <summary>
    /// Evicts keyframes older than <see cref="MaxAgeSeconds"/> and caps the ring strictly to the newest <see cref="MaxFrames"/>.
    /// </summary>
    public static List<ScreenHistoryKeyframe> PruneKeyframes(
        IReadOnlyList<ScreenHistoryKeyframe> frames,
        double nowSeconds)
    {
        var kept = new List<ScreenHistoryKeyframe>(Math.Min(frames.Count, MaxFrames));
        for (int i = 0; i < frames.Count; i++)
        {
            double age = nowSeconds - frames[i].CapturedAtSeconds;
            if (age >= -1.0 && age <= MaxAgeSeconds)
            {
                kept.Add(frames[i]);
            }
        }
        if (kept.Count > MaxFrames)
        {
            kept.RemoveRange(0, kept.Count - MaxFrames);
        }
        return kept;
    }

    /// <summary>
    /// Selects up to <paramref name="maxTiles"/> (2 to 6) keyframes across <paramref name="windowSeconds"/>,
    /// always keeping oldest and newest and preferring visually distinct frames inside intermediate buckets.
    /// </summary>
    public static List<(int Index, string Label)> SelectFilmstripEntries(
        IReadOnlyList<double> timestamps,
        IReadOnlyList<ulong> dHashes,
        double nowSeconds,
        double windowSeconds = MaxAgeSeconds,
        int maxTiles = MaxFilmstripTiles)
    {
        if (timestamps.Count != dHashes.Count || timestamps.Count == 0) return [];
        double clampedWindow = Math.Clamp(windowSeconds, MinWindowSeconds, MaxAgeSeconds);
        int cap = Math.Clamp(maxTiles, 2, MaxFilmstripTiles);

        var eligible = new List<int>(timestamps.Count);
        for (int i = 0; i < timestamps.Count; i++)
        {
            double age = nowSeconds - timestamps[i];
            if (age >= -0.5 && age <= clampedWindow + 0.5)
            {
                eligible.Add(i);
            }
        }
        if (eligible.Count < 2) return [];

        List<int> chosen;
        if (eligible.Count <= cap)
        {
            chosen = eligible;
        }
        else
        {
            chosen = new List<int>(cap) { eligible[0] };
            int interiorCount = cap - 2;
            int span = eligible.Count - 2;
            ulong prevHash = dHashes[eligible[0]];
            for (int slot = 0; slot < interiorCount; slot++)
            {
                int startOffset = 1 + (slot * span) / interiorCount;
                int endOffset = Math.Max(startOffset + 1, 1 + ((slot + 1) * span) / interiorCount);
                int hi = Math.Min(eligible.Count - 1, endOffset);
                int bestIdx = eligible[startOffset];
                int bestScore = -1;
                for (int pos = startOffset; pos < hi; pos++)
                {
                    int cand = eligible[pos];
                    int score = VisionMath.HammingDistance(prevHash, dHashes[cand]);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIdx = cand;
                    }
                }
                chosen.Add(bestIdx);
                prevHash = dHashes[bestIdx];
            }
            chosen.Add(eligible[^1]);
        }

        var result = new List<(int Index, string Label)>(chosen.Count);
        for (int pos = 0; pos < chosen.Count; pos++)
        {
            int idx = chosen[pos];
            double age = Math.Max(0.0, nowSeconds - timestamps[idx]);
            bool isLast = pos == chosen.Count - 1;
            string label = (isLast && age < 1.2) ? "Now" : $"-{Math.Max(1, (int)Math.Round(age))}s";
            result.Add((idx, label));
        }
        return result;
    }

    /// <summary>
    /// Computes a compact 2x1, 2x2, or 3x2 grid layout capped to <paramref name="maxCanvasWidth"/> (default 1280px).
    /// </summary>
    public static ScreenFilmstripGridLayout? ComputeGridLayout(
        int tileCount,
        int sourceWidth,
        int sourceHeight,
        int maxCanvasWidth = FilmstripMaxWidth,
        int padding = 6)
    {
        if (tileCount < 2 || sourceWidth <= 0 || sourceHeight <= 0) return null;
        int clampedCount = Math.Min(MaxFilmstripTiles, tileCount);
        int columns;
        int rows;
        if (clampedCount == 2)
        {
            columns = 2; rows = 1;
        }
        else if (clampedCount <= 4)
        {
            columns = 2; rows = 2;
        }
        else
        {
            columns = 3; rows = 2;
        }

        int maxTileW = Math.Max(160, (maxCanvasWidth - padding * (columns + 1)) / columns);
        int tileW = Math.Min(Math.Max(160, sourceWidth), maxTileW);
        int tileH = Math.Max(90, (int)Math.Round(tileW * (double)sourceHeight / sourceWidth));

        int canvasW = columns * tileW + padding * (columns + 1);
        int canvasH = rows * tileH + padding * (rows + 1);

        var tiles = new List<ScreenFilmstripTileLayout>(clampedCount);
        for (int i = 0; i < clampedCount; i++)
        {
            int col = i % columns;
            int row = i / columns;
            int x = padding + col * (tileW + padding);
            int y = padding + row * (tileH + padding);
            tiles.Add(new ScreenFilmstripTileLayout(i, new RectD(x, y, tileW, tileH)));
        }
        return new ScreenFilmstripGridLayout(new SizeD(canvasW, canvasH), columns, rows, tiles);
    }

    /// <summary>
    /// True when a Turn-1 user command asks about recent screen motion, videos, loading, or vanished popups
    /// WITHOUT requesting a direct pixel click/edit/navigation action (so clicking never loses full-res coords).
    /// </summary>
    public static bool ShouldAutoAttachFilmstripOnTurn1(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        string cleaned = command.Replace('\u2019', '\'').Trim().ToLowerInvariant();
        if (cleaned.Length == 0 || cleaned.Length > 220) return false;
        string padded = $" {cleaned} ";

        foreach (var ex in DirectActionExclusions)
        {
            if (padded.Contains(ex, StringComparison.Ordinal)) return false;
        }
        foreach (var cue in TemporalCues)
        {
            if (cleaned.Contains(cue, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static string TurnPromptNote(ScreenFilmstrip filmstrip)
    {
        int span = Math.Max(1, (int)Math.Round(filmstrip.SpanSeconds));
        string labels = string.Join(", ", filmstrip.TileLabels);
        string line =
            $"RECENT SCREEN FILMSTRIP ATTACHED ({filmstrip.FrameCount} frames across last {span}s, {(int)filmstrip.EncodedSize.Width}x{(int)filmstrip.EncodedSize.Height} px, tiles left-to-right top-to-bottom: {labels}): " +
            "This is a time-series contact sheet showing recent screen motion and changes, NOT clickable pixel coordinates. " +
            "If you need to click by coordinates, use press(label) or set need_screenshot:true for a full-res clickable screenshot.";
        if (filmstrip.RedactedCount > 0)
        {
            line += $" [Privacy Shield locally redacted {filmstrip.RedactedCount} sensitive box(es).]";
        }
        return line;
    }
}
