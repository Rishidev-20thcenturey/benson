using System.Numerics;
using Benson.Core.Models;

namespace Benson.Core.Vision;

/// <summary>
/// Pure-math helpers for BGRA perceptual hashing, region luminance, display/window selection,
/// and 1:1 Retina crop clamping.
/// </summary>
public static class VisionMath
{
    /// <summary>
    /// Computes a 9x8 difference hash over a 32-bit BGRA buffer using a 2x2 sample per cell
    /// and integer luma <c>(29*B + 150*G + 77*R) &gt;&gt; 8</c>.
    /// </summary>
    public static ulong ComputeDHashBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width < 9 || height < 8 || stride < width * 4) return 0UL;
        long required = (long)(height - 1) * stride + (long)width * 4;
        if (bgra.Length < required) return 0UL;

        const int gw = 9;
        const int gh = 8;
        ulong hash = 0;
        ulong bit = 1;

        for (int gy = 0; gy < gh; gy++)
        {
            int y0 = ((gy * 4 + 1) * height) / (gh * 4);
            int y1 = Math.Min(height - 1, ((gy * 4 + 3) * height) / (gh * 4));
            int row0 = y0 * stride;
            int row1 = y1 * stride;

            uint prevLuma = 0;
            for (int gx = 0; gx < gw; gx++)
            {
                int x0 = ((gx * 4 + 1) * width) / (gw * 4);
                int x1 = Math.Min(width - 1, ((gx * 4 + 3) * width) / (gw * 4));
                int o00 = row0 + x0 * 4;
                int o01 = row0 + x1 * 4;
                int o10 = row1 + x0 * 4;
                int o11 = row1 + x1 * 4;

                uint l00 = (29u * bgra[o00] + 150u * bgra[o00 + 1] + 77u * bgra[o00 + 2]) >> 8;
                uint l01 = (29u * bgra[o01] + 150u * bgra[o01 + 1] + 77u * bgra[o01 + 2]) >> 8;
                uint l10 = (29u * bgra[o10] + 150u * bgra[o10 + 1] + 77u * bgra[o10 + 2]) >> 8;
                uint l11 = (29u * bgra[o11] + 150u * bgra[o11 + 1] + 77u * bgra[o11 + 2]) >> 8;
                uint currLuma = (l00 + l01 + l10 + l11) >> 2;

                if (gx > 0)
                {
                    if (prevLuma > currLuma) hash |= bit;
                    bit <<= 1;
                }
                prevLuma = currLuma;
            }
        }

        return hash;
    }

    /// <summary>
    /// Computes a local 9x8 difference hash inside a top-left pixel ROI of a 32-bit BGRA buffer.
    /// </summary>
    public static ulong ComputeRoiDHashBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride, RectI roi)
    {
        if (width < 9 || height < 8 || stride < width * 4) return 0UL;
        if (roi.Width <= 0 || roi.Height <= 0) return 0UL;
        long required = (long)(height - 1) * stride + (long)width * 4;
        if (bgra.Length < required) return 0UL;

        int xStart = Math.Max(0, roi.X);
        int yStart = Math.Max(0, roi.Y);
        int xEnd = Math.Min(width, roi.Right);
        int yEnd = Math.Min(height, roi.Bottom);
        int rw = xEnd - xStart;
        int rh = yEnd - yStart;
        if (rw <= 0 || rh <= 0) return 0UL;

        const int gw = 9;
        const int gh = 8;
        ulong hash = 0;
        ulong bit = 1;

        for (int gy = 0; gy < gh; gy++)
        {
            int py = Math.Min(height - 1, yStart + ((gy * 2 + 1) * rh) / (gh * 2));
            int row = py * stride;
            uint prevLuma = 0;
            for (int gx = 0; gx < gw; gx++)
            {
                int px = Math.Min(width - 1, xStart + ((gx * 2 + 1) * rw) / (gw * 2));
                int off = row + px * 4;
                uint currLuma = (29u * bgra[off] + 150u * bgra[off + 1] + 77u * bgra[off + 2]) >> 8;
                if (gx > 0)
                {
                    if (prevLuma > currLuma) hash |= bit;
                    bit <<= 1;
                }
                prevLuma = currLuma;
            }
        }

        return hash;
    }

    /// <summary>
    /// Computes average perceptual luminance in <c>[0.0, 1.0]</c> over an 8x8 grid inside <paramref name="region"/>.
    /// </summary>
    public static double ComputeRegionLuminanceBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride, RectI region)
    {
        if (width < 1 || height < 1 || stride < width * 4) return 0.0;
        if (region.Width <= 0 || region.Height <= 0) return 0.0;
        long required = (long)(height - 1) * stride + (long)width * 4;
        if (bgra.Length < required) return 0.0;

        int xStart = Math.Max(0, region.X);
        int yStart = Math.Max(0, region.Y);
        int xEnd = Math.Min(width, region.Right);
        int yEnd = Math.Min(height, region.Bottom);
        int rw = xEnd - xStart;
        int rh = yEnd - yStart;
        if (rw <= 0 || rh <= 0) return 0.0;

        const int grid = 8;
        ulong lumaSum = 0;
        for (int gy = 0; gy < grid; gy++)
        {
            int py = Math.Min(height - 1, yStart + ((gy * 2 + 1) * rh) / (grid * 2));
            int row = py * stride;
            for (int gx = 0; gx < grid; gx++)
            {
                int px = Math.Min(width - 1, xStart + ((gx * 2 + 1) * rw) / (grid * 2));
                int off = row + px * 4;
                uint luma = (29u * bgra[off] + 150u * bgra[off + 1] + 77u * bgra[off + 2]) >> 8;
                lumaSum += luma;
            }
        }

        return lumaSum / (grid * grid * 255.0);
    }

    public static int HammingDistance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>
    /// Picks the best candidate window matching <paramref name="targetFrame"/> and/or <paramref name="targetTitle"/>.
    /// Returns <c>-1</c> if <paramref name="windows"/> is empty.
    /// </summary>
    public static int PickBestWindowIndex(
        IReadOnlyList<(RectD Frame, string Title)> windows,
        RectD? targetFrame,
        string? targetTitle)
    {
        if (windows is null || windows.Count == 0) return -1;
        var cleanTitle = (targetTitle ?? string.Empty).Trim().ToLowerInvariant();

        if (targetFrame is { Width: > 0, Height: > 0 } pf)
        {
            int bestIdx = -1;
            double bestScore = double.MaxValue;
            for (int idx = 0; idx < windows.Count; idx++)
            {
                var (f, title) = windows[idx];
                double delta = Math.Abs(f.Left - pf.Left) + Math.Abs(f.Top - pf.Top) +
                               Math.Abs(f.Width - pf.Width) + Math.Abs(f.Height - pf.Height);
                double score = delta;
                if (cleanTitle.Length > 0)
                {
                    var ct = (title ?? string.Empty).Trim().ToLowerInvariant();
                    if (ct.Length > 0)
                    {
                        if (ct == cleanTitle) score -= 40.0;
                        else if (ct.Contains(cleanTitle, StringComparison.Ordinal) || cleanTitle.Contains(ct, StringComparison.Ordinal)) score -= 15.0;
                    }
                }
                if (delta <= 140.0 && score < bestScore)
                {
                    bestScore = score;
                    bestIdx = idx;
                }
            }
            if (bestIdx >= 0) return bestIdx;
        }

        if (cleanTitle.Length > 0)
        {
            for (int idx = 0; idx < windows.Count; idx++)
            {
                var ct = (windows[idx].Title ?? string.Empty).Trim().ToLowerInvariant();
                if (ct == cleanTitle) return idx;
            }
            for (int idx = 0; idx < windows.Count; idx++)
            {
                var ct = (windows[idx].Title ?? string.Empty).Trim().ToLowerInvariant();
                if (ct.Length > 0 && (ct.Contains(cleanTitle, StringComparison.Ordinal) || cleanTitle.Contains(ct, StringComparison.Ordinal)))
                    return idx;
            }
        }

        return 0;
    }

    /// <summary>
    /// Selects the display index containing <paramref name="windowFrame"/>'s center (or largest intersection),
    /// falling back to <paramref name="cursor"/>, then primary display <c>0</c>.
    /// </summary>
    public static int SelectDisplayIndex(IReadOnlyList<RectD> displays, RectD? windowFrame, PointD? cursor)
    {
        if (displays is null || displays.Count == 0) return 0;

        if (windowFrame is { Width: > 0, Height: > 0 } wf)
        {
            var center = wf.Center;
            for (int i = 0; i < displays.Count; i++)
            {
                if (displays[i].Contains(center)) return i;
            }

            int bestIdx = -1;
            double bestArea = 0.0;
            for (int i = 0; i < displays.Count; i++)
            {
                double area = displays[i].Intersect(wf).Area;
                if (area > bestArea)
                {
                    bestArea = area;
                    bestIdx = i;
                }
            }
            if (bestIdx >= 0) return bestIdx;
        }

        if (cursor is { } pt)
        {
            for (int i = 0; i < displays.Count; i++)
            {
                if (displays[i].Contains(pt)) return i;
            }
        }

        return 0;
    }

    /// <summary>
    /// Clamps a requested Retina crop size into <c>[200..1200] x [160..900]</c> and bounds it inside <paramref name="displayBounds"/>.
    /// </summary>
    public static RectD ClampRetinaCrop(RectD displayBounds, PointD center, SizeD requestedSize)
    {
        if (displayBounds.IsEmpty) return RectD.Empty;

        double reqW = Math.Clamp(requestedSize.Width, 200.0, 1200.0);
        double reqH = Math.Clamp(requestedSize.Height, 160.0, 900.0);
        double cropW = Math.Min(reqW, displayBounds.Width);
        double cropH = Math.Min(reqH, displayBounds.Height);
        double originX = Math.Clamp(center.X - cropW / 2.0, displayBounds.Left, displayBounds.Right - cropW);
        double originY = Math.Clamp(center.Y - cropH / 2.0, displayBounds.Top, displayBounds.Bottom - cropH);
        return new RectD(originX, originY, cropW, cropH);
    }
}
