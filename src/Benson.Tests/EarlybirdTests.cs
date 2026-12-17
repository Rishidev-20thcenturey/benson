using Benson.Core.Audio;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class EarlybirdTests
{
    [Test]
    public void Earlybird_LoadRealBundledWeightsAndStreamingSmoke()
    {
        var dir = EarlybirdLocalStt.ResolveModelDirectory();
        if (dir is null)
            Assert.Ignore("Earlybird-29M assets not staged.");

        Assert.That(EarlybirdLocalStt.IsAvailableOnDisk(dir), Is.True);
        var model = EarlybirdModel.Load(dir!);
        Assert.That(model.Tokenizer.VocabSize, Is.GreaterThanOrEqualTo(19000));

        var stream = new EarlybirdStream(model);
        // Feed 0.4s of silence (6400 samples) -> must not throw or crash
        var silence = new float[6400];
        var updates = stream.FeedBatch(silence);
        var finalUpdate = stream.Finish();
        Assert.That(finalUpdate, Is.Not.Null);
        Assert.That(stream.DurationSeconds, Is.GreaterThan(0.0));
        stream.Reset();
        Assert.That(stream.DurationSeconds, Is.EqualTo(0.0));
    }

    [Test]
    public void Earlybird_CommandWordsStripsWakeWordAndMergeParakeetSpan()
    {
        var update = new EarlybirdUpdate(1.0, "Benson open YouTube",
        [
            new EarlybirdWord("Benson", 0.60f),
            new EarlybirdWord("open", 0.99f),
            new EarlybirdWord("YouTube", 0.98f)
        ], []);
        Assert.That(update.MinCommandWordConfidence("benson", capturedViaWakeWord: true), Is.GreaterThanOrEqualTo(0.98f));

        var lowConf = new List<EarlybirdWord>
        {
            new("open", 0.99f),
            new("krack", 0.40f),
            new("now", 0.99f)
        };
        var merged = EarlybirdLocalStt.MergeParakeetSpan(lowConf, "open Slack now", 0.88f);
        Assert.That(merged.ToLowerInvariant(), Does.Contain("slack"));
    }
}
