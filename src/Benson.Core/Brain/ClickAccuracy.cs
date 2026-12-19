namespace Benson.Core.Brain;

/// <summary>
/// One executed pointer click and how it landed.
/// </summary>
public sealed record ClickSample(
    string Model,
    bool? LandedOnControl,
    bool Snapped,
    bool ChangedNothing,
    bool Failed);

/// <summary>
/// Per-model aggregated click accuracy metrics.
/// </summary>
public sealed class ClickAccuracySummary
{
    public int Clicks { get; set; }
    public int OnControl { get; set; }
    public int OffControl { get; set; }
    public int Snapped { get; set; }
    public int ChangedNothing { get; set; }
    public int Failed { get; set; }

    /// <summary>
    /// Share of clicks with a known landing that hit a control as sent (snapped clicks count as near misses).
    /// </summary>
    public double? OnControlRate
    {
        get
        {
            int known = OnControl + OffControl;
            return known > 0 ? (double)OnControl / known : null;
        }
    }

    /// <summary>
    /// Share of clicks that needed snapping, visibly did nothing, or failed.
    /// </summary>
    public double TroubleRate =>
        Clicks > 0 ? (double)(Snapped + ChangedNothing + Failed) / Clicks : 0.0;
}

/// <summary>
/// Small-toggle sensitivity and per-model click accuracy telemetry.
/// </summary>
public static class ClickAccuracy
{
    /// <summary>
    /// Returns true only when BOTH the wide ROI and the tight ROI around a click look unchanged.
    /// A small checkbox/toggle changes only a tiny area inside the 160 px wide ROI (0-1 bits),
    /// while the tight ROI catches the toggle flip cleanly so it is not misclassified as a missed click.
    /// </summary>
    public static bool ClickLeftPixelsUnchanged(int wideDiffBits, int? tightDiffBits)
    {
        if (wideDiffBits > 1)
            return false;
        if (tightDiffBits.HasValue)
            return tightDiffBits.Value <= 1;
        return true;
    }

    public static Dictionary<string, ClickAccuracySummary> Summarize(IEnumerable<ClickSample> samples)
    {
        var output = new Dictionary<string, ClickAccuracySummary>(StringComparer.Ordinal);
        if (samples is null)
            return output;

        foreach (var s in samples)
        {
            var key = s.Model ?? string.Empty;
            if (!output.TryGetValue(key, out var summary))
            {
                summary = new ClickAccuracySummary();
                output[key] = summary;
            }

            summary.Clicks++;
            if (s.LandedOnControl.HasValue)
            {
                if (s.LandedOnControl.Value && !s.Snapped)
                    summary.OnControl++;
                else
                    summary.OffControl++;
            }
            if (s.Snapped) summary.Snapped++;
            if (s.ChangedNothing) summary.ChangedNothing++;
            if (s.Failed) summary.Failed++;
        }

        return output;
    }

    public static string Line(string? model, ClickAccuracySummary summary)
    {
        var parts = new List<string>
        {
            $"{summary.Clicks} click{(summary.Clicks == 1 ? "" : "s")}"
        };
        if (summary.OnControl + summary.OffControl > 0)
            parts.Add($"{summary.OnControl} on a control");
        if (summary.Snapped > 0)
            parts.Add($"{summary.Snapped} snapped");
        if (summary.ChangedNothing > 0)
            parts.Add($"{summary.ChangedNothing} changed nothing");
        if (summary.Failed > 0)
            parts.Add($"{summary.Failed} failed");

        var modelName = string.IsNullOrEmpty(model) ? "unknown model" : model;
        return $"Click accuracy ({modelName}): " + string.Join(", ", parts);
    }
}

/// <summary>
/// Thread-safe in-memory rolling click accuracy log for the current session. Nothing is written to disk.
/// </summary>
public sealed class ClickAccuracyLog
{
    public static ClickAccuracyLog Shared { get; } = new();
    public const int MaxSamples = 2000;

    private readonly object _lock = new();
    private readonly List<ClickSample> _samples = [];

    public void Record(ClickSample sample)
    {
        lock (_lock)
        {
            _samples.Add(sample);
            if (_samples.Count > MaxSamples)
                _samples.RemoveRange(0, _samples.Count - MaxSamples);
        }
    }

    public int Count
    {
        get { lock (_lock) return _samples.Count; }
    }

    public IReadOnlyList<ClickSample> Samples
    {
        get { lock (_lock) return [.. _samples]; }
    }

    public void Reset()
    {
        lock (_lock) _samples.Clear();
    }

    /// <summary>
    /// One line per model for the samples recorded at or after index <paramref name="since"/>, or null when none.
    /// </summary>
    public string? SummaryLine(int since)
    {
        List<ClickSample> recent;
        lock (_lock)
        {
            int start = Math.Max(0, since);
            if (start >= _samples.Count)
                return null;
            recent = _samples.GetRange(start, _samples.Count - start);
        }

        if (recent.Count == 0)
            return null;

        var summary = ClickAccuracy.Summarize(recent);
        return string.Join(
            " | ",
            summary
                .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
                .Select(kvp => ClickAccuracy.Line(kvp.Key, kvp.Value)));
    }
}
