using System.Text.Json;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Vision;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class ScreenHistoryTests
{
    [Test]
    public void PruneKeyframes_EnforcesMaxTenFramesAndTenSecondExpiry()
    {
        const double now = 100.0;
        var frames = new List<ScreenHistoryKeyframe>();
        for (int i = 0; i < 15; i++)
        {
            frames.Add(new ScreenHistoryKeyframe(85.0 + i, (ulong)(i + 1), [0xFF, 0xD8], 640, 360, string.Empty));
        }

        var pruned = ScreenHistoryPolicy.PruneKeyframes(frames, now);
        Assert.That(pruned.Count, Is.EqualTo(ScreenHistoryPolicy.MaxFrames));
        Assert.That(pruned[0].CapturedAtSeconds, Is.EqualTo(90.0));
        Assert.That(pruned[^1].CapturedAtSeconds, Is.EqualTo(99.0));

        var dense = Enumerable.Range(0, 12)
            .Select(i => new ScreenHistoryKeyframe(94.0 + i * 0.5, (ulong)(i + 1), [0xFF, 0xD8], 640, 360, string.Empty))
            .ToList();
        var capped = ScreenHistoryPolicy.PruneKeyframes(dense, now);
        Assert.That(capped.Count, Is.EqualTo(10));
        Assert.That(capped[0].CapturedAtSeconds, Is.EqualTo(95.0));
        Assert.That(capped[^1].CapturedAtSeconds, Is.EqualTo(99.5));
    }

    [Test]
    public void ShouldRecordKeyframe_ThrottlesAndDetectsChanges()
    {
        Assert.That(ScreenHistoryPolicy.ShouldRecordKeyframe(null, null, 10.0, 0x0F0FUL), Is.True);
        Assert.That(ScreenHistoryPolicy.ShouldRecordKeyframe(10.0, 0x1000UL, 10.6, 0xFFFFUL), Is.False);
        Assert.That(ScreenHistoryPolicy.ShouldRecordKeyframe(10.0, 0x1000UL, 11.0, 0x1007UL), Is.True);
        Assert.That(ScreenHistoryPolicy.ShouldRecordKeyframe(10.0, 0x1000UL, 12.0, 0x1003UL), Is.False);
        Assert.That(ScreenHistoryPolicy.ShouldRecordKeyframe(10.0, 0x1000UL, 13.6, 0x1000UL), Is.True);
    }

    [Test]
    public void SelectFilmstripEntries_KeepsEndpointsAndLabelsNow()
    {
        const double now = 50.0;
        var timestamps = Enumerable.Range(0, 10).Select(i => 41.0 + i).ToArray();
        ulong[] hashes = [0x01, 0x01, 0xFF, 0xFF, 0xF0F0, 0xF0F0, 0xAAAA, 0xAAAA, 0x5555, 0xFFFF0000];

        var picks = ScreenHistoryPolicy.SelectFilmstripEntries(timestamps, hashes, now, 10.0);
        Assert.That(picks.Count, Is.EqualTo(ScreenHistoryPolicy.MaxFilmstripTiles));
        Assert.That(picks[0], Is.EqualTo((0, "-9s")));
        Assert.That(picks[^1], Is.EqualTo((9, "Now")));

        var single = ScreenHistoryPolicy.SelectFilmstripEntries([49.5], [0x1UL], now);
        Assert.That(single, Is.Empty);
    }

    [Test]
    public void ComputeGridLayout_RespectsMaxWidthAndTileCounts()
    {
        var two = ScreenHistoryPolicy.ComputeGridLayout(2, 640, 360);
        Assert.That(two, Is.Not.Null);
        Assert.That(two!.Columns, Is.EqualTo(2));
        Assert.That(two.Rows, Is.EqualTo(1));
        Assert.That(two.CanvasSize.Width, Is.LessThanOrEqualTo(ScreenHistoryPolicy.FilmstripMaxWidth));

        var four = ScreenHistoryPolicy.ComputeGridLayout(4, 640, 360);
        Assert.That(four, Is.Not.Null);
        Assert.That(four!.Columns, Is.EqualTo(2));
        Assert.That(four.Rows, Is.EqualTo(2));
        Assert.That(four.Tiles.Count, Is.EqualTo(4));
        Assert.That(four.CanvasSize.Width, Is.LessThanOrEqualTo(ScreenHistoryPolicy.FilmstripMaxWidth));

        var six = ScreenHistoryPolicy.ComputeGridLayout(6, 640, 360);
        Assert.That(six, Is.Not.Null);
        Assert.That(six!.Columns, Is.EqualTo(3));
        Assert.That(six.Rows, Is.EqualTo(2));
        Assert.That(six.Tiles.Count, Is.EqualTo(6));
        Assert.That(six.CanvasSize.Width, Is.LessThanOrEqualTo(ScreenHistoryPolicy.FilmstripMaxWidth));
    }

    [Test]
    public void ShouldAutoAttachFilmstripOnTurn1_MatchesTemporalQueriesAndSkipsDirectActions()
    {
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("What just happened?"), Is.True);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("what was that popup a second ago"), Is.True);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("What's happening in this video?"), Is.True);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("Did that finish loading?"), Is.True);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("What flashed on screen?"), Is.True);

        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("Open YouTube"), Is.False);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("Summarize this page"), Is.False);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("Click the popup that just appeared"), Is.False);
        Assert.That(ScreenHistoryPolicy.ShouldAutoAttachFilmstripOnTurn1("Circle what just changed"), Is.False);
    }

    [Test]
    public void SchemaAndOrchestrator_IncludeScreenHistoryOpAndPromptNote()
    {
        using var doc = JsonDocument.Parse(JarvisPrompts.ExecuteBatchSchemaJson);
        var actionProps = doc.RootElement
            .GetProperty("properties")
            .GetProperty("actions")
            .GetProperty("items")
            .GetProperty("properties");

        var ops = actionProps.GetProperty("op").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.That(ops, Does.Contain("screen_history"));
        Assert.That(actionProps.TryGetProperty("seconds", out _), Is.True);

        Assert.That(OrchestratorHelpers.ObserveRequiredOps, Does.Contain("screen_history"));
        Assert.That(OrchestratorHelpers.InfoGatheringOps, Does.Contain("screen_history"));
        Assert.That(OrchestratorHelpers.NarratingStatusLabel(new ActionStep { Op = "screen_history" }), Is.EqualTo("Reading"));

        var strip = new ScreenFilmstrip([0xFF, 0xD8], new SizeD(1280, 720), 4, 8.0, ["-8s", "-5s", "-2s", "Now"], 1, 4);
        var note = ScreenHistoryPolicy.TurnPromptNote(strip);
        Assert.That(note, Does.Contain("4 frames"));
        Assert.That(note, Does.Contain("NOT clickable pixel coordinates"));
        Assert.That(note, Does.Contain("redacted 1 sensitive box"));
    }
}
