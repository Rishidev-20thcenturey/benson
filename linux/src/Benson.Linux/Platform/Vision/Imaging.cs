using System.Runtime.InteropServices;
using Benson.Core.Models;
using SkiaSharp;

namespace Benson.Linux.Platform.Vision;

/// <summary>A captured BGRA frame in Benson's global (root window) coordinates.</summary>
internal sealed class RawFrame
{
    public required byte[] Bgra { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Stride { get; init; }
    public required RectD Bounds { get; init; }
}

/// <summary>JPEG encoding, scaling and drawing on BGRA buffers with SkiaSharp (bundled with Avalonia).</summary>
internal static class Imaging
{
    public static readonly SKColor MaskColor = new(10, 10, 13); // #0A0A0D, the Windows app's mask color

    public static SKBitmap ToBitmap(byte[] bgra, int width, int height, int stride)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var bmp = new SKBitmap(info);
        IntPtr dst = bmp.GetPixels();
        int rowBytes = bmp.RowBytes;
        int copy = Math.Min(rowBytes, stride);
        for (int y = 0; y < height; y++)
            Marshal.Copy(bgra, y * stride, dst + y * rowBytes, copy);
        return bmp;
    }

    public static byte[] ToBgra(SKBitmap bmp, out int width, out int height, out int stride)
    {
        width = bmp.Width;
        height = bmp.Height;
        SKBitmap src = bmp;
        SKBitmap? converted = null;
        if (bmp.ColorType != SKColorType.Bgra8888)
        {
            converted = new SKBitmap(new SKImageInfo(bmp.Width, bmp.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            bmp.CopyTo(converted, SKColorType.Bgra8888);
            src = converted;
        }
        try
        {
            stride = width * 4;
            var result = new byte[stride * height];
            IntPtr p = src.GetPixels();
            for (int y = 0; y < height; y++)
                Marshal.Copy(p + y * src.RowBytes, result, y * stride, stride);
            return result;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    public static SKBitmap Resize(SKBitmap src, int width, int height)
    {
        var info = new SKImageInfo(Math.Max(1, width), Math.Max(1, height), SKColorType.Bgra8888, SKAlphaType.Opaque);
        var dst = src.Resize(info, SKFilterQuality.Medium);
        return dst ?? src.Copy();
    }

    public static byte[] EncodeJpeg(SKBitmap bmp, int quality)
    {
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 20, 95));
        return data.ToArray();
    }

    public static byte[] EncodePng(SKBitmap bmp)
    {
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static SKBitmap? Decode(byte[] data)
    {
        try { return SKBitmap.Decode(data); }
        catch { return null; }
    }

    public static void FillRects(SKBitmap bmp, IEnumerable<RectD> pixelRects)
    {
        using var canvas = new SKCanvas(bmp);
        using var paint = new SKPaint { Color = MaskColor, IsAntialias = false, Style = SKPaintStyle.Fill };
        foreach (var r in pixelRects)
            canvas.DrawRect((float)r.X, (float)r.Y, (float)Math.Max(1, r.Width), (float)Math.Max(1, r.Height), paint);
    }

    /// <summary>Fills rectangles directly in a BGRA buffer (used for the live frames, which are never encoded).</summary>
    public static void FillRectsBgra(byte[] bgra, int width, int height, int stride, IEnumerable<RectD> pixelRects)
    {
        foreach (var r in pixelRects)
        {
            int x0 = Math.Clamp((int)Math.Floor(r.X), 0, width);
            int y0 = Math.Clamp((int)Math.Floor(r.Y), 0, height);
            int x1 = Math.Clamp((int)Math.Ceiling(r.Right), 0, width);
            int y1 = Math.Clamp((int)Math.Ceiling(r.Bottom), 0, height);
            for (int y = y0; y < y1; y++)
            {
                int row = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int i = row + x * 4;
                    bgra[i] = MaskColor.Blue;
                    bgra[i + 1] = MaskColor.Green;
                    bgra[i + 2] = MaskColor.Red;
                    bgra[i + 3] = 255;
                }
            }
        }
    }

    public static void DrawRetryCrosshair(SKCanvas canvas, PointD pt)
    {
        using var pen = new SKPaint
        {
            Color = new SKColor(255, 46, 46, 242),
            StrokeWidth = 2.5f,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke
        };
        float cx = (float)pt.X, cy = (float)pt.Y;
        canvas.DrawCircle(cx, cy, 14f, pen);
        canvas.DrawLine(cx - 20f, cy, cx + 20f, cy, pen);
        canvas.DrawLine(cx, cy - 20f, cx, cy + 20f, pen);
    }

    /// <summary>Numbered element badges for models that click by mark (same look as the Windows app).</summary>
    public static void DrawBadges(SKCanvas canvas, IReadOnlyList<SoMBadge> badges, RectD logicalBounds, int imgW, int imgH)
    {
        double sx = imgW / logicalBounds.Width;
        double sy = imgH / logicalBounds.Height;
        var placed = new List<(float X, float Y)>(Math.Min(30, badges.Count));
        using var fill = new SKPaint { Color = new SKColor(15, 20, 36, 215), IsAntialias = true, Style = SKPaintStyle.Fill };
        using var stroke = new SKPaint { Color = new SKColor(99, 179, 255, 235), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        using var text = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
            TextSize = 11f,
            Typeface = SKTypeface.FromFamilyName(null, SKFontStyle.Bold),
            TextAlign = SKTextAlign.Center
        };

        foreach (var b in badges)
        {
            if (placed.Count >= 30) break;
            if (!logicalBounds.Contains(b.LogicalRect.Center)) continue;
            float px = (float)Math.Clamp((b.LogicalRect.Left - logicalBounds.X) * sx, 2, Math.Max(2, imgW - 24));
            float py = (float)Math.Clamp((b.LogicalRect.Top - logicalBounds.Y) * sy, 2, Math.Max(2, imgH - 16));
            if (placed.Any(p => MathF.Abs(p.X - px) < 22f && MathF.Abs(p.Y - py) < 15f)) continue;
            placed.Add((px, py));

            string label = b.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            float pillW = MathF.Max(16f, MathF.Ceiling(text.MeasureText(label)) + 4f);
            const float pillH = 14f;
            px = Math.Clamp(px, 1f, MathF.Max(1f, imgW - pillW - 1f));
            py = Math.Clamp(py, 1f, MathF.Max(1f, imgH - pillH - 1f));
            var rect = new SKRect(px, py, px + pillW, py + pillH);
            canvas.DrawRoundRect(rect, 3.5f, 3.5f, fill);
            canvas.DrawRoundRect(rect, 3.5f, 3.5f, stroke);
            canvas.DrawText(label, rect.MidX, rect.MidY + 4f, text);
        }
    }

    public static void DrawTileLabel(SKCanvas canvas, SKRect tile, string label)
    {
        using var badgeFill = new SKPaint { Color = new SKColor(10, 10, 15, 224), IsAntialias = true };
        using var badgeStroke = new SKPaint { Color = new SKColor(255, 255, 255, 62), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.9f };
        using var text = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
            TextSize = 12f,
            Typeface = SKTypeface.FromFamilyName(null, SKFontStyle.Bold),
            TextAlign = SKTextAlign.Center
        };
        float w = MathF.Max(32f, MathF.Ceiling(text.MeasureText(label)) + 10f);
        var pill = new SKRect(tile.Left + 6f, tile.Top + 6f, tile.Left + 6f + w, tile.Top + 26f);
        canvas.DrawRoundRect(pill, 6f, 6f, badgeFill);
        canvas.DrawRoundRect(pill, 6f, 6f, badgeStroke);
        canvas.DrawText(label, pill.MidX, pill.MidY + 4f, text);
    }
}
