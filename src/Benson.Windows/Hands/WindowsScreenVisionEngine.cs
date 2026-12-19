using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Benson.Core.Abstractions;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.Vision;
using Benson.Windows.Audio;
using Benson.Windows.Native;
using NAudio.Wave;
using CoreOcrLine = Benson.Core.Models.OcrLine;
using CoreOcrWord = Benson.Core.Models.OcrWord;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;
using Imaging = System.Drawing.Imaging;
using WinImaging = Windows.Graphics.Imaging;
using WinOcr = Windows.Media.Ocr;

namespace Benson.Windows.Hands;

/// <summary>
/// Dynamic-FPS screen capture, Privacy Shield redaction, local Windows OCR, and optional
/// RAM-only WASAPI loopback system audio ring buffer.
/// </summary>
public sealed class WindowsScreenVisionEngine : IScreenVisionEngine
{
    private const int IdleIntervalMs = 500;   // 2 FPS awake idle
    private const int ActiveIntervalMs = 83;  // ~12 FPS acting / settle boost
    private const int OcrCacheMaxAgeMs = 800;

    internal static readonly Drawing.Color MaskColor = Drawing.Color.FromArgb(255, 10, 10, 13); // #0A0A0D
    private static readonly Imaging.ImageCodecInfo? JpegCodec = Imaging.ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => c.FormatID == Imaging.ImageFormat.Jpeg.Guid);

    private readonly object _lock = new();
    private readonly object _ocrInitLock = new();
    private readonly object _audioLock = new();
    private readonly LinearPcm16kResampler _loopbackResampler = new();

    private CancellationTokenSource? _liveCts;
    private Task? _liveTask;
    private bool _isActingHighFps;
    private int _settleHighFpsCount;
    private HashSet<string> _excludedApps = new(StringComparer.OrdinalIgnoreCase);

    // Newest raw BGRA frame. Readers take it with Share(); the live loop refills only frames nobody took.
    private readonly FrameBufferSlot _latestFrame = new();
    private int _latestWidth;
    private int _latestHeight;
    private int _latestStride;
    private RectD _latestBounds = RectD.Empty;
    private ulong _latestDHash;
    private ulong _lastHash;
    private ulong _rawFrameSeq;
    private long _latestCapturedTickMs;
    private long _minValidTickMs;
    private bool _latestPrivacyShieldEnabled;
    private string _latestExcludedKey = string.Empty;

    private WinOcr.OcrEngine? _ocrEngine;
    private bool _ocrInitAttempted;
    private long _invalidationGen;
    private (List<CoreOcrLine> Lines, ulong DHash, RectD Bounds, ulong RawFrameSeq, long CapturedTickMs, bool PrivacyShieldEnabled, string ExcludedKey)? _ocrCache;
    private (List<CoreOcrLine> Lines, ulong DHash, RectD Bounds, long CapturedTickMs)? _lastFrameOcrCache;
    private List<ScreenHistoryKeyframe> _historyRing = [];
    private double? _lastHistoryRecordedSec;
    private ulong? _lastHistoryDHash;

    // RAM-only circular buffer for optional system audio loopback (16 kHz mono Int16).
    private WasapiLoopbackCapture? _loopback;
    private short[]? _sysAudioRing;
    private long _sysAudioWritten;
    private bool _disposed;

    public WindowsScreenVisionEngine()
    {
    }

    public bool HasPermission => true;

    public void StartLiveBuffer(
        bool includeSystemAudio = false,
        int systemAudioSeconds = 90,
        IReadOnlySet<string>? excludedAppNames = null)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (excludedAppNames is not null)
            {
                _excludedApps = new HashSet<string>(excludedAppNames, StringComparer.OrdinalIgnoreCase);
                _minValidTickMs = Environment.TickCount64 + 1;
                ClearCachedFramesLocked();
                ClearScreenHistoryLocked();
            }
            if (_liveCts is null || _liveCts.IsCancellationRequested)
            {
                _liveCts = new CancellationTokenSource();
                var ct = _liveCts.Token;
                _liveTask = Task.Run(() => LiveCaptureLoopAsync(ct), ct);
            }
        }

        if (includeSystemAudio)
        {
            StartSystemAudio(systemAudioSeconds);
        }
        else
        {
            StopSystemAudio();
        }
    }

    public void StopLiveBuffer()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _liveCts;
            _liveCts = null;
            _liveTask = null;
            ClearCachedFramesLocked();
            ClearScreenHistoryLocked();
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
        StopSystemAudio();
    }

    public void SetActingHighFps(bool high)
    {
        lock (_lock)
        {
            _isActingHighFps = high;
        }
    }

    public void InvalidateBuffer()
    {
        lock (_lock)
        {
            _minValidTickMs = Environment.TickCount64 + 1;
            ClearCachedFramesLocked();
        }
    }

    public void UpdateExcludedApps(IReadOnlySet<string> excludedAppNames)
    {
        lock (_lock)
        {
            _excludedApps = excludedAppNames is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(excludedAppNames, StringComparer.OrdinalIgnoreCase);
            _minValidTickMs = Environment.TickCount64 + 1;
            ClearCachedFramesLocked();
            ClearScreenHistoryLocked();
        }
    }

    public void ClearScreenHistory()
    {
        lock (_lock)
        {
            ClearScreenHistoryLocked();
        }
    }

    public int ScreenHistoryCount
    {
        get
        {
            lock (_lock) return _historyRing.Count;
        }
    }

    private void ClearScreenHistoryLocked()
    {
        _historyRing.Clear();
        _lastHistoryRecordedSec = null;
        _lastHistoryDHash = null;
    }

    private static double NowMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void ClearCachedFramesLocked()
    {
        _latestFrame.Clear();
        _latestWidth = 0;
        _latestHeight = 0;
        _latestStride = 0;
        _latestBounds = RectD.Empty;
        _latestDHash = 0;
        _latestCapturedTickMs = 0;
        _latestPrivacyShieldEnabled = false;
        _latestExcludedKey = string.Empty;
        _ocrCache = null;
        _lastFrameOcrCache = null;
        _invalidationGen++;
    }

    public ulong CurrentRingHash()
    {
        lock (_lock)
        {
            return _latestDHash != 0 ? _latestDHash : _lastHash;
        }
    }

    public ulong CurrentRoiHash(PointD center, int size = 160)
    {
        int clamped = Math.Clamp(size, 16, 1024);
        byte[]? bgra;
        int w, h, stride;
        RectD bounds;
        long capturedAt;
        bool cachedPrivacy;
        string cachedExcludedKey;
        string currentExcludedKey;

        lock (_lock)
        {
            bgra = _latestFrame.Share();
            w = _latestWidth;
            h = _latestHeight;
            stride = _latestStride;
            bounds = _latestBounds;
            capturedAt = _latestCapturedTickMs;
            cachedPrivacy = _latestPrivacyShieldEnabled;
            cachedExcludedKey = _latestExcludedKey;
            currentExcludedKey = ComputeExcludedKey(_excludedApps);
        }

        // For tight ROIs (small toggles/checkboxes <= 64px) or stale ring frames, capture the region live
        // so subtle local state flips are never masked by ring-buffer lag.
        bool allowRingReuse = clamped > 64 &&
                              bgra is not null &&
                              cachedPrivacy &&
                              (Environment.TickCount64 - capturedAt) <= 120 &&
                              string.Equals(cachedExcludedKey, currentExcludedKey, StringComparison.Ordinal) &&
                              w >= 9 && h >= 8 &&
                              bounds.Contains(center);

        if (allowRingReuse)
        {
            int rx = (int)Math.Round(center.X - bounds.X - clamped / 2.0);
            int ry = (int)Math.Round(center.Y - bounds.Y - clamped / 2.0);
            return VisionMath.ComputeRoiDHashBgra(bgra!, w, h, stride, new RectI(rx, ry, clamped, clamped));
        }

        var rect = new Drawing.Rectangle(
            (int)Math.Round(center.X - clamped / 2.0),
            (int)Math.Round(center.Y - clamped / 2.0),
            clamped,
            clamped);
        using var cap = CaptureRegionToBitmap(rect, GetExcludedSnapshot(), includePrivacyBlocked: true);
        return cap is null ? 0UL : ComputeBitmapDHash(cap);
    }

    public double? RegionLuminance(RectD logicalRect)
    {
        if (logicalRect.IsEmpty) return null;

        byte[]? bgra;
        int w, h, stride;
        RectD bounds;
        bool cachedPrivacy;
        string cachedExcludedKey;
        string currentExcludedKey;
        lock (_lock)
        {
            bgra = _latestFrame.Share();
            w = _latestWidth;
            h = _latestHeight;
            stride = _latestStride;
            bounds = _latestBounds;
            cachedPrivacy = _latestPrivacyShieldEnabled;
            cachedExcludedKey = _latestExcludedKey;
            currentExcludedKey = ComputeExcludedKey(_excludedApps);
        }

        if (bgra is not null && cachedPrivacy &&
            string.Equals(cachedExcludedKey, currentExcludedKey, StringComparison.Ordinal) &&
            w > 0 && h > 0 && bounds.Intersects(logicalRect))
        {
            var inter = bounds.Intersect(logicalRect);
            var roi = new RectI(
                (int)Math.Floor(inter.X - bounds.X),
                (int)Math.Floor(inter.Y - bounds.Y),
                Math.Max(1, (int)Math.Ceiling(inter.Width)),
                Math.Max(1, (int)Math.Ceiling(inter.Height)));
            return VisionMath.ComputeRegionLuminanceBgra(bgra, w, h, stride, roi);
        }

        int cw = Math.Clamp((int)Math.Ceiling(logicalRect.Width), 1, 640);
        int ch = Math.Clamp((int)Math.Ceiling(logicalRect.Height), 1, 640);
        var rect = new Drawing.Rectangle((int)Math.Floor(logicalRect.X), (int)Math.Floor(logicalRect.Y), cw, ch);
        using var bmp = CaptureRegionToBitmap(rect, GetExcludedSnapshot(), includePrivacyBlocked: true);
        if (bmp is null) return null;

        byte[] pixels = CopyBitmapToBgra(bmp, out int bw, out int bh, out int bs);
        return VisionMath.ComputeRegionLuminanceBgra(pixels, bw, bh, bs, new RectI(0, 0, bw, bh));
    }

    public async Task<CapturedFrame> CaptureActiveContextAsync(
        bool preferActiveWindow = false,
        int? frontmostPid = null,
        PointD? cursorGlobalPoint = null,
        bool privacyShieldEnabled = true,
        IReadOnlySet<string>? excludedAppNames = null,
        IReadOnlyList<RectD>? secureFieldGlobalRects = null,
        int maxWidth = 1280,
        int jpegQuality = 65,
        PointD? retinaCropCenter = null,
        SizeD? retinaCropSize = null,
        PointD? retryMarkerLogical = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();

        IReadOnlySet<string> excluded = excludedAppNames ?? GetExcludedSnapshot();
        string excludedKey = ComputeExcludedKey(excluded);
        int quality = Math.Clamp(jpegQuality, 20, 95);
        int maxLongEdge = Math.Max(2560, ScreenshotPolicy.HighResMaxLongEdge);
        int targetMaxW = Math.Clamp(maxWidth, 320, maxLongEdge);

        RectD[] displayRects = GetDisplayRects();
        if (displayRects.Length == 0)
        {
            return new CapturedFrame([], RectD.Empty, SizeD.Zero, 0UL, (int)sw.ElapsedMilliseconds, false, 0);
        }

        bool frontmostBlocked = IsFrontmostSelfOrBlocked(frontmostPid, excluded);
        RectD? activeWindowRect = TryResolveWindowRect(frontmostPid);
        RectD captureRect;
        bool isWindowCrop = false;

        if (retinaCropCenter is { } cropCenter)
        {
            int dIdx = VisionMath.SelectDisplayIndex(displayRects, null, cropCenter);
            var reqSize = retinaCropSize ?? new SizeD(640, 640);
            captureRect = VisionMath.ClampRetinaCrop(displayRects[dIdx], cropCenter, reqSize);
            if (captureRect.IsEmpty) captureRect = displayRects[dIdx];
            isWindowCrop = true;
        }
        else if (preferActiveWindow && !frontmostBlocked && activeWindowRect is { Width: >= 200, Height: >= 140 } wr)
        {
            captureRect = wr;
            isWindowCrop = true;
        }
        else
        {
            int dIdx = VisionMath.SelectDisplayIndex(displayRects, activeWindowRect, cursorGlobalPoint);
            captureRect = displayRects[dIdx];
        }

        var gdiRect = new Drawing.Rectangle(
            (int)Math.Round(captureRect.X),
            (int)Math.Round(captureRect.Y),
            Math.Max(1, (int)Math.Round(captureRect.Width)),
            Math.Max(1, (int)Math.Round(captureRect.Height)));
        var logicalBounds = new RectD(gdiRect.X, gdiRect.Y, gdiRect.Width, gdiRect.Height);

        long captureStartTick = Environment.TickCount64;
        long invGenAtStart;
        lock (_lock) invGenAtStart = _invalidationGen;
        using var rawBmp = CaptureRegionToBitmap(gdiRect, excluded, includePrivacyBlocked: privacyShieldEnabled, out int maskedWindows);
        if (rawBmp is null)
        {
            return new CapturedFrame([], logicalBounds, SizeD.Zero, 0UL, (int)sw.ElapsedMilliseconds, isWindowCrop, maskedWindows);
        }

        byte[] rawBgra = CopyBitmapToBgra(rawBmp, out int rw, out int rh, out int rStride);
        ulong dHash = VisionMath.ComputeDHashBgra(rawBgra, rw, rh, rStride);

        ulong capturedSeq = 0;
        if (!isWindowCrop)
        {
            long now = Environment.TickCount64;
            lock (_lock)
            {
                if (captureStartTick >= _minValidTickMs)
                {
                    _lastHash = dHash;
                    // Shared: this method keeps reading rawBgra for OCR below, so it must never be refilled.
                    _latestFrame.Publish(rawBgra, shared: true);
                    _latestWidth = rw;
                    _latestHeight = rh;
                    _latestStride = rStride;
                    _latestBounds = logicalBounds;
                    _latestDHash = dHash;
                    _latestCapturedTickMs = now;
                    _latestPrivacyShieldEnabled = privacyShieldEnabled;
                    _latestExcludedKey = excludedKey;
                    _rawFrameSeq++;
                    capturedSeq = _rawFrameSeq;
                }
            }
        }
        else
        {
            lock (_lock)
            {
                if (captureStartTick >= _minValidTickMs) _lastHash = dHash;
            }
        }

        int redactedCount = maskedWindows;
        var extraPixelBoxes = new List<RectD>();

        // 1. Apply UIA secure field rects with padding to cover focus rings / glyph overhangs.
        if (privacyShieldEnabled && secureFieldGlobalRects is { Count: > 0 })
        {
            const double padX = 6.0;
            const double padY = 4.0;
            foreach (var sr in secureFieldGlobalRects)
            {
                if (!logicalBounds.Intersects(sr)) continue;
                double x = Math.Max(0.0, sr.X - logicalBounds.X - padX);
                double y = Math.Max(0.0, sr.Y - logicalBounds.Y - padY);
                double right = Math.Min(rw, sr.Right - logicalBounds.X + padX);
                double bottom = Math.Min(rh, sr.Bottom - logicalBounds.Y + padY);
                if (right > x && bottom > y)
                {
                    extraPixelBoxes.Add(new RectD(x, y, right - x, bottom - y));
                }
            }
            redactedCount += extraPixelBoxes.Count;
        }

        // 2. Run OCR secret scan on the sharp native buffer (requiring exact rawFrameSeq match for cache reuse).
        if (privacyShieldEnabled && !ct.IsCancellationRequested)
        {
            List<CoreOcrLine>? lines = TryGetCachedOcrLines(logicalBounds, dHash, capturedSeq, privacyShieldEnabled, excludedKey);
            if (lines is null)
            {
                lines = await RunOcrAsync(rawBgra, rw, rh, ct).ConfigureAwait(false);
                if (lines is not null)
                {
                    if (!isWindowCrop && capturedSeq != 0)
                    {
                        CacheOcrLines(lines, dHash, logicalBounds, capturedSeq, privacyShieldEnabled, excludedKey, captureStartTick);
                    }
                    lock (_lock)
                    {
                        if (_invalidationGen == invGenAtStart && dHash != 0)
                        {
                            _lastFrameOcrCache = (lines, dHash, logicalBounds, Environment.TickCount64);
                        }
                    }
                }
            }
            if (lines is { Count: > 0 })
            {
                var secretBoxes = PrivacyRedactor.ComputeSecretRedactionBoxes(lines, rw, rh);
                if (secretBoxes.Count > 0)
                {
                    extraPixelBoxes.AddRange(secretBoxes);
                    redactedCount += secretBoxes.Count;
                }
            }
        }

        if (extraPixelBoxes.Count > 0)
        {
            using var g = Drawing.Graphics.FromImage(rawBmp);
            g.CompositingMode = Drawing2D.CompositingMode.SourceCopy;
            g.SmoothingMode = Drawing2D.SmoothingMode.None;
            using var brush = new Drawing.SolidBrush(MaskColor);
            foreach (var box in extraPixelBoxes)
            {
                g.FillRectangle(brush, (float)box.X, (float)box.Y, (float)Math.Max(1, box.Width), (float)Math.Max(1, box.Height));
            }
        }

        // 3. Scale down cleanly if wider than maxWidth or taller than high-res long-edge limit.
        int encW = rw;
        int encH = rh;
        Drawing.Bitmap targetBmp = rawBmp;
        Drawing.Bitmap? scaledBmp = null;
        try
        {
            if (rw > targetMaxW || rh > maxLongEdge)
            {
                double scale = Math.Min((double)targetMaxW / rw, (double)maxLongEdge / rh);
                encW = Math.Max(1, (int)Math.Round(rw * scale));
                encH = Math.Max(1, (int)Math.Round(rh * scale));
                scaledBmp = ResizeBitmap(rawBmp, encW, encH);
                targetBmp = scaledBmp;
            }

            PointD? retryInImg = null;
            if (retryMarkerLogical is { } retryPt && logicalBounds.Contains(retryPt))
            {
                retryInImg = new PointD(
                    ((retryPt.X - logicalBounds.X) / logicalBounds.Width) * encW,
                    ((retryPt.Y - logicalBounds.Y) / logicalBounds.Height) * encH);
                using var g = Drawing.Graphics.FromImage(targetBmp);
                g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
                DrawRetryCrosshair(g, retryInImg.Value);
            }

            PointD? cursorInImg = null;
            if (cursorGlobalPoint is { } curPt && logicalBounds.Contains(curPt))
            {
                cursorInImg = new PointD(
                    ((curPt.X - logicalBounds.X) / logicalBounds.Width) * encW,
                    ((curPt.Y - logicalBounds.Y) / logicalBounds.Height) * encH);
            }

            byte[] jpeg = EncodeJpeg(targetBmp, quality);
            return new CapturedFrame(
                jpeg,
                logicalBounds,
                new SizeD(encW, encH),
                dHash,
                (int)sw.ElapsedMilliseconds,
                isWindowCrop,
                redactedCount,
                cursorInImg,
                retryInImg);
        }
        finally
        {
            scaledBmp?.Dispose();
        }
    }

    public Task<CapturedFrame> ApplyMasksAndReencodeAsync(
        CapturedFrame baseFrame,
        IReadOnlyList<RectD> extraBlockedLogicalRects,
        IReadOnlyList<SoMBadge>? badges = null,
        PointD? retryMarkerLogical = null,
        int jpegQuality = 65,
        CancellationToken ct = default)
    {
        bool hasMasks = extraBlockedLogicalRects is { Count: > 0 };
        bool hasBadges = badges is { Count: > 0 };
        bool hasRetry = retryMarkerLogical.HasValue && baseFrame.LogicalBounds.Contains(retryMarkerLogical.Value);
        if ((!hasMasks && !hasBadges && !hasRetry) || baseFrame.JpegData.Length == 0 || baseFrame.LogicalBounds.IsEmpty)
        {
            return Task.FromResult(baseFrame);
        }

        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        using var ms = new MemoryStream(baseFrame.JpegData, writable: false);
        using var decoded = new Drawing.Bitmap(ms);
        using var canvas = new Drawing.Bitmap(decoded.Width, decoded.Height, Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(canvas))
        {
            g.DrawImageUnscaled(decoded, 0, 0);
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;

            double sx = canvas.Width / baseFrame.LogicalBounds.Width;
            double sy = canvas.Height / baseFrame.LogicalBounds.Height;
            int addedMasks = 0;

            if (hasMasks)
            {
                using var brush = new Drawing.SolidBrush(MaskColor);
                foreach (var r in extraBlockedLogicalRects)
                {
                    if (!baseFrame.LogicalBounds.Intersects(r)) continue;
                    float x = (float)((r.X - baseFrame.LogicalBounds.X) * sx);
                    float y = (float)((r.Y - baseFrame.LogicalBounds.Y) * sy);
                    float w = (float)Math.Max(1, r.Width * sx);
                    float h = (float)Math.Max(1, r.Height * sy);
                    g.FillRectangle(brush, x, y, w, h);
                    addedMasks++;
                }
            }

            if (hasBadges && badges is not null)
            {
                DrawSoMBadges(g, badges, baseFrame.LogicalBounds, canvas.Width, canvas.Height);
            }

            PointD? retryInImg = baseFrame.RetryMarkerInImage;
            if (hasRetry && retryMarkerLogical is { } rPt)
            {
                retryInImg = new PointD(
                    (rPt.X - baseFrame.LogicalBounds.X) * sx,
                    (rPt.Y - baseFrame.LogicalBounds.Y) * sy);
                DrawRetryCrosshair(g, retryInImg.Value);
            }

            byte[] jpeg = EncodeJpeg(canvas, Math.Clamp(jpegQuality, 20, 95));
            ulong dHash = ComputeBitmapDHash(canvas);
            return Task.FromResult(baseFrame with
            {
                JpegData = jpeg,
                EncodedSize = new SizeD(canvas.Width, canvas.Height),
                DHash = dHash,
                CaptureMs = baseFrame.CaptureMs + (int)sw.ElapsedMilliseconds,
                RedactedCount = baseFrame.RedactedCount + addedMasks,
                RetryMarkerInImage = retryInImg
            });
        }
    }

    public Task WaitForScreenSettleAsync(
        ulong baselineHash,
        int maxWaitMs = 1500,
        bool isHover = false,
        CancellationToken ct = default) =>
        WaitForScreenSettleAsync(baselineHash, maxWaitMs, isHover, isHover ? 140 : 160, ct);

    public async Task WaitForScreenSettleAsync(
        ulong baselineHash,
        int maxWaitMs,
        bool isHover,
        int idleSettleMs,
        CancellationToken ct = default)
    {
        int capMs = Math.Clamp(maxWaitMs, 100, 10_000);
        int noChangeExitMs = isHover ? Math.Min(350, capMs) : 650;
        int clampedIdleMs = Math.Clamp(idleSettleMs, 60, capMs);

        bool hasRing;
        ulong initialSeq;
        ulong initialHash;
        lock (_lock)
        {
            hasRing = _liveCts is not null && !_liveCts.IsCancellationRequested;
            initialSeq = _rawFrameSeq;
            initialHash = _latestDHash;
            if (hasRing) _settleHighFpsCount++;
        }

        if (hasRing)
        {
            try
            {
                ulong effectiveBaseline = baselineHash != 0 ? baselineHash : initialHash;
                bool alreadyChanged = baselineHash != 0 && initialHash != 0 &&
                                      VisionMath.HammingDistance(initialHash, baselineHash) > 2;
                ulong lastSeq = initialSeq;
                ulong stableHash = alreadyChanged ? initialHash : effectiveBaseline;
                bool sawChange = alreadyChanged;
                int consecutiveMotion = 0;
                int idleMs = 0;
                int elapsed = 0;
                const int pollMs = 50;

                while (elapsed < capMs && !ct.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, ct).ConfigureAwait(false);
                    elapsed += pollMs;

                    ulong seq;
                    ulong hash;
                    lock (_lock)
                    {
                        seq = _rawFrameSeq;
                        hash = _latestDHash;
                    }

                    if (seq == lastSeq)
                    {
                        idleMs += pollMs;
                        if (sawChange && idleMs >= clampedIdleMs) return;
                        if (!sawChange && elapsed >= noChangeExitMs) return;
                        continue;
                    }
                    lastSeq = seq;

                    if (!sawChange)
                    {
                        if (hash != 0 && effectiveBaseline != 0 && VisionMath.HammingDistance(hash, effectiveBaseline) > 2)
                        {
                            sawChange = true;
                            stableHash = hash;
                            consecutiveMotion = 0;
                            idleMs = 0;
                        }
                        else if (hash != 0 && effectiveBaseline == 0)
                        {
                            effectiveBaseline = hash;
                            stableHash = hash;
                            idleMs = 0;
                        }
                        else if (elapsed >= noChangeExitMs)
                        {
                            return;
                        }
                        else
                        {
                            idleMs += pollMs;
                        }
                    }
                    else
                    {
                        if (hash != 0 && stableHash != 0 && VisionMath.HammingDistance(hash, stableHash) <= 2)
                        {
                            return;
                        }
                        if (hash != 0) stableHash = hash;
                        consecutiveMotion++;
                        idleMs = 0;
                        if (consecutiveMotion >= 4)
                        {
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                lock (_lock)
                {
                    _settleHighFpsCount = Math.Max(0, _settleHighFpsCount - 1);
                }
            }
            return;
        }

        // Cold fallback when live buffer is not running.
        try
        {
            int initialDelay = Math.Min(capMs, isHover ? 160 : 240);
            await Task.Delay(initialDelay, ct).ConfigureAwait(false);
            int elapsed = initialDelay;
            ulong prev = QuickCaptureDisplayHash();
            int changing = 0;

            while (elapsed + 180 <= capMs && !ct.IsCancellationRequested)
            {
                await Task.Delay(180, ct).ConfigureAwait(false);
                elapsed += 180;
                ulong curr = QuickCaptureDisplayHash();
                if (prev != 0 && curr != 0)
                {
                    if (VisionMath.HammingDistance(prev, curr) <= 2) return;
                    changing++;
                    if (changing >= 3) return;
                }
                prev = curr;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task WaitForScrollSettleAsync(int maxWaitMs = 380, CancellationToken ct = default)
    {
        int capMs = Math.Clamp(maxWaitMs, 0, 2000);
        if (capMs == 0) return;

        bool hasRing;
        ulong lastSeq;
        ulong prevHash;
        lock (_lock)
        {
            hasRing = _liveCts is not null && !_liveCts.IsCancellationRequested;
            lastSeq = _rawFrameSeq;
            prevHash = _latestDHash;
            if (hasRing) _settleHighFpsCount++;
        }

        try
        {
            int initialDelay = Math.Min(100, capMs);
            await Task.Delay(initialDelay, ct).ConfigureAwait(false);
            if (!hasRing || initialDelay >= capMs) return;

            int elapsed = initialDelay;
            int idleMs = 0;
            const int pollMs = 50;
            while (elapsed < capMs && !ct.IsCancellationRequested)
            {
                await Task.Delay(pollMs, ct).ConfigureAwait(false);
                elapsed += pollMs;

                ulong seq;
                ulong hash;
                lock (_lock)
                {
                    seq = _rawFrameSeq;
                    hash = _latestDHash;
                }

                if (seq == lastSeq)
                {
                    idleMs += pollMs;
                    if (idleMs >= 140) return;
                    continue;
                }

                lastSeq = seq;
                idleMs = 0;
                if (hash != 0 && prevHash != 0 && VisionMath.HammingDistance(hash, prevHash) <= 2)
                {
                    return;
                }
                if (hash != 0) prevHash = hash;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (hasRing)
            {
                lock (_lock)
                {
                    _settleHighFpsCount = Math.Max(0, _settleHighFpsCount - 1);
                }
            }
        }
    }

    public IReadOnlyList<CoreOcrLine>? CachedOcrLinesForFrame(ulong dHash, RectD logicalBounds)
    {
        if (dHash == 0 || logicalBounds.IsEmpty) return null;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_lastFrameOcrCache is { } last &&
                last.DHash == dHash &&
                last.Bounds == logicalBounds &&
                now - last.CapturedTickMs < 30_000)
            {
                return last.Lines;
            }
            if (_ocrCache is { } cached &&
                cached.DHash == dHash &&
                cached.Bounds == logicalBounds &&
                now - cached.CapturedTickMs < OcrCacheMaxAgeMs)
            {
                return cached.Lines;
            }
            return null;
        }
    }

    public async Task<OcrHit?> FindTextOnScreenAsync(
        string query,
        bool privacyShieldEnabled = true,
        PointD? nearPoint = null,
        bool accurate = false,
        CancellationToken ct = default)
    {
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return null;

        byte[]? bgra;
        int w, h;
        ulong hash;
        ulong ringSeq;
        RectD bounds;
        long capturedAt;
        bool cachedPrivacy;
        string cachedExcludedKey;
        HashSet<string> excluded;
        string excludedKey;

        lock (_lock)
        {
            excluded = [.. _excludedApps];
            excludedKey = ComputeExcludedKey(excluded);
            bgra = _latestFrame.Share();
            w = _latestWidth;
            h = _latestHeight;
            hash = _latestDHash;
            ringSeq = _rawFrameSeq;
            bounds = _latestBounds;
            capturedAt = _latestCapturedTickMs;
            cachedPrivacy = _latestPrivacyShieldEnabled;
            cachedExcludedKey = _latestExcludedKey;
        }

        long now = Environment.TickCount64;
        bool privacyCompatible = cachedPrivacy == privacyShieldEnabled &&
                                 string.Equals(cachedExcludedKey, excludedKey, StringComparison.Ordinal);
        bool ringFresh = bgra is not null && privacyCompatible && w > 0 && h > 0 && !bounds.IsEmpty && (now - capturedAt) < 1200;

        long frameStartTick = capturedAt;
        if (!ringFresh || (nearPoint is { } np && !bounds.Contains(np)))
        {
            ringFresh = false;
            ringSeq = 0;
            var displays = GetDisplayRects();
            if (displays.Length == 0) return null;
            int idx = VisionMath.SelectDisplayIndex(displays, null, nearPoint);
            bounds = displays[idx];
            var gdi = new Drawing.Rectangle((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height);
            frameStartTick = Environment.TickCount64;
            using var bmp = CaptureRegionToBitmap(gdi, excluded, includePrivacyBlocked: privacyShieldEnabled);
            if (bmp is null) return null;
            bgra = CopyBitmapToBgra(bmp, out w, out h, out int stride);
            hash = VisionMath.ComputeDHashBgra(bgra, w, h, stride);
        }

        if (!accurate && ringFresh && ringSeq != 0)
        {
            var cached = TryGetCachedOcrLines(bounds, hash, ringSeq, privacyShieldEnabled, excludedKey);
            if (cached is not null)
            {
                return PrivacyRedactor.SearchLines(cached, q, bounds, privacyShieldEnabled, nearPoint);
            }
        }

        var lines = await RunOcrAsync(bgra!, w, h, ct).ConfigureAwait(false);
        if (lines is null || lines.Count == 0) return null;
        if (ringSeq != 0)
        {
            CacheOcrLines(lines, hash, bounds, ringSeq, privacyShieldEnabled, excludedKey, frameStartTick);
        }
        return PrivacyRedactor.SearchLines(lines, q, bounds, privacyShieldEnabled, nearPoint);
    }

    public async Task<IReadOnlyList<OcrTextTarget>> ExtractOcrTargetsAsync(
        bool privacyShieldEnabled = true,
        bool accurate = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        byte[]? bgra;
        int w, h;
        ulong hash;
        ulong ringSeq;
        RectD bounds;
        long capturedAt;
        bool cachedPrivacy;
        string cachedExcludedKey;
        HashSet<string> excluded;
        string excludedKey;

        lock (_lock)
        {
            excluded = [.. _excludedApps];
            excludedKey = ComputeExcludedKey(excluded);
            bgra = _latestFrame.Share();
            w = _latestWidth;
            h = _latestHeight;
            hash = _latestDHash;
            ringSeq = _rawFrameSeq;
            bounds = _latestBounds;
            capturedAt = _latestCapturedTickMs;
            cachedPrivacy = _latestPrivacyShieldEnabled;
            cachedExcludedKey = _latestExcludedKey;
        }

        long now = Environment.TickCount64;
        bool privacyCompatible = cachedPrivacy == privacyShieldEnabled &&
                                 string.Equals(cachedExcludedKey, excludedKey, StringComparison.Ordinal);
        bool ringFresh = bgra is not null && privacyCompatible && w > 0 && h > 0 && !bounds.IsEmpty && (now - capturedAt) < 1200;

        long frameStartTick = capturedAt;
        if (!ringFresh || accurate)
        {
            ringFresh = false;
            ringSeq = 0;
            var displays = GetDisplayRects();
            if (displays.Length == 0) return Array.Empty<OcrTextTarget>();
            PointD? cursor = Win32.GetCursorPos(out var pt) ? new PointD(pt.X, pt.Y) : null;
            RectD? fgRect = TryResolveWindowRect(null);
            int idx = VisionMath.SelectDisplayIndex(displays, fgRect, cursor);
            bounds = displays[idx];
            var gdi = new Drawing.Rectangle((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height);
            frameStartTick = Environment.TickCount64;
            using var bmp = CaptureRegionToBitmap(gdi, excluded, includePrivacyBlocked: privacyShieldEnabled);
            if (bmp is null) return Array.Empty<OcrTextTarget>();
            bgra = CopyBitmapToBgra(bmp, out w, out h, out int stride);
            hash = VisionMath.ComputeDHashBgra(bgra, w, h, stride);
        }

        List<CoreOcrLine>? lines = null;
        if (!accurate && ringFresh && ringSeq != 0)
        {
            lines = TryGetCachedOcrLines(bounds, hash, ringSeq, privacyShieldEnabled, excludedKey);
        }

        if (lines is null)
        {
            lines = await RunOcrAsync(bgra!, w, h, ct).ConfigureAwait(false);
            if (lines is null || lines.Count == 0) return Array.Empty<OcrTextTarget>();
            if (ringSeq != 0)
            {
                CacheOcrLines(lines, hash, bounds, ringSeq, privacyShieldEnabled, excludedKey, frameStartTick);
            }
        }

        var targets = new List<OcrTextTarget>(lines.Count);
        foreach (var line in lines)
        {
            string text = (line.Text ?? string.Empty).Trim();
            if (text.Length == 0) continue;
            if (privacyShieldEnabled && PrivacyRedactor.ContainsSecret(text)) continue;

            double lx = bounds.X + line.NormalizedBounds.X * bounds.Width;
            double ly = bounds.Y + line.NormalizedBounds.Y * bounds.Height;
            double lw = line.NormalizedBounds.Width * bounds.Width;
            double lh = line.NormalizedBounds.Height * bounds.Height;
            if (lw < 1.0 || lh < 1.0) continue;

            var logicalRect = new RectD(lx, ly, lw, lh);
            targets.Add(new OcrTextTarget(text, logicalRect, logicalRect.Center, line.Confidence));
        }

        return targets;
    }

    public short[] SnapshotSystemAudio16k(int? lastSeconds = null)
    {
        lock (_audioLock)
        {
            if (_sysAudioRing is null || _sysAudioRing.Length == 0 || _sysAudioWritten <= 0)
            {
                return [];
            }
            int cap = _sysAudioRing.Length;
            int available = (int)Math.Min(_sysAudioWritten, cap);
            int requested = lastSeconds is { } sec and > 0
                ? Math.Min(available, Math.Clamp(sec, 1, 180) * 16_000)
                : available;
            if (requested <= 0) return [];

            var output = new short[requested];
            long start = _sysAudioWritten - requested;
            int startIdx = (int)(start % cap);
            int first = Math.Min(requested, cap - startIdx);
            Array.Copy(_sysAudioRing, startIdx, output, 0, first);
            int second = requested - first;
            if (second > 0)
            {
                Array.Copy(_sysAudioRing, 0, output, first, second);
            }
            return output;
        }
    }

    public void PurgeSystemAudio()
    {
        lock (_audioLock)
        {
            if (_sysAudioRing is not null)
            {
                Array.Clear(_sysAudioRing);
            }
            _sysAudioWritten = 0;
        }
    }

    private void StartSystemAudio(int seconds)
    {
        int clampedSec = Math.Clamp(seconds, 30, 180);
        int targetLen = clampedSec * 16_000;

        lock (_audioLock)
        {
            if (_disposed) return;
            if (_sysAudioRing is null || _sysAudioRing.Length != targetLen)
            {
                if (_sysAudioRing is not null) Array.Clear(_sysAudioRing);
                _sysAudioRing = new short[targetLen];
                _sysAudioWritten = 0;
            }
            if (_loopback is not null) return;

            WasapiLoopbackCapture? cap = null;
            try
            {
                cap = new WasapiLoopbackCapture();
                _loopbackResampler.Reset();
                cap.DataAvailable += OnLoopbackDataAvailable;
                cap.RecordingStopped += OnLoopbackStopped;
                cap.StartRecording();
                _loopback = cap;
            }
            catch
            {
                _loopback = null;
                if (_sysAudioRing is not null)
                {
                    Array.Clear(_sysAudioRing);
                    _sysAudioRing = null;
                }
                _sysAudioWritten = 0;
                if (cap is not null)
                {
                    try { cap.DataAvailable -= OnLoopbackDataAvailable; } catch { }
                    try { cap.RecordingStopped -= OnLoopbackStopped; } catch { }
                    try { cap.Dispose(); } catch { }
                }
            }
        }
    }

    private void StopSystemAudio()
    {
        WasapiLoopbackCapture? cap;
        lock (_audioLock)
        {
            cap = _loopback;
            _loopback = null;
            if (_sysAudioRing is not null)
            {
                Array.Clear(_sysAudioRing);
                _sysAudioRing = null;
            }
            _sysAudioWritten = 0;
        }
        if (cap is not null)
        {
            try { cap.DataAvailable -= OnLoopbackDataAvailable; } catch { }
            try { cap.RecordingStopped -= OnLoopbackStopped; } catch { }
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
    }

    private void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || sender is not WasapiLoopbackCapture cap) return;
        lock (_audioLock)
        {
            if (!ReferenceEquals(_loopback, cap) || _sysAudioRing is null) return;
            var (_, pcm) = _loopbackResampler.Process(e.Buffer, e.BytesRecorded, cap.WaveFormat);
            if (pcm.Length == 0) return;

            int ringLen = _sysAudioRing.Length;
            int srcOffset = pcm.Length > ringLen ? pcm.Length - ringLen : 0;
            int count = pcm.Length - srcOffset;
            if (srcOffset > 0) _sysAudioWritten += srcOffset;

            int dstIdx = (int)(_sysAudioWritten % ringLen);
            int first = Math.Min(count, ringLen - dstIdx);
            Array.Copy(pcm, srcOffset, _sysAudioRing, dstIdx, first);
            int second = count - first;
            if (second > 0)
            {
                Array.Copy(pcm, srcOffset + first, _sysAudioRing, 0, second);
            }
            _sysAudioWritten += count;
        }
    }

    private void OnLoopbackStopped(object? sender, StoppedEventArgs e)
    {
        if (sender is not WasapiLoopbackCapture cap) return;
        lock (_audioLock)
        {
            if (ReferenceEquals(_loopback, cap))
            {
                _loopback = null;
                if (_sysAudioRing is not null)
                {
                    Array.Clear(_sysAudioRing);
                }
                _sysAudioWritten = 0;
            }
        }
        try { cap.DataAvailable -= OnLoopbackDataAvailable; } catch { }
        try { cap.RecordingStopped -= OnLoopbackStopped; } catch { }
        try { cap.Dispose(); } catch { }
    }

    private async Task LiveCaptureLoopAsync(CancellationToken ct)
    {
        // A frame this loop published that no reader took, handed back by the slot. Only this loop holds it,
        // so the next capture is copied into it instead of a new full-screen array.
        byte[]? spare = null;
        while (!ct.IsCancellationRequested)
        {
            var tickSw = Stopwatch.StartNew();
            try
            {
                var displays = GetDisplayRects();
                if (displays.Length > 0)
                {
                    PointD? cursor = Win32.GetCursorPos(out var pt) ? new PointD(pt.X, pt.Y) : null;
                    RectD? fgRect = TryResolveWindowRect(null);
                    int idx = VisionMath.SelectDisplayIndex(displays, fgRect, cursor);
                    RectD bounds = displays[idx];
                    var gdi = new Drawing.Rectangle((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height);
                    var excluded = GetExcludedSnapshot();
                    string excludedKey = ComputeExcludedKey(excluded);
                    long captureStartTick = Environment.TickCount64;

                    using var bmp = CaptureRegionToBitmap(gdi, excluded, includePrivacyBlocked: true);
                    if (bmp is not null)
                    {
                        byte[]? reuse = spare;
                        spare = null;
                        byte[] bgra = CopyBitmapToBgra(bmp, reuse, out int w, out int h, out int stride);
                        ulong hash = VisionMath.ComputeDHashBgra(bgra, w, h, stride);
                        long now = Environment.TickCount64;
                        double nowSec = NowMonotonicSeconds();
                        bool shouldRecordHistory = false;
                        lock (_lock)
                        {
                            if (captureStartTick >= _minValidTickMs &&
                                string.Equals(excludedKey, ComputeExcludedKey(_excludedApps), StringComparison.Ordinal))
                            {
                                _latestDHash = hash;
                                _lastHash = hash;
                                _rawFrameSeq++;
                                spare = _latestFrame.Publish(bgra, shared: false);
                                _latestWidth = w;
                                _latestHeight = h;
                                _latestStride = stride;
                                _latestBounds = new RectD(gdi.X, gdi.Y, gdi.Width, gdi.Height);
                                _latestCapturedTickMs = now;
                                _latestPrivacyShieldEnabled = true;
                                _latestExcludedKey = excludedKey;
                                if (ScreenHistoryPolicy.ShouldRecordKeyframe(_lastHistoryRecordedSec, _lastHistoryDHash, nowSec, hash))
                                {
                                    _lastHistoryRecordedSec = nowSec;
                                    _lastHistoryDHash = hash;
                                    shouldRecordHistory = true;
                                }
                            }
                        }
                        if (shouldRecordHistory)
                        {
                            var keyframe = EncodeHistoryKeyframe(bmp, nowSec, hash, excludedKey);
                            if (keyframe is not null)
                            {
                                lock (_lock)
                                {
                                    if (!_disposed && string.Equals(excludedKey, ComputeExcludedKey(_excludedApps), StringComparison.Ordinal))
                                    {
                                        _historyRing.Add(keyframe);
                                        _historyRing = ScreenHistoryPolicy.PruneKeyframes(_historyRing, nowSec);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Transient screen-lock / UAC desktop switch; keep looping.
            }

            bool highFps;
            lock (_lock) highFps = _isActingHighFps || _settleHighFpsCount > 0;
            int targetMs = highFps ? ActiveIntervalMs : IdleIntervalMs;
            int sleepMs = Math.Max(15, targetMs - (int)tickSw.ElapsedMilliseconds);
            try
            {
                await Task.Delay(sleepMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private ulong QuickCaptureDisplayHash()
    {
        var displays = GetDisplayRects();
        if (displays.Length == 0) return 0UL;
        PointD? cursor = Win32.GetCursorPos(out var pt) ? new PointD(pt.X, pt.Y) : null;
        int idx = VisionMath.SelectDisplayIndex(displays, null, cursor);
        var b = displays[idx];
        var gdi = new Drawing.Rectangle((int)b.X, (int)b.Y, (int)b.Width, (int)b.Height);
        using var bmp = CaptureRegionToBitmap(gdi, GetExcludedSnapshot(), includePrivacyBlocked: true);
        if (bmp is null) return 0UL;
        ulong hash = ComputeBitmapDHash(bmp);
        lock (_lock) _lastHash = hash;
        return hash;
    }

    private async Task<List<CoreOcrLine>?> RunOcrAsync(byte[] bgra, int width, int height, CancellationToken ct)
    {
        var engine = GetOcrEngine();
        if (engine is null || width < 4 || height < 4) return null;

        try
        {
            byte[] srcBytes = bgra;
            int srcW = width;
            int srcH = height;
            int maxDim = (int)WinOcr.OcrEngine.MaxImageDimension;
            if (maxDim > 0 && (srcW > maxDim || srcH > maxDim))
            {
                double scale = Math.Min((double)maxDim / srcW, (double)maxDim / srcH);
                int nw = Math.Max(4, (int)Math.Round(srcW * scale));
                int nh = Math.Max(4, (int)Math.Round(srcH * scale));
                using var orig = CreateBitmapFromBgra(bgra, width, height);
                using var resized = ResizeBitmap(orig, nw, nh);
                srcBytes = CopyBitmapToBgra(resized, out srcW, out srcH, out _);
            }

            using var softwareBitmap = WinImaging.SoftwareBitmap.CreateCopyFromBuffer(
                srcBytes.AsBuffer(),
                WinImaging.BitmapPixelFormat.Bgra8,
                srcW,
                srcH,
                WinImaging.BitmapAlphaMode.Ignore);

            var result = await engine.RecognizeAsync(softwareBitmap).AsTask(ct).ConfigureAwait(false);
            if (result is null || result.Lines.Count == 0) return [];

            var lines = new List<CoreOcrLine>(result.Lines.Count);
            double invW = 1.0 / srcW;
            double invH = 1.0 / srcH;

            foreach (var line in result.Lines)
            {
                string text = (line.Text ?? string.Empty).Trim();
                if (text.Length == 0 || line.Words.Count == 0) continue;

                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                var words = new List<CoreOcrWord>(line.Words.Count);
                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    double nx = Math.Clamp(r.X * invW, 0.0, 1.0);
                    double ny = Math.Clamp(r.Y * invH, 0.0, 1.0);
                    double nw = Math.Clamp(r.Width * invW, 0.0, 1.0 - nx);
                    double nh = Math.Clamp(r.Height * invH, 0.0, 1.0 - ny);
                    words.Add(new CoreOcrWord(word.Text, new RectD(nx, ny, nw, nh)));
                    minX = Math.Min(minX, nx);
                    minY = Math.Min(minY, ny);
                    maxX = Math.Max(maxX, nx + nw);
                    maxY = Math.Max(maxY, ny + nh);
                }

                if (maxX > minX && maxY > minY)
                {
                    lines.Add(new CoreOcrLine(text, new RectD(minX, minY, maxX - minX, maxY - minY), 0.95f, words));
                }
            }
            return lines;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private WinOcr.OcrEngine? GetOcrEngine()
    {
        lock (_ocrInitLock)
        {
            if (!_ocrInitAttempted)
            {
                _ocrInitAttempted = true;
                try
                {
                    _ocrEngine = WinOcr.OcrEngine.TryCreateFromUserProfileLanguages();
                    if (_ocrEngine is null)
                    {
                        Debug.WriteLine("[Benson.Vision] Windows OCR engine unavailable for current user profile languages.");
                    }
                }
                catch (Exception ex)
                {
                    _ocrEngine = null;
                    Debug.WriteLine($"[Benson.Vision] Windows OCR engine initialization failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return _ocrEngine;
        }
    }

    private List<CoreOcrLine>? TryGetCachedOcrLines(
        RectD bounds,
        ulong dHash,
        ulong requiredRawFrameSeq,
        bool privacyShieldEnabled,
        string excludedKey)
    {
        if (requiredRawFrameSeq == 0 || dHash == 0) return null;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_ocrCache is { } cached &&
                now - cached.CapturedTickMs < OcrCacheMaxAgeMs &&
                cached.RawFrameSeq == requiredRawFrameSeq &&
                cached.DHash == dHash &&
                cached.Bounds == bounds &&
                cached.PrivacyShieldEnabled == privacyShieldEnabled &&
                string.Equals(cached.ExcludedKey, excludedKey, StringComparison.Ordinal))
            {
                return cached.Lines;
            }
            return null;
        }
    }

    private void CacheOcrLines(
        List<CoreOcrLine> lines,
        ulong dHash,
        RectD bounds,
        ulong rawFrameSeq,
        bool privacyShieldEnabled,
        string excludedKey,
        long captureStartTick)
    {
        if (rawFrameSeq == 0) return;
        lock (_lock)
        {
            if (captureStartTick < _minValidTickMs) return;
            _ocrCache = (lines, dHash, bounds, rawFrameSeq, Environment.TickCount64, privacyShieldEnabled, excludedKey);
        }
    }

    private static string ComputeExcludedKey(IReadOnlySet<string> excluded)
    {
        if (excluded is null || excluded.Count == 0) return string.Empty;
        var sorted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string item in excluded)
        {
            string norm = PrivacyAppPolicy.NormalizeProcessName(item);
            if (norm.Length > 0) sorted.Add(norm);
        }
        return sorted.Count == 0 ? string.Empty : string.Join("\0", sorted);
    }

    private static bool IsFrontmostSelfOrBlocked(int? frontmostPid, IReadOnlySet<string> excluded)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        int pid = 0;
        string procName = string.Empty;
        string appName = string.Empty;
        string title = string.Empty;

        if (frontmostPid is { } reqPid and > 0)
        {
            pid = reqPid;
            (procName, appName) = WindowsAccessibilityEngine.ResolveProcessInfo(pid);
            if (fg != IntPtr.Zero)
            {
                var (fgEffPid, fgProc, fgApp) = WindowsAccessibilityEngine.ResolveEffectiveWindowProcess(fg);
                _ = Win32.GetWindowThreadProcessId(fg, out uint fgRawPid);
                if (fgEffPid == pid || (int)fgRawPid == pid)
                {
                    pid = fgEffPid;
                    procName = fgProc;
                    appName = fgApp;
                    title = Win32.ReadWindowText(fg);
                }
            }
        }
        else if (fg != IntPtr.Zero)
        {
            (pid, procName, appName) = WindowsAccessibilityEngine.ResolveEffectiveWindowProcess(fg);
            title = Win32.ReadWindowText(fg);
        }

        if (pid <= 0) return false;
        if (pid == Environment.ProcessId || PrivacyAppPolicy.IsSystemSecurityOrSelf(procName, pid))
        {
            return true;
        }
        return PrivacyAppPolicy.IsPrivacyBlocked(appName, procName, excluded) ||
               (!string.IsNullOrEmpty(title) && PrivacyAppPolicy.IsPrivacyBlocked(title, procName, excluded));
    }

    private HashSet<string> GetExcludedSnapshot()
    {
        lock (_lock) return [.. _excludedApps];
    }

    private static RectD[] GetDisplayRects()
    {
        try
        {
            var screens = Forms.Screen.AllScreens;
            if (screens.Length == 0) return [];
            var list = new List<RectD>(screens.Length);
            var primary = screens.FirstOrDefault(s => s.Primary);
            if (primary is not null)
            {
                var b = primary.Bounds;
                list.Add(new RectD(b.X, b.Y, b.Width, b.Height));
            }
            foreach (var s in screens)
            {
                if (ReferenceEquals(s, primary)) continue;
                var b = s.Bounds;
                list.Add(new RectD(b.X, b.Y, b.Width, b.Height));
            }
            return [.. list];
        }
        catch
        {
            return [];
        }
    }

    private static RectD? TryResolveWindowRect(int? frontmostPid)
    {
        IntPtr hwnd = Win32.GetForegroundWindow();
        if (frontmostPid is { } pid and > 0)
        {
            if (hwnd != IntPtr.Zero)
            {
                _ = Win32.GetWindowThreadProcessId(hwnd, out uint fgPid);
                var (effPid, _, _) = WindowsAccessibilityEngine.ResolveEffectiveWindowProcess(hwnd);
                if ((int)fgPid != pid && effPid != pid)
                {
                    hwnd = WindowsAccessibilityEngine.FindPrimaryWindowForPid(pid);
                }
            }
            else
            {
                hwnd = WindowsAccessibilityEngine.FindPrimaryWindowForPid(pid);
            }
        }
        if (hwnd == IntPtr.Zero) return null;
        return Win32.GetWindowRect(hwnd, out var wr) && wr.Width > 0 && wr.Height > 0
            ? new RectD(wr.Left, wr.Top, wr.Width, wr.Height)
            : null;
    }

    internal static Drawing.Bitmap? CaptureRegionToBitmap(
        Drawing.Rectangle rect,
        IReadOnlySet<string> excludedAppNames,
        bool includePrivacyBlocked) =>
        CaptureRegionToBitmap(rect, excludedAppNames, includePrivacyBlocked, out _);

    internal static Drawing.Bitmap? CaptureRegionToBitmap(
        Drawing.Rectangle rect,
        IReadOnlySet<string> excludedAppNames,
        bool includePrivacyBlocked,
        out int maskedWindows)
    {
        maskedWindows = 0;
        if (rect.Width <= 0 || rect.Height <= 0) return null;

        Drawing.Bitmap? bmp = null;
        try
        {
            var preBlocked = WindowsAccessibilityEngine.EnumerateExcludedWindowRects(excludedAppNames, includePrivacyBlocked, skipSelfProcess: false);

            bmp = new Drawing.Bitmap(rect.Width, rect.Height, Imaging.PixelFormat.Format32bppArgb);
            using var g = Drawing.Graphics.FromImage(bmp);
            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Drawing.Size(rect.Width, rect.Height), Drawing.CopyPixelOperation.SourceCopy);

            var postBlocked = WindowsAccessibilityEngine.EnumerateExcludedWindowRects(excludedAppNames, includePrivacyBlocked, skipSelfProcess: false);
            if (preBlocked.Count > 0 || postBlocked.Count > 0)
            {
                var union = new HashSet<Drawing.Rectangle>(preBlocked.Count + postBlocked.Count);
                for (int i = 0; i < preBlocked.Count; i++) union.Add(preBlocked[i]);
                for (int i = 0; i < postBlocked.Count; i++) union.Add(postBlocked[i]);

                g.CompositingMode = Drawing2D.CompositingMode.SourceCopy;
                g.SmoothingMode = Drawing2D.SmoothingMode.None;
                using var brush = new Drawing.SolidBrush(MaskColor);
                foreach (var br in union)
                {
                    var inter = Drawing.Rectangle.Intersect(rect, br);
                    if (inter.Width <= 0 || inter.Height <= 0) continue;
                    g.FillRectangle(brush, inter.Left - rect.Left, inter.Top - rect.Top, inter.Width, inter.Height);
                    maskedWindows++;
                }
            }
            return bmp;
        }
        catch
        {
            bmp?.Dispose();
            return null;
        }
    }

    internal static byte[] CopyBitmapToBgra(Drawing.Bitmap bmp, out int width, out int height, out int stride) =>
        CopyBitmapToBgra(bmp, null, out width, out height, out stride);

    /// <summary>
    /// Copies <paramref name="bmp"/> into <paramref name="reuse"/> when its length matches, otherwise into a new array.
    /// Every byte of the result is written, so a reused array holds exactly what a new one would.
    /// The caller must be the only holder of <paramref name="reuse"/>.
    /// </summary>
    internal static byte[] CopyBitmapToBgra(Drawing.Bitmap bmp, byte[]? reuse, out int width, out int height, out int stride)
    {
        width = bmp.Width;
        height = bmp.Height;
        stride = width * 4;
        var rect = new Drawing.Rectangle(0, 0, width, height);
        var data = bmp.LockBits(rect, Imaging.ImageLockMode.ReadOnly, Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int length = height * stride;
            var bytes = reuse is not null && reuse.Length == length ? reuse : new byte[length];
            if (data.Stride == stride)
            {
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bytes, y * stride, stride);
                }
            }
            return bytes;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static Drawing.Bitmap CreateBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = new Drawing.Bitmap(width, height, Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Drawing.Rectangle(0, 0, width, height), Imaging.ImageLockMode.WriteOnly, Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = width * 4;
            if (data.Stride == stride)
            {
                Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(bgra, y * stride, IntPtr.Add(data.Scan0, y * data.Stride), stride);
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    private static ulong ComputeBitmapDHash(Drawing.Bitmap bmp)
    {
        var rect = new Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, Imaging.ImageLockMode.ReadOnly, Imaging.PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                if (data.Stride <= 0) return 0UL;
                var span = new ReadOnlySpan<byte>((void*)data.Scan0, data.Stride * bmp.Height);
                return VisionMath.ComputeDHashBgra(span, bmp.Width, bmp.Height, data.Stride);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    internal static Drawing.Bitmap ResizeBitmap(Drawing.Bitmap source, int width, int height)
    {
        var dest = new Drawing.Bitmap(width, height, Imaging.PixelFormat.Format32bppArgb);
        using var g = Drawing.Graphics.FromImage(dest);
        g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
        g.CompositingQuality = Drawing2D.CompositingQuality.HighQuality;
        g.SmoothingMode = Drawing2D.SmoothingMode.HighQuality;
        g.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;
        g.DrawImage(source, 0, 0, width, height);
        return dest;
    }

    internal static byte[] EncodeJpeg(Drawing.Bitmap bmp, int quality)
    {
        using var ms = new MemoryStream(65_536);
        if (JpegCodec is not null)
        {
            using var encParams = new Imaging.EncoderParameters(1);
            using var qParam = new Imaging.EncoderParameter(Imaging.Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
            encParams.Param[0] = qParam;
            bmp.Save(ms, JpegCodec, encParams);
        }
        else
        {
            bmp.Save(ms, Imaging.ImageFormat.Jpeg);
        }
        return ms.ToArray();
    }

    private static void DrawRetryCrosshair(Drawing.Graphics g, PointD pt)
    {
        float cx = (float)pt.X;
        float cy = (float)pt.Y;
        using var pen = new Drawing.Pen(Drawing.Color.FromArgb(242, 255, 46, 46), 2.5f);
        g.DrawEllipse(pen, cx - 14f, cy - 14f, 28f, 28f);
        g.DrawLine(pen, cx - 20f, cy, cx + 20f, cy);
        g.DrawLine(pen, cx, cy - 20f, cx, cy + 20f);
    }

    private static void DrawSoMBadges(
        Drawing.Graphics g,
        IReadOnlyList<SoMBadge> badges,
        RectD logicalBounds,
        int imgW,
        int imgH)
    {
        double sx = imgW / logicalBounds.Width;
        double sy = imgH / logicalBounds.Height;
        var placed = new List<(float X, float Y)>(Math.Min(30, badges.Count));

        using var font = new Drawing.Font("Segoe UI", 8.5f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Point);
        using var fill = new Drawing.SolidBrush(Drawing.Color.FromArgb(215, 15, 20, 36));
        using var stroke = new Drawing.Pen(Drawing.Color.FromArgb(235, 99, 179, 255), 1.0f);
        using var textBrush = new Drawing.SolidBrush(Drawing.Color.White);
        using var fmt = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };

        foreach (var b in badges)
        {
            if (placed.Count >= 30) break;
            if (!logicalBounds.Contains(b.LogicalRect.Center)) continue;
            float px = (float)Math.Clamp((b.LogicalRect.Left - logicalBounds.X) * sx, 2, Math.Max(2, imgW - 24));
            float py = (float)Math.Clamp((b.LogicalRect.Top - logicalBounds.Y) * sy, 2, Math.Max(2, imgH - 16));
            if (placed.Any(p => MathF.Abs(p.X - px) < 22f && MathF.Abs(p.Y - py) < 15f)) continue;
            placed.Add((px, py));

            string label = b.Id.ToString();
            var measured = g.MeasureString(label, font);
            float pillW = MathF.Max(16f, MathF.Ceiling(measured.Width) + 4f);
            float pillH = 14f;
            px = Math.Clamp(px, 1f, MathF.Max(1f, imgW - pillW - 1f));
            py = Math.Clamp(py, 1f, MathF.Max(1f, imgH - pillH - 1f));

            var rect = new Drawing.RectangleF(px, py, pillW, pillH);
            using var path = CreateRoundedRect(rect, 3.5f);
            g.FillPath(fill, path);
            g.DrawPath(stroke, path);
            g.DrawString(label, font, textBrush, rect, fmt);
        }
    }

    private static Drawing2D.GraphicsPath CreateRoundedRect(Drawing.RectangleF r, float radius)
    {
        float d = radius * 2f;
        var path = new Drawing2D.GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public async Task<ScreenFilmstrip?> BuildRecentScreenFilmstripAsync(
        double windowSeconds = ScreenHistoryPolicy.MaxAgeSeconds,
        bool privacyShieldEnabled = true,
        IReadOnlySet<string>? excludedAppNames = null,
        CancellationToken ct = default)
    {
        double nowSec = NowMonotonicSeconds();
        var effectiveExcluded = excludedAppNames ?? GetExcludedSnapshot();
        string expectedKey = ComputeExcludedKey(effectiveExcluded);

        List<ScreenHistoryKeyframe> candidates;
        byte[]? liveBgra = null;
        int liveW = 0;
        int liveH = 0;
        ulong liveHash = 0;
        long liveCapturedTick = 0;

        lock (_lock)
        {
            _historyRing = ScreenHistoryPolicy.PruneKeyframes(_historyRing, nowSec);
            candidates = _historyRing
                .Where(k => string.Equals(k.ExcludedAppsKey, expectedKey, StringComparison.Ordinal))
                .ToList();
            if (_latestWidth > 0 && _latestHeight > 0 &&
                string.Equals(_latestExcludedKey, expectedKey, StringComparison.Ordinal))
            {
                liveBgra = _latestFrame.Share();
                liveW = _latestWidth;
                liveH = _latestHeight;
                liveHash = _latestDHash;
                liveCapturedTick = _latestCapturedTickMs;
            }
        }

        if (liveBgra is not null && liveW > 0 && liveH > 0)
        {
            double liveAgeSec = Math.Max(0.0, (Environment.TickCount64 - liveCapturedTick) / 1000.0);
            double newestTs = candidates.Count > 0 ? candidates[^1].CapturedAtSeconds : 0.0;
            ulong newestHash = candidates.Count > 0 ? candidates[^1].DHash : 0UL;
            bool liveIsFresher = liveAgeSec <= 1.5 && ((nowSec - newestTs) >= 0.25 || (candidates.Count == 1 && liveHash != newestHash));
            if (liveIsFresher)
            {
                using var liveBmp = CreateBitmapFromBgra(liveBgra, liveW, liveH);
                var liveKf = EncodeHistoryKeyframe(liveBmp, nowSec, liveHash, expectedKey);
                if (liveKf is not null)
                {
                    candidates.Add(liveKf);
                    candidates = ScreenHistoryPolicy.PruneKeyframes(candidates, nowSec);
                }
            }
        }

        return await StitchFilmstripAsync(
            candidates,
            nowSec,
            windowSeconds,
            privacyShieldEnabled,
            ct).ConfigureAwait(false);
    }

    private static ScreenHistoryKeyframe? EncodeHistoryKeyframe(
        Drawing.Bitmap source,
        double capturedAtSec,
        ulong dHash,
        string excludedKey)
    {
        try
        {
            int srcW = source.Width;
            int srcH = source.Height;
            if (srcW <= 0 || srcH <= 0) return null;

            Drawing.Bitmap target = source;
            Drawing.Bitmap? resized = null;
            try
            {
                if (srcW > ScreenHistoryPolicy.KeyframeMaxWidth)
                {
                    double scale = (double)ScreenHistoryPolicy.KeyframeMaxWidth / srcW;
                    int tw = Math.Max(160, (int)Math.Round(srcW * scale));
                    int th = Math.Max(90, (int)Math.Round(srcH * scale));
                    resized = ResizeBitmap(source, tw, th);
                    target = resized;
                }
                byte[] jpeg = EncodeJpeg(target, ScreenHistoryPolicy.KeyframeJpegQuality);
                return new ScreenHistoryKeyframe(capturedAtSec, dHash, jpeg, target.Width, target.Height, excludedKey);
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private async Task<ScreenFilmstrip?> StitchFilmstripAsync(
        IReadOnlyList<ScreenHistoryKeyframe> keyframes,
        double nowSec,
        double windowSeconds,
        bool privacyShieldEnabled,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var timestamps = new double[keyframes.Count];
        var hashes = new ulong[keyframes.Count];
        for (int i = 0; i < keyframes.Count; i++)
        {
            timestamps[i] = keyframes[i].CapturedAtSeconds;
            hashes[i] = keyframes[i].DHash;
        }
        var picks = ScreenHistoryPolicy.SelectFilmstripEntries(timestamps, hashes, nowSec, windowSeconds);
        if (picks.Count < 2) return null;

        var decoded = new List<(Drawing.Bitmap Bitmap, string Label, double Timestamp)>(picks.Count);
        try
        {
            foreach (var (index, label) in picks)
            {
                ct.ThrowIfCancellationRequested();
                var kf = keyframes[index];
                if (kf.JpegData.Length == 0) continue;
                try
                {
                    using var ms = new MemoryStream(kf.JpegData, writable: false);
                    using var img = new Drawing.Bitmap(ms);
                    var copy = new Drawing.Bitmap(img);
                    decoded.Add((copy, label, kf.CapturedAtSeconds));
                }
                catch { }
            }
            if (decoded.Count < 2) return null;

            var layout = ScreenHistoryPolicy.ComputeGridLayout(decoded.Count, decoded[0].Bitmap.Width, decoded[0].Bitmap.Height);
            if (layout is null) return null;

            int canvasW = (int)layout.CanvasSize.Width;
            int canvasH = (int)layout.CanvasSize.Height;
            using var canvas = new Drawing.Bitmap(canvasW, canvasH, Imaging.PixelFormat.Format32bppArgb);
            using (var g = Drawing.Graphics.FromImage(canvas))
            {
                g.Clear(MaskColor);
                g.InterpolationMode = Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
                g.CompositingQuality = Drawing2D.CompositingQuality.HighQuality;

                using var tilePen = new Drawing.Pen(Drawing.Color.FromArgb(36, 255, 255, 255), 1.0f);
                using var badgeFill = new Drawing.SolidBrush(Drawing.Color.FromArgb(224, 10, 10, 15));
                using var badgeStroke = new Drawing.Pen(Drawing.Color.FromArgb(62, 255, 255, 255), 0.9f);
                using var textBrush = new Drawing.SolidBrush(Drawing.Color.White);
                using var font = new Drawing.Font("Segoe UI", 9.0f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Point);
                using var fmt = new Drawing.StringFormat
                {
                    Alignment = Drawing.StringAlignment.Center,
                    LineAlignment = Drawing.StringAlignment.Center
                };

                foreach (var tile in layout.Tiles)
                {
                    var entry = decoded[tile.Index];
                    var r = new Drawing.RectangleF((float)tile.Rect.X, (float)tile.Rect.Y, (float)tile.Rect.Width, (float)tile.Rect.Height);
                    g.DrawImage(entry.Bitmap, r);
                    g.DrawRectangle(tilePen, r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);

                    var measured = g.MeasureString(entry.Label, font);
                    float pillW = MathF.Max(32f, MathF.Ceiling(measured.Width) + 10f);
                    float pillH = 20f;
                    var pillRect = new Drawing.RectangleF(r.X + 6f, r.Y + 6f, pillW, pillH);
                    using var pillPath = CreateRoundedRect(pillRect, 6f);
                    g.FillPath(badgeFill, pillPath);
                    g.DrawPath(badgeStroke, pillPath);
                    g.DrawString(entry.Label, font, textBrush, pillRect, fmt);
                }
            }

            int redactedCount = 0;
            if (privacyShieldEnabled && !ct.IsCancellationRequested)
            {
                byte[] bgra = CopyBitmapToBgra(canvas, out int cw, out int ch, out _);
                var lines = await RunOcrAsync(bgra, cw, ch, ct).ConfigureAwait(false);
                if (lines is { Count: > 0 })
                {
                    var secretBoxes = PrivacyRedactor.ComputeSecretRedactionBoxes(lines, cw, ch);
                    if (secretBoxes.Count > 0)
                    {
                        using var g = Drawing.Graphics.FromImage(canvas);
                        g.CompositingMode = Drawing2D.CompositingMode.SourceCopy;
                        g.SmoothingMode = Drawing2D.SmoothingMode.None;
                        using var brush = new Drawing.SolidBrush(MaskColor);
                        foreach (var box in secretBoxes)
                        {
                            g.FillRectangle(brush, (float)box.X, (float)box.Y, (float)Math.Max(1, box.Width), (float)Math.Max(1, box.Height));
                        }
                        redactedCount = secretBoxes.Count;
                    }
                }
            }

            byte[] jpeg = EncodeJpeg(canvas, ScreenHistoryPolicy.FilmstripJpegQuality);
            double span = Math.Max(1.0, decoded[^1].Timestamp - decoded[0].Timestamp);
            var labels = decoded.Select(d => d.Label).ToList();
            return new ScreenFilmstrip(
                jpeg,
                new SizeD(canvasW, canvasH),
                decoded.Count,
                span,
                labels,
                redactedCount,
                (int)sw.ElapsedMilliseconds);
        }
        finally
        {
            foreach (var item in decoded)
            {
                try { item.Bitmap.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopLiveBuffer();
    }
}
