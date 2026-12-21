using System.Diagnostics;
using System.Globalization;
using Benson.Core.Models;
using SkiaSharp;

namespace Benson.Linux.Platform.Vision;

/// <summary>
/// Optional on-device OCR through the tesseract command (package tesseract-ocr). Used for text search on
/// screen, OCR click targets and the Privacy Shield secret scan. Without it those features fall back to
/// accessibility text and the screenshot.
/// </summary>
internal static class TesseractOcr
{
    private static readonly string[] Candidates = ["/usr/bin/tesseract", "/usr/local/bin/tesseract"];
    private static readonly Lazy<string?> Binary = new(() => Candidates.FirstOrDefault(File.Exists));

    public static bool IsAvailable => Binary.Value is not null;

    public static async Task<List<OcrLine>?> RecognizeAsync(byte[] bgra, int width, int height, int stride, TimeSpan timeout, CancellationToken ct)
    {
        string? exe = Binary.Value;
        if (exe is null || width < 8 || height < 8) return null;

        byte[] png;
        using (var bmp = Imaging.ToBitmap(bgra, width, height, stride))
        {
            // Tesseract reads small UI text better at 2x; very large screens are already big enough.
            if (width < 1400)
            {
                using var up = Imaging.Resize(bmp, width * 2, height * 2);
                png = Imaging.EncodePng(up);
            }
            else
            {
                png = Imaging.EncodePng(bmp);
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "stdin", "stdout", "--psm", "11", "tsv" }) psi.ArgumentList.Add(a);
        psi.Environment["OMP_THREAD_LIMIT"] = "2";

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return null;
            var readOut = proc.StandardOutput.ReadToEndAsync(linked.Token);
            var readErr = proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.StandardInput.BaseStream.WriteAsync(png, linked.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            string tsv = await readOut.ConfigureAwait(false);
            _ = await readErr.ConfigureAwait(false);
            if (proc.ExitCode != 0) return null;
            return width < 1400 ? ParseTsv(tsv, width * 2, height * 2) : ParseTsv(tsv, width, height);
        }
        catch
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        finally
        {
            proc?.Dispose();
        }
    }

    /// <summary>
    /// Groups tesseract TSV words (level 5) into lines with bounds normalized to the image (0..1),
    /// the format the shared Privacy Shield and OCR targeting code expects.
    /// </summary>
    public static List<OcrLine> ParseTsv(string tsv, int imageWidth, int imageHeight)
    {
        var lines = new List<OcrLine>();
        if (string.IsNullOrEmpty(tsv) || imageWidth <= 0 || imageHeight <= 0) return lines;
        double invW = 1.0 / imageWidth, invH = 1.0 / imageHeight;
        var groups = new Dictionary<(int, int, int, int), List<(string Text, double L, double T, double W, double H, float Conf)>>();
        var order = new List<(int, int, int, int)>();

        foreach (var raw in tsv.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("level", StringComparison.Ordinal)) continue;
            var f = line.Split('\t');
            if (f.Length < 12 || f[0] != "5") continue;
            string text = f[11].Trim();
            if (text.Length == 0) continue;
            if (!int.TryParse(f[1], out int page) || !int.TryParse(f[2], out int block) ||
                !int.TryParse(f[3], out int par) || !int.TryParse(f[4], out int ln)) continue;
            if (!double.TryParse(f[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double left) ||
                !double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double top) ||
                !double.TryParse(f[8], NumberStyles.Float, CultureInfo.InvariantCulture, out double w) ||
                !double.TryParse(f[9], NumberStyles.Float, CultureInfo.InvariantCulture, out double h)) continue;
            float conf = float.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out float c) ? c : -1f;
            if (conf >= 0 && conf < 20) continue;
            var key = (page, block, par, ln);
            if (!groups.TryGetValue(key, out var list))
            {
                list = new();
                groups[key] = list;
                order.Add(key);
            }
            list.Add((text, left, top, w, h, conf));
        }

        foreach (var key in order)
        {
            var words = groups[key];
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            var ocrWords = new List<OcrWord>(words.Count);
            float confSum = 0;
            int confCount = 0;
            foreach (var wd in words)
            {
                double nx = Math.Clamp(wd.L * invW, 0, 1), ny = Math.Clamp(wd.T * invH, 0, 1);
                double nw = Math.Clamp(wd.W * invW, 0, 1 - nx), nh = Math.Clamp(wd.H * invH, 0, 1 - ny);
                ocrWords.Add(new OcrWord(wd.Text, new RectD(nx, ny, nw, nh)));
                minX = Math.Min(minX, nx); minY = Math.Min(minY, ny);
                maxX = Math.Max(maxX, nx + nw); maxY = Math.Max(maxY, ny + nh);
                if (wd.Conf >= 0) { confSum += wd.Conf; confCount++; }
            }
            if (maxX <= minX || maxY <= minY) continue;
            string lineText = string.Join(" ", words.Select(wd => wd.Text));
            float confidence = confCount > 0 ? Math.Clamp(confSum / confCount / 100f, 0f, 1f) : 0.8f;
            lines.Add(new OcrLine(lineText, new RectD(minX, minY, maxX - minX, maxY - minY), confidence, ocrWords));
        }
        return lines;
    }
}
