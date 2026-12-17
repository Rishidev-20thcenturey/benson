using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Windows.Native;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;
using Imaging = System.Drawing.Imaging;

namespace Benson.Windows.Hands;

/// <summary>
/// 30 FPS screen recorder targeting the active cursor monitor with optional 1–60 s cancellable
/// countdown and live Privacy Shield window masking (<c>#0A0A0D</c>).
/// Pipes raw BGRA frames to <c>ffmpeg.exe</c> (<c>libx264</c>, <c>.mp4</c>) when available in
/// <c>Helpers\ffmpeg.exe</c> or <c>PATH</c>; otherwise falls back cleanly to a pure-C# indexed
/// Motion-JPEG (<c>.avi</c>) writer with zero external dependencies.
/// </summary>
public sealed class WindowsScreenRecorderEngine : IScreenRecorderEngine, IDisposable
{
    private const int TargetFps = 30;
    private const int MaxWidth = 1920;

    private readonly object _lock = new();
    private CancellationTokenSource? _sessionCts;
    private Task? _recordTask;
    private string? _outputPath;
    private bool _isRecording;
    private int? _countdownSeconds;
    private Action<int?>? _onCountdownTick;
    private Action<bool>? _onRecordingChanged;
    private bool _disposed;

    public WindowsScreenRecorderEngine()
    {
    }

    public bool IsRecording
    {
        get
        {
            lock (_lock) return _isRecording;
        }
    }

    public int? CountdownSeconds
    {
        get
        {
            lock (_lock) return _countdownSeconds;
        }
    }

    public async Task<string?> StartRecordingAsync(
        int countdownSeconds = 0,
        IReadOnlySet<string>? excludedAppNames = null,
        Action<int?>? onCountdownTick = null,
        Action<bool>? onRecordingChanged = null,
        CancellationToken ct = default)
    {
        CancellationTokenSource sessionCts;
        CancellationToken sessionToken;
        int clampedCountdown = Math.Clamp(countdownSeconds, 0, 60);
        var excluded = excludedAppNames is null
            ? PrivacyAppPolicy.ParseExcludedAppNames(AppSettings.DefaultExcludedApps)
            : new HashSet<string>(excludedAppNames, StringComparer.OrdinalIgnoreCase);

        lock (_lock)
        {
            if (_disposed || _isRecording || _sessionCts is not null || ct.IsCancellationRequested)
            {
                return null;
            }
            try
            {
                sessionCts = ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : new CancellationTokenSource();
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            sessionToken = sessionCts.Token;
            _sessionCts = sessionCts;
            _onCountdownTick = onCountdownTick;
            _onRecordingChanged = onRecordingChanged;
        }

        try
        {
            if (clampedCountdown > 0)
            {
                for (int remaining = clampedCountdown; remaining >= 1; remaining--)
                {
                    if (sessionToken.IsCancellationRequested)
                    {
                        ResetState(notify: true, expectedCts: sessionCts);
                        return null;
                    }
                    lock (_lock) _countdownSeconds = remaining;
                    onCountdownTick?.Invoke(remaining);
                    await Task.Delay(1000, sessionToken).ConfigureAwait(false);
                }
                lock (_lock) _countdownSeconds = null;
                onCountdownTick?.Invoke(null);
            }

            sessionToken.ThrowIfCancellationRequested();

            Drawing.Point cursor = Win32.GetCursorPos(out var pt)
                ? new Drawing.Point(pt.X, pt.Y)
                : Drawing.Point.Empty;
            var screen = Forms.Screen.FromPoint(cursor);
            var bounds = screen.Bounds;
            if (bounds.Width < 2 || bounds.Height < 2)
            {
                ResetState(notify: true, expectedCts: sessionCts);
                return null;
            }

            int srcW = bounds.Width;
            int srcH = bounds.Height;
            int encW = srcW;
            int encH = srcH;
            if (srcW > MaxWidth)
            {
                double scale = (double)MaxWidth / srcW;
                encW = MaxWidth;
                encH = (int)Math.Round(srcH * scale);
            }
            encW = Math.Max(2, (encW / 2) * 2);
            encH = Math.Max(2, (encH / 2) * 2);

            string? ffmpegPath = FindFfmpegExecutable();
            string desktop = BensonPaths.DesktopDirectory;
            Directory.CreateDirectory(desktop);
            string ext = ffmpegPath is not null ? ".mp4" : ".avi";
            string path = BuildUniqueRecordingPath(desktop, ext);

            bool aborted = false;
            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_sessionCts, sessionCts) || sessionToken.IsCancellationRequested)
                {
                    aborted = true;
                }
                else
                {
                    _outputPath = path;
                    _isRecording = true;
                }
            }
            if (aborted)
            {
                ResetState(notify: true, expectedCts: sessionCts);
                return null;
            }

            onRecordingChanged?.Invoke(true);

            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_sessionCts, sessionCts) || sessionToken.IsCancellationRequested)
                {
                    aborted = true;
                }
                else
                {
                    _recordTask = Task.Run(() => RecordLoop(bounds, encW, encH, ffmpegPath, path, excluded, sessionCts, sessionToken), CancellationToken.None);
                }
            }
            if (aborted)
            {
                ResetState(notify: true, expectedCts: sessionCts);
                return null;
            }

            return path;
        }
        catch (OperationCanceledException)
        {
            ResetState(notify: true, expectedCts: sessionCts);
            return null;
        }
        catch
        {
            ResetState(notify: true, expectedCts: sessionCts);
            return null;
        }
    }

    public async Task<string?> StopRecordingAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        string? path;
        bool wasRecording;

        lock (_lock)
        {
            cts = _sessionCts;
            task = _recordTask;
            path = _outputPath;
            wasRecording = _isRecording;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch { }
        }

        if (cts is not null)
        {
            ResetState(notify: true, expectedCts: cts);
        }
        if (!wasRecording || string.IsNullOrEmpty(path)) return null;
        return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
    }

    private void RecordLoop(
        Drawing.Rectangle bounds,
        int encW,
        int encH,
        string? ffmpegPath,
        string outputPath,
        HashSet<string> excluded,
        CancellationTokenSource sessionCts,
        CancellationToken ct)
    {
        bool useFfmpeg = ffmpegPath is not null;
        Process? ffmpeg = null;
        Stream? ffmpegStdin = null;
        MjpegAviWriter? avi = null;
        byte[]? bgraBuf = null;
        Drawing.Bitmap? captureBmp = null;
        Drawing.Bitmap? scaledBmp = null;

        try
        {
            if (useFfmpeg)
            {
                string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath!,
                    WorkingDirectory = !string.IsNullOrEmpty(sysDir) ? sysDir : BensonPaths.DesktopDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("rawvideo");
                psi.ArgumentList.Add("-pixel_format");
                psi.ArgumentList.Add("bgra");
                psi.ArgumentList.Add("-video_size");
                psi.ArgumentList.Add($"{encW}x{encH}");
                psi.ArgumentList.Add("-framerate");
                psi.ArgumentList.Add(TargetFps.ToString());
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add("pipe:0");
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("libx264");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("ultrafast");
                psi.ArgumentList.Add("-b:v");
                psi.ArgumentList.Add("5M");
                psi.ArgumentList.Add("-pix_fmt");
                psi.ArgumentList.Add("yuv420p");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                psi.ArgumentList.Add(outputPath);

                ffmpeg = Process.Start(psi);
                if (ffmpeg is null) return;
                ffmpegStdin = ffmpeg.StandardInput.BaseStream;
                _ = DrainStreamQuietlyAsync(ffmpeg.StandardError.BaseStream);
                _ = DrainStreamQuietlyAsync(ffmpeg.StandardOutput.BaseStream);
                bgraBuf = new byte[encW * encH * 4];
            }
            else
            {
                avi = new MjpegAviWriter(outputPath, encW, encH, TargetFps);
            }

            captureBmp = new Drawing.Bitmap(bounds.Width, bounds.Height, Imaging.PixelFormat.Format32bppArgb);
            bool needScale = bounds.Width != encW || bounds.Height != encH;
            if (needScale)
            {
                scaledBmp = new Drawing.Bitmap(encW, encH, Imaging.PixelFormat.Format32bppArgb);
            }

            using var capG = Drawing.Graphics.FromImage(captureBmp);
            capG.CompositingMode = Drawing2D.CompositingMode.SourceCopy;
            capG.SmoothingMode = Drawing2D.SmoothingMode.None;
            using var scaleG = scaledBmp is not null ? Drawing.Graphics.FromImage(scaledBmp) : null;
            if (scaleG is not null)
            {
                scaleG.InterpolationMode = Drawing2D.InterpolationMode.Bilinear;
                scaleG.CompositingQuality = Drawing2D.CompositingQuality.HighSpeed;
                scaleG.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighSpeed;
            }
            using var maskBrush = new Drawing.SolidBrush(WindowsScreenVisionEngine.MaskColor);

            var blockedUnion = new HashSet<Drawing.Rectangle>();
            long frameIndex = 0;
            var clock = Stopwatch.StartNew();
            double framePeriodMs = 1000.0 / TargetFps;

            while (!ct.IsCancellationRequested)
            {
                var preBlocked = WindowsAccessibilityEngine.EnumerateExcludedWindowRects(excluded, includePrivacyBlocked: true, skipSelfProcess: false);

                try
                {
                    capG.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new Drawing.Size(bounds.Width, bounds.Height), Drawing.CopyPixelOperation.SourceCopy);
                }
                catch
                {
                    // Skip transient capture failure (e.g. secure desktop / lock screen).
                    Thread.Sleep(33);
                    continue;
                }

                var postBlocked = WindowsAccessibilityEngine.EnumerateExcludedWindowRects(excluded, includePrivacyBlocked: true, skipSelfProcess: false);
                if (preBlocked.Count > 0 || postBlocked.Count > 0)
                {
                    blockedUnion.Clear();
                    for (int i = 0; i < preBlocked.Count; i++) blockedUnion.Add(preBlocked[i]);
                    for (int i = 0; i < postBlocked.Count; i++) blockedUnion.Add(postBlocked[i]);

                    foreach (var br in blockedUnion)
                    {
                        var inter = Drawing.Rectangle.Intersect(bounds, br);
                        if (inter.Width > 0 && inter.Height > 0)
                        {
                            capG.FillRectangle(maskBrush, inter.Left - bounds.Left, inter.Top - bounds.Top, inter.Width, inter.Height);
                        }
                    }
                }

                Drawing.Bitmap outBmp = captureBmp;
                if (scaleG is not null && scaledBmp is not null)
                {
                    scaleG.DrawImage(captureBmp, 0, 0, encW, encH);
                    outBmp = scaledBmp;
                }

                if (useFfmpeg && ffmpegStdin is not null && bgraBuf is not null)
                {
                    CopyBgraInto(outBmp, bgraBuf);
                    ffmpegStdin.Write(bgraBuf, 0, bgraBuf.Length);
                }
                else if (avi is not null)
                {
                    byte[] jpeg = WindowsScreenVisionEngine.EncodeJpeg(outBmp, quality: 78);
                    if (!avi.TryWriteFrame(jpeg)) break;
                }

                frameIndex++;
                double nextTargetMs = frameIndex * framePeriodMs;
                int sleepMs = (int)(nextTargetMs - clock.Elapsed.TotalMilliseconds);
                if (sleepMs > 1)
                {
                    if (ct.WaitHandle.WaitOne(sleepMs)) break;
                }
            }
        }
        catch
        {
            // Stop cleanly on pipe break / disk error.
        }
        finally
        {
            captureBmp?.Dispose();
            scaledBmp?.Dispose();

            if (ffmpegStdin is not null)
            {
                try { ffmpegStdin.Flush(); } catch { }
                try { ffmpegStdin.Close(); } catch { }
            }
            if (ffmpeg is not null)
            {
                try
                {
                    if (!ffmpeg.WaitForExit(8000))
                    {
                        ffmpeg.Kill(entireProcessTree: true);
                    }
                }
                catch { }
                try { ffmpeg.Dispose(); } catch { }
            }
            if (avi is not null)
            {
                try { avi.Dispose(); } catch { }
            }

            ResetState(notify: true, expectedCts: sessionCts);
        }
    }

    private void ResetState(bool notify, CancellationTokenSource? expectedCts = null)
    {
        CancellationTokenSource? cts;
        Action<int?>? tickCb;
        Action<bool>? recCb;
        bool hadCountdown;
        bool hadRecording;

        lock (_lock)
        {
            if (expectedCts is not null && !ReferenceEquals(_sessionCts, expectedCts))
            {
                return;
            }
            cts = _sessionCts;
            _sessionCts = null;
            _recordTask = null;
            hadCountdown = _countdownSeconds.HasValue;
            hadRecording = _isRecording;
            _countdownSeconds = null;
            _isRecording = false;
            _outputPath = null;
            tickCb = _onCountdownTick;
            recCb = _onRecordingChanged;
            _onCountdownTick = null;
            _onRecordingChanged = null;
        }

        try { cts?.Dispose(); } catch { }
        if (notify)
        {
            if (hadCountdown) { try { tickCb?.Invoke(null); } catch { } }
            if (hadRecording) { try { recCb?.Invoke(false); } catch { } }
        }
    }

    private static void CopyBgraInto(Drawing.Bitmap bmp, byte[] dest)
    {
        var rect = new Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, Imaging.ImageLockMode.ReadOnly, Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int rowBytes = bmp.Width * 4;
            if (data.Stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, dest, 0, dest.Length);
            }
            else
            {
                for (int y = 0; y < bmp.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), dest, y * rowBytes, rowBytes);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static string BuildUniqueRecordingPath(string directory, string extension)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        string baseName = $"Benson-Recording-{stamp}";
        string candidate = Path.Combine(directory, baseName + extension);
        for (int suffix = 1; suffix <= 999 && File.Exists(candidate); suffix++)
        {
            candidate = Path.Combine(directory, $"{baseName}-{suffix}{extension}");
        }
        if (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName}-{Guid.NewGuid():N}{extension}");
        }
        return candidate;
    }

    private static string? FindFfmpegExecutable()
    {
        static string? CheckDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string trimmed = dir.Trim().Trim('"').Trim();
            if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed)) return null;
            try
            {
                string candidate = Path.Combine(trimmed, "ffmpeg.exe");
                return File.Exists(candidate) ? candidate : null;
            }
            catch
            {
                return null;
            }
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

        string?[] trustedDirs =
        [
            Path.Combine(AppContext.BaseDirectory, "Helpers"),
            programFiles,
            string.IsNullOrEmpty(programFiles) ? null : Path.Combine(programFiles, "ffmpeg", "bin"),
            programFilesX86,
            string.IsNullOrEmpty(programFilesX86) ? null : Path.Combine(programFilesX86, "ffmpeg", "bin"),
            system32
        ];
        foreach (string? dir in trustedDirs)
        {
            string? hit = CheckDir(dir);
            if (hit is not null) return hit;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string? hit = CheckDir(dir);
            if (hit is not null) return hit;
        }
        return null;
    }

    private static Task DrainStreamQuietlyAsync(Stream stream) => Task.Run(async () =>
    {
        try
        {
            var buf = new byte[4096];
            while (await stream.ReadAsync(buf).ConfigureAwait(false) > 0) { }
        }
        catch { }
    });

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { StopRecordingAsync().GetAwaiter().GetResult(); } catch { }
    }

    /// <summary>
    /// Minimal dependency-free AVI 1.0 Motion-JPEG writer with an <c>idx1</c> seek index.
    /// </summary>
    private sealed class MjpegAviWriter : IDisposable
    {
        private const long MaxAviBytes = 1_800_000_000L; // Keep 32-bit RIFF offsets safely within range.

        private readonly FileStream _fs;
        private readonly List<(uint Offset, uint Length)> _index = new(1024);
        private readonly long _riffSizePos;
        private readonly long _hdrlSizePos;
        private readonly long _hdrlBodyStart;
        private readonly long _strlSizePos;
        private readonly long _strlBodyStart;
        private readonly long _avihTotalFramesPos;
        private readonly long _avihSuggestedBufPos;
        private readonly long _strhLengthPos;
        private readonly long _strhSuggestedBufPos;
        private readonly long _moviSizePos;
        private readonly long _moviTypePos;
        private uint _maxFrameSize;
        private bool _disposed;

        public MjpegAviWriter(string path, int width, int height, int fps)
        {
            _fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 131_072);

            WriteFourCc("RIFF");
            _riffSizePos = _fs.Position;
            WriteU32(0);
            WriteFourCc("AVI ");

            WriteFourCc("LIST");
            _hdrlSizePos = _fs.Position;
            WriteU32(0);
            _hdrlBodyStart = _fs.Position;
            WriteFourCc("hdrl");

            // avih (56 bytes)
            WriteFourCc("avih");
            WriteU32(56);
            WriteU32((uint)(1_000_000 / Math.Max(1, fps)));
            WriteU32((uint)(width * height * 3));
            WriteU32(0);
            WriteU32(0x00000110); // AVIF_HASINDEX | AVIF_ISINTERLEAVED
            _avihTotalFramesPos = _fs.Position;
            WriteU32(0);
            WriteU32(0);
            WriteU32(1);
            _avihSuggestedBufPos = _fs.Position;
            WriteU32(0);
            WriteU32((uint)width);
            WriteU32((uint)height);
            WriteU32(0); WriteU32(0); WriteU32(0); WriteU32(0);

            // LIST strl
            WriteFourCc("LIST");
            _strlSizePos = _fs.Position;
            WriteU32(0);
            _strlBodyStart = _fs.Position;
            WriteFourCc("strl");

            // strh (56 bytes)
            WriteFourCc("strh");
            WriteU32(56);
            WriteFourCc("vids");
            WriteFourCc("MJPG");
            WriteU32(0);
            WriteU16(0); WriteU16(0);
            WriteU32(0);
            WriteU32(1);
            WriteU32((uint)Math.Max(1, fps));
            WriteU32(0);
            _strhLengthPos = _fs.Position;
            WriteU32(0);
            _strhSuggestedBufPos = _fs.Position;
            WriteU32(0);
            WriteU32(8000);
            WriteU32(0);
            WriteU16(0); WriteU16(0); WriteU16((ushort)width); WriteU16((ushort)height);

            // strf BITMAPINFOHEADER (40 bytes)
            WriteFourCc("strf");
            WriteU32(40);
            WriteU32(40);
            WriteU32((uint)width);
            WriteU32((uint)height);
            WriteU16(1);
            WriteU16(24);
            WriteFourCc("MJPG");
            WriteU32((uint)(width * height * 3));
            WriteU32(0); WriteU32(0); WriteU32(0); WriteU32(0);

            long strlEnd = _fs.Position;
            PatchU32(_strlSizePos, (uint)(strlEnd - _strlBodyStart));
            PatchU32(_hdrlSizePos, (uint)(strlEnd - _hdrlBodyStart));

            // LIST movi
            WriteFourCc("LIST");
            _moviSizePos = _fs.Position;
            WriteU32(0);
            _moviTypePos = _fs.Position;
            WriteFourCc("movi");
        }

        public bool TryWriteFrame(byte[] jpeg)
        {
            if (_disposed || jpeg.Length == 0) return false;
            if (_fs.Position + jpeg.Length + 16 > MaxAviBytes) return false;

            uint relOffset = (uint)(_fs.Position - _moviTypePos);
            uint len = (uint)jpeg.Length;
            WriteFourCc("00dc");
            WriteU32(len);
            _fs.Write(jpeg, 0, jpeg.Length);
            if ((len & 1) != 0) _fs.WriteByte(0);

            _index.Add((relOffset, len));
            if (len > _maxFrameSize) _maxFrameSize = len;
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                long moviEnd = _fs.Position;
                PatchU32(_moviSizePos, (uint)(moviEnd - _moviTypePos));

                WriteFourCc("idx1");
                WriteU32((uint)(_index.Count * 16));
                foreach (var (offset, length) in _index)
                {
                    WriteFourCc("00dc");
                    WriteU32(0x00000010); // AVIIF_KEYFRAME
                    WriteU32(offset);
                    WriteU32(length);
                }

                long fileEnd = _fs.Position;
                uint frames = (uint)_index.Count;
                PatchU32(_avihTotalFramesPos, frames);
                PatchU32(_avihSuggestedBufPos, _maxFrameSize);
                PatchU32(_strhLengthPos, frames);
                PatchU32(_strhSuggestedBufPos, _maxFrameSize);
                PatchU32(_riffSizePos, (uint)(fileEnd - 8));
                _fs.Flush();
            }
            catch
            {
            }
            finally
            {
                _fs.Dispose();
            }
        }

        private void WriteFourCc(string code)
        {
            Span<byte> b = stackalloc byte[4];
            Encoding.ASCII.GetBytes(code, b);
            _fs.Write(b);
        }

        private void WriteU16(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            _fs.Write(b);
        }

        private void WriteU32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            _fs.Write(b);
        }

        private void PatchU32(long pos, uint v)
        {
            long cur = _fs.Position;
            _fs.Seek(pos, SeekOrigin.Begin);
            WriteU32(v);
            _fs.Seek(cur, SeekOrigin.Begin);
        }
    }
}
