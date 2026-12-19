using System.Buffers.Binary;
using System.Text;
using Benson.Core.Audio;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// Offline voice CI regression gate running against <c>resources/Shared/voice-golden-vectors.json</c>
/// and <c>resources/Shared/voice-regression-corpus.json</c>.
/// </summary>
[TestFixture]
public sealed class VoiceRegressionTests
{
    private readonly VoiceLexicon.Resolved _english = new(VoiceLexicon.BuiltIn, ["en-US"]);

    private static string RequireSharedFile(string fileName)
    {
        var path = VoiceLexicon.ResolveSharedFile(fileName);
        Assert.That(path, Is.Not.Null, $"Expected shared data file resources/Shared/{fileName} to exist.");
        return path!;
    }

    private static VoiceRegressionHarness.GoldenVectors LoadGoldenVectors() =>
        VoiceRegressionHarness.DecodeGoldenVectors(File.ReadAllBytes(RequireSharedFile(VoiceRegressionHarness.GoldenVectorsFileName)));

    private static VoiceRegressionHarness.Corpus LoadCorpus() =>
        VoiceRegressionHarness.DecodeCorpus(File.ReadAllBytes(RequireSharedFile(VoiceRegressionHarness.CorpusFileName)));

    // MARK: - Golden vectors (cross-platform parity with macOS)

    [Test]
    public void GoldenIntentVectors_AllPass()
    {
        var golden = LoadGoldenVectors();
        Assert.That(golden.SchemaVersion, Is.EqualTo(1));
        Assert.That(golden.Intents.Count, Is.GreaterThanOrEqualTo(50));

        var failures = VoiceRegressionHarness.EvaluateGoldenVectors(golden, _english);
        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));

        foreach (var v in golden.Intents)
        {
            var result = VoiceIntentClassifier.Classify(v.Transcript, v.Context, golden.WakeWord, _english);
            Assert.That(result.Intent, Is.EqualTo(v.Intent), $"[{v.Id}] \"{v.Transcript}\" in {v.Context}");
            if (v.Command is not null)
            {
                Assert.That(result.Command, Is.EqualTo(v.Command), $"[{v.Id}] command text");
            }
        }
    }

    [Test]
    public void GoldenEndpointVectors_AllPass()
    {
        var golden = LoadGoldenVectors();
        Assert.That(golden.Endpoint.Count, Is.GreaterThanOrEqualTo(15));

        foreach (var v in golden.Endpoint)
        {
            bool usingEarlybird = string.Equals(v.Engine, "earlybird", StringComparison.OrdinalIgnoreCase);
            int ms = VoiceEndpointPolicy.TargetSilenceMs(v.Partial, new VoiceEndpointPolicy.Context(usingEarlybird), _english);
            Assert.That(ms, Is.EqualTo(v.SilenceMs), $"[{v.Id}] \"{v.Partial}\" on {v.Engine}");
        }
    }

    // MARK: - Regression corpus gate

    [Test]
    public void VoiceLoop_HoldsItsNumbers_OnSharedCorpus()
    {
        var corpus = LoadCorpus();
        var report = VoiceRegressionHarness.Run(corpus, usingEarlybird: true, lexicon: _english);
        TestContext.Progress.WriteLine("VOICE REGRESSION (transcript layer)");
        TestContext.Progress.WriteLine(report.Summary);

        var violations = VoiceRegressionHarness.Violations(report);
        Assert.That(
            violations,
            Is.Empty,
            "A voice regression number got worse: " + string.Join("; ", violations));

        Assert.That(report.WakeRecall, Is.EqualTo(1.0), $"missed: [{string.Join(", ", report.MissedWakeIds)}]");
        Assert.That(report.FalseWakeIds, Is.Empty, "A mention of the name must never wake Benson.");
        Assert.That(report.WrongCommandIds, Is.Empty);
        Assert.That(report.SideConversationDropped, Is.EqualTo(corpus.SideConversation.Count));
        Assert.That(report.CommandsWronglyDropped, Is.Empty);
        Assert.That(report.LostRemainderIds, Is.Empty, "Words after an early cut must still reach Benson.");
        Assert.That(report.EndpointByKind["instant"].DelayP50Ms, Is.EqualTo(300));
        Assert.That(report.EndpointByKind["complete"].DelayP50Ms, Is.EqualTo(460));
        Assert.That(report.EndpointByKind["thinkingPause"].EarlyCuts, Is.EqualTo(0));
    }

    [Test]
    public void Corpus_IsWellFormed()
    {
        var corpus = LoadCorpus();
        Assert.That(corpus.SchemaVersion, Is.EqualTo(1));
        Assert.That(corpus.WakePositives.Count, Is.GreaterThanOrEqualTo(20));
        Assert.That(corpus.WakeNegatives.Count, Is.GreaterThanOrEqualTo(20));
        Assert.That(corpus.Utterances.Count, Is.GreaterThanOrEqualTo(40));
        Assert.That(corpus.SideConversation.Count, Is.GreaterThanOrEqualTo(10));
        Assert.That(corpus.OpenMicCommands.Count, Is.GreaterThanOrEqualTo(10));

        var ids = corpus.WakePositives.Select(x => x.Id)
            .Concat(corpus.WakeNegatives.Select(x => x.Id))
            .Concat(corpus.Utterances.Select(x => x.Id))
            .ToList();
        Assert.That(ids.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(ids.Count), "Corpus IDs must be unique.");

        var knownKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            "complete", "deictic", "instant", "midPause", "thinkingPause", "contentPause"
        };
        foreach (var utterance in corpus.Utterances)
        {
            Assert.That(knownKinds.Contains(utterance.Kind), Is.True, $"{utterance.Id}: unknown kind {utterance.Kind}");
            int words = utterance.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            Assert.That(utterance.GapsMs.Count, Is.EqualTo(words - 1), $"{utterance.Id}: one gap per word boundary");
        }

        // Every mention really contains the wake word, or it would prove nothing.
        foreach (var item in corpus.WakeNegatives.Where(x => x.Id != "n14"))
        {
            Assert.That(item.Text.ToLowerInvariant(), Does.Contain(corpus.WakeWord), item.Id);
        }
    }

    [Test]
    public void Gate_CatchesDeliberateRegressions()
    {
        var corpus = LoadCorpus();

        // 1. Over-eager endpoint cuts natural mid-sentence pauses.
        var eager = VoiceLexicon.BuiltIn with
        {
            Endpoint = VoiceLexicon.BuiltIn.Endpoint with
            {
                Earlybird = VoiceLexicon.BuiltIn.Endpoint.Earlybird with
                {
                    FourPlusWordsMs = 300,
                    ThreeWordsMs = 300,
                    ShortMs = 300
                }
            }
        };
        var eagerReport = VoiceRegressionHarness.Run(corpus, usingEarlybird: true, lexicon: new VoiceLexicon.Resolved(eager, ["en-US"]));
        Assert.That(eagerReport.EndpointByKind["midPause"].EarlyCuts, Is.GreaterThan(1));
        Assert.That(VoiceRegressionHarness.Violations(eagerReport), Is.Not.Empty);

        // 2. Sluggish endpoint shows up as higher p50 delay.
        var slow = VoiceLexicon.BuiltIn with
        {
            Endpoint = VoiceLexicon.BuiltIn.Endpoint with
            {
                Earlybird = VoiceLexicon.BuiltIn.Endpoint.Earlybird with { FourPlusWordsMs = 900 }
            }
        };
        var slowReport = VoiceRegressionHarness.Run(corpus, usingEarlybird: true, lexicon: new VoiceLexicon.Resolved(slow, ["en-US"]));
        Assert.That(slowReport.EndpointByKind["complete"].DelayP50Ms, Is.EqualTo(900));
        Assert.That(
            VoiceRegressionHarness.Violations(slowReport).Any(v => v.Contains("endpoint delay", StringComparison.Ordinal)),
            Is.True);

        // 3. Forgetting titles and determiners brings false wakes back.
        var naive = VoiceLexicon.BuiltIn with
        {
            Wake = VoiceLexicon.BuiltIn.Wake with
            {
                TitleWords = [],
                NonAddressPrecedingWords = []
            }
        };
        var naiveReport = VoiceRegressionHarness.Run(corpus, usingEarlybird: true, lexicon: new VoiceLexicon.Resolved(naive, ["en-US"]));
        Assert.That(naiveReport.FalseWakeIds, Is.Not.Empty);
        Assert.That(
            VoiceRegressionHarness.Violations(naiveReport).Any(v => v.Contains("false wakes", StringComparison.Ordinal)),
            Is.True);

        // 4. Shortening the trailing continuation wait cuts thinking pauses.
        var deaf = VoiceLexicon.BuiltIn with
        {
            Endpoint = VoiceLexicon.BuiltIn.Endpoint with { TrailingContinuationMs = 400 }
        };
        var deafReport = VoiceRegressionHarness.Run(corpus, usingEarlybird: true, lexicon: new VoiceLexicon.Resolved(deaf, ["en-US"]));
        Assert.That(deafReport.EndpointByKind["thinkingPause"].EarlyCuts, Is.GreaterThan(0));
        Assert.That(VoiceRegressionHarness.Violations(deafReport), Is.Not.Empty);
    }

    // MARK: - Replay and audio helper tests

    [Test]
    public void EndpointReplay_TellsInstantSplitsFromEarlyCuts()
    {
        static VoiceRegressionHarness.Corpus.Utterance MakeUtterance(string text, Dictionary<int, int> gaps)
        {
            int words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            var all = Enumerable.Repeat(120, Math.Max(0, words - 1)).ToArray();
            foreach (var (idx, gap) in gaps) all[idx] = gap;
            return new VoiceRegressionHarness.Corpus.Utterance("t", "midPause", text, all);
        }

        // "open youtube" is a complete instant command: a 420 ms pause commits it and the rest arrives as follow-up.
        var split = VoiceRegressionHarness.ReplayEndpoint(
            MakeUtterance("open youtube and search for lofi beats", new Dictionary<int, int> { [1] = 420 }),
            usingEarlybird: true,
            lexicon: _english);
        Assert.That(split.CutAfterWord, Is.EqualTo(1));
        Assert.That(split.CutPrefixWasInstant, Is.True);
        Assert.That(split.RemainderKept, Is.True);

        // The same pause inside an ordinary sentence does not end it.
        var held = VoiceRegressionHarness.ReplayEndpoint(
            MakeUtterance("scroll down slowly until the end", new Dictionary<int, int> { [2] = 430 }),
            usingEarlybird: true,
            lexicon: _english);
        Assert.That(held.CutAfterWord, Is.Null);
        Assert.That(held.RemainderKept, Is.Null);
        Assert.That(held.FinalDelayMs, Is.EqualTo(460));

        // A long pause after a content word ends it, and the rest is still delivered within grace.
        var cut = VoiceRegressionHarness.ReplayEndpoint(
            MakeUtterance("send a message to sarah saying I am late", new Dictionary<int, int> { [4] = 1000 }),
            usingEarlybird: true,
            lexicon: _english);
        Assert.That(cut.CutAfterWord, Is.EqualTo(4));
        Assert.That(cut.CutPrefixWasInstant, Is.False);
        Assert.That(cut.RemainderKept, Is.True);

        // A long pause after "to" is a thinking pause and is waited out.
        var thinking = VoiceRegressionHarness.ReplayEndpoint(
            MakeUtterance("send a message to sarah saying I am late", new Dictionary<int, int> { [3] = 1100 }),
            usingEarlybird: true,
            lexicon: _english);
        Assert.That(thinking.CutAfterWord, Is.Null);
    }

    [Test]
    public void Steering_AcceptsRestOfCutSentenceWithinGraceWindow()
    {
        const string rest = "saying I am late";
        Assert.That(OpenMicAddressee.AllowsSteering(rest, _english), Is.False);
        Assert.That(OpenMicAddressee.AllowsSteering(rest, secondsSinceOwnCommand: 2.5, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.AllowsSteering(rest, secondsSinceOwnCommand: 5.9, lexicon: _english), Is.True);
        Assert.That(OpenMicAddressee.AllowsSteering(rest, secondsSinceOwnCommand: 6.5, lexicon: _english), Is.False);
        Assert.That(OpenMicAddressee.AllowsSteering(rest, secondsSinceOwnCommand: null, lexicon: _english), Is.False);
        Assert.That(OpenMicAddressee.AllowsSteering(rest, secondsSinceOwnCommand: -1.0, lexicon: _english), Is.False);

        // Plain side conversation never steers, however soon it comes.
        Assert.That(
            OpenMicAddressee.AllowsSteering("I think we should leave around six", secondsSinceOwnCommand: 1.0, lexicon: _english),
            Is.False);
        Assert.That(
            OpenMicAddressee.AllowsSteering("did you see the game last night", secondsSinceOwnCommand: 1.0, lexicon: _english),
            Is.False);

        // A real command steers at any time.
        Assert.That(OpenMicAddressee.AllowsSteering("use Safari instead", secondsSinceOwnCommand: 60.0, lexicon: _english), Is.True);
        Assert.That(VoiceLexicon.BuiltIn.Endpoint.SteeringContinuationGraceMs, Is.EqualTo(6000));
    }

    [Test]
    public void WakeTiming_FromRecognizerPartials()
    {
        double? Wake(params VoiceRegressionHarness.TimedPartial[] partials) =>
            VoiceRegressionHarness.WakeTime(partials, "benson", _english);

        // Direct address wakes on the first partial that shows it.
        Assert.That(
            Wake(
                new(0.24, "Ben"),
                new(0.40, "Benson"),
                new(0.90, "Benson open")),
            Is.EqualTo(0.40));

        // Recognizer spelling of a title is still a title.
        Assert.That(
            Wake(
                new(0.3, "Sargent"),
                new(0.6, "Sargent Benson"),
                new(0.9, "Sargent Benson, stop"),
                new(1.4, "Sergeant Benson, stop right there.")),
            Is.Null);

        // "a benson" alone wakes only after staying unchanged for the bare-wake delay.
        Assert.That(Wake(new(0.5, "a benson"), new(0.7, "a benson")), Is.Null);
        Assert.That(
            Wake(new(0.5, "a benson"), new(0.7, "a benson"), new(0.96, "a benson")),
            Is.EqualTo(0.96));

        // More words cancel it.
        Assert.That(
            Wake(new(0.5, "a benson"), new(0.8, "a benson burner"), new(1.6, "a benson burner")),
            Is.Null);

        // Hypotheticals and empty streams never wake.
        Assert.That(Wake(new(0.5, "if I say"), new(1.0, "if I say Benson open YouTube")), Is.Null);
        Assert.That(Wake(), Is.Null);
    }

    [Test]
    public void SpeechEndDetection_AndSilentAudioTreatedAsNoSpeech()
    {
        var samples = new float[4_800 + 8_000 + 16_000];
        for (int i = 0; i < 8_000; i++)
        {
            samples[4_800 + i] = 0.3f * MathF.Sin(i * 0.2f);
        }

        Assert.That(VoiceRegressionHarness.SpeechEndSeconds(samples), Is.EqualTo(0.8).Within(0.03));
        Assert.That(VoiceRegressionHarness.SpeechEndSeconds(new float[16_000]), Is.EqualTo(0.0));
        Assert.That(VoiceRegressionHarness.SpeechEndSeconds([]), Is.EqualTo(0.0));

        // Silent-audio = no-speech fix: all-zero, near-silent, or too-short synthesized clips return null.
        Assert.That(VoiceRegressionHarness.ValidateSynthesizedSpeech(new float[16_000]), Is.Null);
        var quietFloat = Enumerable.Repeat(0.005f, 4_000).ToArray();
        Assert.That(VoiceRegressionHarness.ValidateSynthesizedSpeech(quietFloat), Is.Null);
        var tooShortFloat = Enumerable.Repeat(0.25f, 800).ToArray();
        Assert.That(VoiceRegressionHarness.ValidateSynthesizedSpeech(tooShortFloat), Is.Null);

        var validFloat = new float[4_000];
        for (int i = 0; i < validFloat.Length; i++) validFloat[i] = 0.25f * MathF.Sin(i * 0.2f);
        var acceptedFloat = VoiceRegressionHarness.ValidateSynthesizedSpeech(validFloat);
        Assert.That(acceptedFloat, Is.Not.Null);
        Assert.That(acceptedFloat!.Length, Is.EqualTo(validFloat.Length));

        // Int16 overload matches the same rules.
        Assert.That(VoiceRegressionHarness.ValidateSynthesizedSpeech(new short[16_000]), Is.Null);
        var quietPcm = Enumerable.Repeat((short)100, 4_000).ToArray();
        Assert.That(VoiceRegressionHarness.ValidateSynthesizedSpeech(quietPcm), Is.Null);
        var validPcm = Enumerable.Repeat((short)8_000, 4_000).ToArray();
        var acceptedPcm = VoiceRegressionHarness.ValidateSynthesizedSpeech(validPcm);
        Assert.That(acceptedPcm, Is.Not.Null);
        Assert.That(acceptedPcm!.Length, Is.EqualTo(validPcm.Length));
    }

    [Test]
    public void WavParsing_HandlesCanonicalExtraChunksAndStreamedPlaceholderSizes()
    {
        static byte[] BuildWav(short[] samples, uint? declaredDataSize = null, bool extraChunk = false)
        {
            using var ms = new MemoryStream();
            void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
            void WriteU32(uint v)
            {
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
                ms.Write(buf);
            }
            void WriteU16(ushort v)
            {
                Span<byte> buf = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
                ms.Write(buf);
            }

            WriteAscii("RIFF");
            WriteU32(0);
            WriteAscii("WAVE");
            WriteAscii("fmt ");
            WriteU32(16);
            WriteU16(1);
            WriteU16(1);
            WriteU32(16_000);
            WriteU32(32_000);
            WriteU16(2);
            WriteU16(16);

            if (extraChunk)
            {
                WriteAscii("LIST");
                WriteU32(3);
                ms.Write([1, 2, 3, 0]); // odd-sized chunk plus its pad byte
            }

            WriteAscii("data");
            WriteU32(declaredDataSize ?? (uint)(samples.Length * 2));
            Span<byte> sampleBuf = stackalloc byte[2];
            foreach (var sample in samples)
            {
                BinaryPrimitives.WriteInt16LittleEndian(sampleBuf, sample);
                ms.Write(sampleBuf);
            }
            return ms.ToArray();
        }

        short[] samples = Enumerable.Range(0, 40).Select(i => (short)(i * 100 - 2_000)).ToArray();
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav(BuildWav(samples)), Is.EqualTo(samples));
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav(BuildWav(samples, extraChunk: true)), Is.EqualTo(samples));
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav(BuildWav(samples, declaredDataSize: 0)), Is.EqualTo(samples));
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav(BuildWav(samples, declaredDataSize: 0xFFFF_FFFFu)), Is.EqualTo(samples));
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav(Encoding.UTF8.GetBytes("not a wav file at all, just some text to fill it")), Is.Null);
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav([]), Is.Null);
        Assert.That(VoiceRegressionHarness.Pcm16SamplesFromWav(BuildWav([])), Is.Null);
    }

    [Test]
    public void CommandLineGate_ExitsCleanOnShippedCorpus()
    {
        var corpusPath = RequireSharedFile(VoiceRegressionHarness.CorpusFileName);
        using var output = new StringWriter();
        int exitCode = VoiceRegressionHarness.RunCommandLine(
            ["Benson", "--voice-regression", "--corpus", corpusPath],
            output);

        Assert.That(exitCode, Is.EqualTo(0), output.ToString());
        Assert.That(output.ToString(), Does.Contain("wake recall: 100%"));
        Assert.That(output.ToString(), Does.Not.Contain("REGRESSION:"));
    }
}
