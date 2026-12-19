using System.Globalization;
using System.Text;
using Benson.Core.Security;

namespace Benson.Core.Models;

public sealed record HUDDrawing(
    Guid Id,
    HUDDrawingKind Kind,
    double X,
    double Y,
    double? EndX = null,
    double? EndY = null,
    double Width = 48,
    double Height = 48,
    string? Label = null,
    string? ColorHex = null,
    bool Persist = false);

public sealed record PendingConfirmation(
    string Summary,
    string Reason,
    string CommandPreview,
    RectD? TargetRect = null,
    bool AllowSessionRemember = true,
    double? AutoProceedSeconds = null);

public sealed record PermissionStatus(
    bool Microphone = false,
    bool SpeechRecognition = true,
    bool Accessibility = true,
    bool ScreenRecording = true);

public sealed record TokenUsageStats(
    int TotalInputTokens = 0,
    int TotalCachedReadTokens = 0,
    int TotalOutputTokens = 0,
    double TotalEstimatedUsd = 0)
{
    public int CacheHitPercent
    {
        get
        {
            var denom = TotalInputTokens + TotalCachedReadTokens;
            if (denom <= 0) return 0;
            return (int)Math.Round((double)TotalCachedReadTokens / denom * 100.0);
        }
    }

    public string FormattedCost => TotalEstimatedUsd is > 0 and < 0.001
        ? string.Format(CultureInfo.InvariantCulture, "${0:F4}", TotalEstimatedUsd)
        : string.Format(CultureInfo.InvariantCulture, "${0:F3}", TotalEstimatedUsd);
}

public sealed record DailyUsageBucket(string DayKey, TokenUsageStats Stats);

public static class RollingUsageLedger
{
    public static string DayKey(DateTimeOffset date) =>
        date.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string CutoffDayKey(DateTimeOffset? now = null, int maxDays = 30)
    {
        var clamped = Math.Max(1, maxDays);
        var current = now ?? DateTimeOffset.Now;
        return DayKey(current.AddDays(-(clamped - 1)));
    }

    public static List<DailyUsageBucket> Pruned(IEnumerable<DailyUsageBucket> buckets, DateTimeOffset? now = null, int maxDays = 30)
    {
        var cutoff = CutoffDayKey(now, maxDays);
        return buckets
            .Where(b => string.CompareOrdinal(b.DayKey, cutoff) >= 0)
            .OrderBy(b => b.DayKey, StringComparer.Ordinal)
            .ToList();
    }

    public static List<DailyUsageBucket> Record(
        IEnumerable<DailyUsageBucket> buckets,
        int inputTokens,
        int cachedReadTokens,
        int outputTokens,
        double estimatedUsd,
        DateTimeOffset? now = null,
        int maxDays = 30)
    {
        var current = now ?? DateTimeOffset.Now;
        var next = Pruned(buckets, current, maxDays);
        var today = DayKey(current);
        var idx = next.FindIndex(b => b.DayKey == today);
        if (idx >= 0)
        {
            var prev = next[idx].Stats;
            next[idx] = new DailyUsageBucket(today, new TokenUsageStats(
                prev.TotalInputTokens + inputTokens,
                prev.TotalCachedReadTokens + cachedReadTokens,
                prev.TotalOutputTokens + outputTokens,
                prev.TotalEstimatedUsd + estimatedUsd));
        }
        else
        {
            next.Add(new DailyUsageBucket(today, new TokenUsageStats(inputTokens, cachedReadTokens, outputTokens, estimatedUsd)));
        }
        return next;
    }

    public static TokenUsageStats Aggregate(IEnumerable<DailyUsageBucket> buckets, DateTimeOffset? now = null, int maxDays = 30)
    {
        int inp = 0, cached = 0, outp = 0;
        double usd = 0;
        foreach (var b in Pruned(buckets, now, maxDays))
        {
            inp += b.Stats.TotalInputTokens;
            cached += b.Stats.TotalCachedReadTokens;
            outp += b.Stats.TotalOutputTokens;
            usd += b.Stats.TotalEstimatedUsd;
        }
        return new TokenUsageStats(inp, cached, outp, usd);
    }
}

public sealed record SafetyRisk(
    string Reason,
    string Summary,
    string Preview,
    bool HardBlocked = false,
    RectD? TargetRect = null,
    bool AllowSessionRemember = true,
    string? FullPayload = null,
    double? AutoProceedSeconds = null,
    bool IgnoresGlobalToggle = false)
{
    public bool AllowSessionRemember { get; init; } = !HardBlocked && AllowSessionRemember;
    public double? AutoProceedSeconds { get; init; } = HardBlocked ? null : AutoProceedSeconds;
    public SafetyRisk WithTargetRect(RectD? rect) => this with { TargetRect = rect ?? TargetRect };
}

public sealed record AXNodeSnapshot(
    int Id,
    string Role,
    string Title,
    string? Value,
    int X,
    int Y,
    int W,
    int H,
    bool IsFocused = false,
    bool? IsEnabled = null,
    bool? IsSelected = null,
    bool? IsExpanded = null)
{
    public PointD Center => new(X + W * 0.5, Y + H * 0.5);
    public RectD Frame => new(X, Y, W, H);

    public string CompactLine(bool redactSecrets = true, RectD? imageLogicalBounds = null, SizeD? imageEncodedSize = null)
    {
        var safeTitle = redactSecrets ? PrivacyRedactor.RedactText(Title) : Title;
        if (safeTitle.Length > 60) safeTitle = safeTitle[..60];
        var valPart = string.Empty;
        if (Value is not null)
        {
            var safeV = redactSecrets ? PrivacyRedactor.RedactText(Value) : Value;
            if (safeV.Length > 40) safeV = safeV[..40];
            valPart = $" val=\"{safeV}\"";
        }
        var statePart = string.Empty;
        if (IsFocused) statePart += " *focused";
        if (IsEnabled == false) statePart += " [disabled]";
        if (IsSelected == true) statePart += " [selected]";
        if (IsExpanded.HasValue) statePart += IsExpanded.Value ? " [expanded]" : " [collapsed]";
        if (imageLogicalBounds is { Width: > 0, Height: > 0 } bounds &&
            imageEncodedSize is { Width: > 0, Height: > 0 } encoded)
        {
            var cx = X + W * 0.5;
            var cy = Y + H * 0.5;
            if (bounds.Contains(cx, cy))
            {
                var sx = encoded.Width / bounds.Width;
                var sy = encoded.Height / bounds.Height;
                var px = (int)Math.Round((cx - bounds.X) * sx);
                var py = (int)Math.Round((cy - bounds.Y) * sy);
                var pw = Math.Max(1, (int)Math.Round(W * sx));
                var ph = Math.Max(1, (int)Math.Round(H * sy));
                return $"[{Id}] {Role} \"{safeTitle}\"{valPart}{statePart} @({px},{py}) {pw}x{ph}";
            }
            return $"[{Id}] {Role} \"{safeTitle}\"{valPart}{statePart} [off-crop - use ax_press]";
        }
        var lcx = X + W / 2;
        var lcy = Y + H / 2;
        return $"[{Id}] {Role} \"{safeTitle}\"{valPart}{statePart} @({lcx},{lcy}) {W}x{H}";
    }
}

public sealed record AccessibilitySnapshot(
    int Pid,
    string AppName,
    string ProcessIdOrBundle,
    string WindowTitle,
    RectD? WindowFrame,
    IReadOnlyList<AXNodeSnapshot> Nodes,
    IReadOnlyList<RectD> SecureFieldRects,
    bool IsPrivacyBlocked = false,
    bool IsSecureInput = false)
{
    public string CompactPromptSummary(bool redactSecrets = true, RectD? imageLogicalBounds = null, SizeD? imageEncodedSize = null)
    {
        if (IsPrivacyBlocked)
            return $"App: [Privacy Shield hidden] (pid {Pid})\nElements: hidden by Privacy Shield.";
        var sb = new StringBuilder();
        var title = redactSecrets ? PrivacyRedactor.RedactText(WindowTitle) : WindowTitle;
        sb.Append($"App: {AppName} ({ProcessIdOrBundle}, pid {Pid})");
        if (!string.IsNullOrWhiteSpace(title))
            sb.Append($" | Window: \"{title}\"");
        if (WindowFrame is { Width: > 0, Height: > 0 } wf)
            sb.Append($" [{(int)wf.X},{(int)wf.Y} {(int)wf.Width}x{(int)wf.Height}]");
        if (IsSecureInput)
            sb.Append(" | [SECURE INPUT ACTIVE]");
        sb.AppendLine();
        foreach (var node in Nodes)
            sb.AppendLine(node.CompactLine(redactSecrets, imageLogicalBounds, imageEncodedSize));
        return sb.ToString().TrimEnd();
    }
}

public sealed record HitTestResult(
    int Pid,
    string AppName,
    string ProcessName,
    string Role,
    string Title,
    RectD? Frame,
    bool IsPassword = false);

public sealed record RunningAppInfo(int Pid, string AppName, string ProcessName, IntPtr MainWindowHandle = default);

public sealed record SoMBadge(int Id, RectD LogicalRect);

public sealed record OcrHit(string Text, PointD Center, RectD Frame, float Confidence);

public sealed record OcrLine(string Text, RectD NormalizedBounds, float Confidence, IReadOnlyList<OcrWord>? Words = null);

public sealed record OcrWord(string Text, RectD NormalizedBounds);

public sealed record CapturedFrame(
    byte[] JpegData,
    RectD LogicalBounds,
    SizeD EncodedSize,
    ulong DHash,
    int CaptureMs,
    bool IsWindowCrop,
    int RedactedCount,
    PointD? CursorInImage = null,
    PointD? RetryMarkerInImage = null)
{
    public (double Sx, double Sy) ScaleFactors =>
        LogicalBounds is { Width: > 0, Height: > 0 }
            ? (EncodedSize.Width / LogicalBounds.Width, EncodedSize.Height / LogicalBounds.Height)
            : (1.0, 1.0);

    public PointD ToLogicalPoint(double imageX, double imageY)
    {
        if (EncodedSize.Width <= 0 || EncodedSize.Height <= 0) return new PointD(imageX, imageY);
        var lx = LogicalBounds.X + (imageX / EncodedSize.Width) * LogicalBounds.Width;
        var ly = LogicalBounds.Y + (imageY / EncodedSize.Height) * LogicalBounds.Height;
        return new PointD(lx, ly);
    }

    public PointD ToImagePoint(double logicalX, double logicalY)
    {
        if (LogicalBounds.Width <= 0 || LogicalBounds.Height <= 0) return new PointD(logicalX, logicalY);
        var ix = ((logicalX - LogicalBounds.X) / LogicalBounds.Width) * EncodedSize.Width;
        var iy = ((logicalY - LogicalBounds.Y) / LogicalBounds.Height) * EncodedSize.Height;
        return new PointD(ix, iy);
    }
}

public sealed record ToolExecResult(bool Ok, string Output);

public sealed record CdpTabInfo(string Id, string Title, string Url, string Type, string? WebSocketDebuggerUrl);

public sealed record JevVoiceTriage(double AddressedToJarvisProb, double WantsSleepProb, int InputTokens, int LatencyMs)
{
    public bool IsLikelySideChatter => AddressedToJarvisProb < 0.25 && WantsSleepProb < 0.5;
    public bool WantsSleep => WantsSleepProb >= 0.78;
}

public sealed record JevBoxResult(RectD NormalizedRect, double Confidence, int InputTokens, int LatencyMs)
{
    public PointD NormalizedCenter => NormalizedRect.Center;
}

public sealed record JevChoiceResult(string Choice, double Confidence, int InputTokens, int LatencyMs);

public sealed record JevInjectionCheck(double InjectionProb, int InputTokens, int LatencyMs)
{
    public bool IsSuspicious => InjectionProb >= 0.72;
}

public enum WatchTriggerKind
{
    VisuallyFinished,
    OcrKeyword
}

public sealed record LocalWatchSpec(string Label, WatchTriggerKind Trigger, string? Keyword = null, string? FollowUpCommand = null, bool FromUntrustedPlan = false);

public enum ScreenRecordingAction
{
    Start,
    Stop
}

public sealed record ScreenRecordingCommand(ScreenRecordingAction Action, int CountdownSeconds = 0);

public sealed record LiveScrollCommand(ScrollDirection Direction, ScrollMagnitude Magnitude, bool IsPureScroll);

public sealed record LiveDictationCommand(string? TargetBox, string InitialText);

public enum SpeculativeTargetKind
{
    App,
    Url
}

public sealed record SpeculativeTarget(SpeculativeTargetKind Kind, string Value);

public enum EffortCommandKind
{
    Absolute,
    Relative
}

public sealed record EffortVoiceCommand(EffortCommandKind Kind, ReasoningEffortLevel? Level = null, int Delta = 0);

public enum MemoryCommandKind
{
    Remember,
    ForgetAll
}

public sealed record MemoryVoiceCommand(MemoryCommandKind Kind, string? Fact = null);

public sealed record VadSnapshot(bool IsReady, bool IsVoiceActive, float Probability, double UpdatedAtSeconds);
