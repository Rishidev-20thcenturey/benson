using System.Diagnostics;
using System.Globalization;

namespace Benson.Core.State;

/// <summary>
/// One reading of Benson's process memory and garbage-collector counters.
/// </summary>
/// <param name="WorkingSetBytes">Physical memory in use (Task Manager's "Memory" column is close to this).</param>
/// <param name="PeakWorkingSetBytes">Highest working set since launch.</param>
/// <param name="PrivateBytes">Committed private memory, managed and native.</param>
/// <param name="ManagedHeapBytes">Managed heap size after the last collection.</param>
/// <param name="ManagedCommittedBytes">Memory the garbage collector has committed.</param>
/// <param name="ManagedFragmentedBytes">Free space inside the managed heap after the last collection.</param>
/// <param name="LargeObjectHeapBytes">Large object heap (arrays of 85,000 bytes or more) after the last collection.</param>
/// <param name="TotalAllocatedBytes">Managed bytes allocated since launch, the measure of allocation churn.</param>
/// <param name="Gen0Collections">Generation 0 collections since launch.</param>
/// <param name="Gen1Collections">Generation 1 collections since launch.</param>
/// <param name="Gen2Collections">Full collections since launch.</param>
/// <param name="TotalGcPause">Time the app was paused for garbage collection since launch.</param>
/// <param name="Uptime">Time since the process started.</param>
/// <param name="HandleCount">Open OS handles.</param>
/// <param name="ThreadCount">OS threads.</param>
public sealed record ProcessMemorySample(
    long WorkingSetBytes,
    long PeakWorkingSetBytes,
    long PrivateBytes,
    long ManagedHeapBytes,
    long ManagedCommittedBytes,
    long ManagedFragmentedBytes,
    long LargeObjectHeapBytes,
    long TotalAllocatedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    TimeSpan TotalGcPause,
    TimeSpan Uptime,
    int HandleCount,
    int ThreadCount);

/// <summary>
/// The "Memory" section of Copy Diagnostics, so the same steps can be measured before and after a change.
/// Reading it costs a few system calls and never triggers a collection.
/// </summary>
public static class ProcessMemoryDiagnostics
{
    private const int LargeObjectHeapIndex = 3;

    /// <summary>Reads the current process's memory and GC counters. Values a platform can't report are 0.</summary>
    public static ProcessMemorySample Capture()
    {
        long workingSet = 0, peakWorkingSet = 0, privateBytes = 0;
        int handles = 0, threads = 0;
        TimeSpan uptime = TimeSpan.Zero;
        try
        {
            using var process = Process.GetCurrentProcess();
            workingSet = Read(() => process.WorkingSet64);
            peakWorkingSet = Read(() => process.PeakWorkingSet64);
            privateBytes = Read(() => process.PrivateMemorySize64);
            handles = (int)Read(() => process.HandleCount);
            threads = (int)Read(() => process.Threads.Count);
            uptime = TimeSpan.FromTicks(Read(() => Math.Max(0, (DateTime.Now - process.StartTime).Ticks)));
        }
        catch
        {
            // Diagnostics must never fail because one counter is unavailable.
        }

        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var generations = info.GenerationInfo;
        long loh = generations.Length > LargeObjectHeapIndex ? generations[LargeObjectHeapIndex].SizeAfterBytes : 0;

        return new ProcessMemorySample(
            WorkingSetBytes: workingSet,
            PeakWorkingSetBytes: peakWorkingSet,
            PrivateBytes: privateBytes,
            ManagedHeapBytes: info.HeapSizeBytes,
            ManagedCommittedBytes: info.TotalCommittedBytes,
            ManagedFragmentedBytes: info.FragmentedBytes,
            LargeObjectHeapBytes: loh,
            TotalAllocatedBytes: GC.GetTotalAllocatedBytes(precise: false),
            Gen0Collections: GC.CollectionCount(0),
            Gen1Collections: GC.CollectionCount(1),
            Gen2Collections: GC.CollectionCount(2),
            TotalGcPause: GC.GetTotalPauseDuration(),
            Uptime: uptime,
            HandleCount: handles,
            ThreadCount: threads);
    }

    /// <summary>Captures a sample and formats it as diagnostics rows.</summary>
    public static IReadOnlyList<(string Key, string Value)> CaptureRows() => Rows(Capture());

    /// <summary>Formats a sample as diagnostics rows (invariant culture, so reports compare across PCs).</summary>
    public static IReadOnlyList<(string Key, string Value)> Rows(ProcessMemorySample s)
    {
        ArgumentNullException.ThrowIfNull(s);
        double seconds = s.Uptime.TotalSeconds;
        string allocRate = seconds >= 1 ? $" ({Megabytes(s.TotalAllocatedBytes / seconds)}/s average)" : string.Empty;
        string pauseShare = seconds >= 1
            ? string.Create(CultureInfo.InvariantCulture, $" ({s.TotalGcPause.TotalSeconds / seconds * 100.0:0.00}% of uptime)")
            : string.Empty;

        return
        [
            ("working_set", $"{Megabytes(s.WorkingSetBytes)} (peak {Megabytes(s.PeakWorkingSetBytes)})"),
            ("private_bytes", Megabytes(s.PrivateBytes)),
            ("managed_heap", $"{Megabytes(s.ManagedHeapBytes)} after last GC (committed {Megabytes(s.ManagedCommittedBytes)}, free inside {Megabytes(s.ManagedFragmentedBytes)})"),
            ("large_object_heap", $"{Megabytes(s.LargeObjectHeapBytes)} after last GC"),
            ("allocated_since_launch", $"{Megabytes(s.TotalAllocatedBytes)}{allocRate}"),
            ("gc_collections", string.Create(CultureInfo.InvariantCulture, $"gen0 {s.Gen0Collections}, gen1 {s.Gen1Collections}, gen2 {s.Gen2Collections}")),
            ("gc_pause_total", string.Create(CultureInfo.InvariantCulture, $"{s.TotalGcPause.TotalSeconds:0.000} s{pauseShare}")),
            ("handles", s.HandleCount.ToString(CultureInfo.InvariantCulture)),
            ("threads", s.ThreadCount.ToString(CultureInfo.InvariantCulture)),
            ("uptime", Uptime(s.Uptime))
        ];
    }

    private static string Megabytes(double bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.0} MB");

    private static string Uptime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}h {t.Minutes}m {t.Seconds}s")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}m {t.Seconds}s");
    }

    private static long Read(Func<long> read)
    {
        try { return read(); }
        catch { return 0; }
    }
}
