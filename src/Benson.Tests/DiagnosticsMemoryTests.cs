using System.Globalization;
using Benson.Core.Networking;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class DiagnosticsMemoryTests
{
    private const long Mb = 1024L * 1024L;

    private static readonly ProcessMemorySample FixedSample = new(
        WorkingSetBytes: 412 * Mb + Mb / 2,
        PeakWorkingSetBytes: 655 * Mb,
        PrivateBytes: 380 * Mb,
        ManagedHeapBytes: 120 * Mb,
        ManagedCommittedBytes: 180 * Mb,
        ManagedFragmentedBytes: 12 * Mb,
        LargeObjectHeapBytes: 48 * Mb,
        TotalAllocatedBytes: 6_000 * Mb,
        Gen0Collections: 120,
        Gen1Collections: 30,
        Gen2Collections: 12,
        TotalGcPause: TimeSpan.FromMilliseconds(1_842),
        Uptime: TimeSpan.FromSeconds(600),
        HandleCount: 1_234,
        ThreadCount: 56);

    [Test]
    public void Rows_FormatEveryCounterInInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            // A comma-decimal culture must not leak into the report.
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var rows = ProcessMemoryDiagnostics.Rows(FixedSample);
            Assert.That(rows, Is.EqualTo(new (string, string)[]
            {
                ("working_set", "412.5 MB (peak 655.0 MB)"),
                ("private_bytes", "380.0 MB"),
                ("managed_heap", "120.0 MB after last GC (committed 180.0 MB, free inside 12.0 MB)"),
                ("large_object_heap", "48.0 MB after last GC"),
                ("allocated_since_launch", "6000.0 MB (10.0 MB/s average)"),
                ("gc_collections", "gen0 120, gen1 30, gen2 12"),
                ("gc_pause_total", "1.842 s (0.31% of uptime)"),
                ("handles", "1234"),
                ("threads", "56"),
                ("uptime", "10m 0s")
            }));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void Rows_SkipRatesBeforeTheFirstSecondAndShowHours()
    {
        var young = ProcessMemoryDiagnostics.Rows(FixedSample with { Uptime = TimeSpan.Zero }).ToDictionary(r => r.Key, r => r.Value);
        Assert.That(young["allocated_since_launch"], Is.EqualTo("6000.0 MB"));
        Assert.That(young["gc_pause_total"], Is.EqualTo("1.842 s"));
        Assert.That(young["uptime"], Is.EqualTo("0m 0s"));

        var old = ProcessMemoryDiagnostics.Rows(FixedSample with { Uptime = new TimeSpan(26, 3, 4) }).ToDictionary(r => r.Key, r => r.Value);
        Assert.That(old["uptime"], Is.EqualTo("26h 3m 4s"));
    }

    [Test]
    public void Capture_ReadsThisProcess()
    {
        _ = new byte[200_000]; // at least one large allocation so the counters have something to count
        var sample = ProcessMemoryDiagnostics.Capture();
        Assert.That(sample.WorkingSetBytes, Is.GreaterThan(0));
        Assert.That(sample.TotalAllocatedBytes, Is.GreaterThan(0));
        Assert.That(sample.ThreadCount, Is.GreaterThan(0));
        Assert.That(sample.Uptime, Is.GreaterThanOrEqualTo(TimeSpan.Zero));
        Assert.That(sample.Gen2Collections, Is.LessThanOrEqualTo(sample.Gen0Collections));
        Assert.That(ProcessMemoryDiagnostics.CaptureRows().Select(r => r.Key), Does.Contain("working_set").And.Contain("allocated_since_launch"));
    }

    private static DiagnosticsSnapshot Snapshot(IReadOnlyList<(string Key, string Value)>? memory) => new(
        AppVersion: "0.5.9",
        Build: "100",
        OsVersion: "Windows 11",
        Settings: [("provider", "Anthropic")],
        Models: [("active_model", "claude-haiku-5-5")],
        Permissions: [("microphone", "granted")],
        Timings: [],
        LastError: null,
        RecentLog: ["Benson: done"],
        Memory: memory);

    [Test]
    public void Render_AddsMemorySectionOnlyWhenProvided()
    {
        string without = DiagnosticsReport.Render(Snapshot(null));
        Assert.That(without, Does.Not.Contain("Memory:"));
        Assert.That(DiagnosticsReport.Render(Snapshot([])), Is.EqualTo(without));

        string with = DiagnosticsReport.Render(Snapshot(ProcessMemoryDiagnostics.Rows(FixedSample)));
        Assert.That(with, Does.Contain("\nMemory:" + Environment.NewLine + "  working_set: 412.5 MB (peak 655.0 MB)"));
        Assert.That(with, Does.Contain("  gc_collections: gen0 120, gen1 30, gen2 12"));
        Assert.That(with.IndexOf("Permissions:", StringComparison.Ordinal), Is.LessThan(with.IndexOf("Memory:", StringComparison.Ordinal)));
        Assert.That(with.IndexOf("Memory:", StringComparison.Ordinal), Is.LessThan(with.IndexOf("Recent Log", StringComparison.Ordinal)));

        // Everything else in the report is unchanged by the new section.
        string memoryBlock = Environment.NewLine + "Memory:" + Environment.NewLine +
            string.Concat(ProcessMemoryDiagnostics.Rows(FixedSample).Select(r => $"  {r.Key}: {r.Value}{Environment.NewLine}"));
        Assert.That(with.Replace(memoryBlock, string.Empty, StringComparison.Ordinal), Is.EqualTo(without));
    }
}
