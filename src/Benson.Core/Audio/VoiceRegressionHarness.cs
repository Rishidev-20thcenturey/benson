using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Benson.Core.Audio;

/// <summary>
/// Headless replay of the voice loop's decisions, faster than real time and with no microphone,
/// model download, or network. Feeds transcripts word by word through the same wake, endpoint,
/// and addressee logic the app runs, and evaluates both <c>voice-golden-vectors.json</c> and
/// <c>voice-regression-corpus.json</c>.
/// </summary>
public static class VoiceRegressionHarness
{
    public const string CorpusFileName = "voice-regression-corpus.json";
    public const string GoldenVectorsFileName = "voice-golden-vectors.json";
    public const int MinSynthesizedSpeechSamples = 1_600;
    public const float MinSynthesizedPeakAmplitude = 0.01f;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    // MARK: - Corpus & Golden Vectors Schemas

    public sealed record Corpus
    {
        public sealed record WakeCase(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("text")] string Text,
            [property: JsonPropertyName("command")] string? Command = null,
            [property: JsonPropertyName("speak")] bool? Speak = null);

        public sealed record Utterance(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("kind")] string Kind,
            [property: JsonPropertyName("text")] string Text,
            [property: JsonPropertyName("gapsMs")] IReadOnlyList<int> GapsMs);

        [JsonPropertyName("schemaVersion")]
        public required int SchemaVersion { get; init; }

        [JsonPropertyName("wakeWord")]
        public required string WakeWord { get; init; }

        [JsonPropertyName("wakePositives")]
        public required IReadOnlyList<WakeCase> WakePositives { get; init; }

        [JsonPropertyName("wakeNegatives")]
        public required IReadOnlyList<WakeCase> WakeNegatives { get; init; }

        [JsonPropertyName("utterances")]
        public required IReadOnlyList<Utterance> Utterances { get; init; }

        [JsonPropertyName("sideConversation")]
        public required IReadOnlyList<string> SideConversation { get; init; }

        [JsonPropertyName("openMicCommands")]
        public required IReadOnlyList<string> OpenMicCommands { get; init; }
    }

    public sealed record GoldenVectors
    {
        public sealed record IntentVector(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("context")] VoiceIntentClassifier.Context Context,
            [property: JsonPropertyName("transcript")] string Transcript,
            [property: JsonPropertyName("intent")] VoiceIntentClassifier.Intent Intent,
            [property: JsonPropertyName("command")] string? Command = null);

        public sealed record EndpointVector(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("partial")] string Partial,
            [property: JsonPropertyName("engine")] string Engine,
            [property: JsonPropertyName("silenceMs")] int SilenceMs);

        public sealed record ShortcutVector(
            [property: JsonPropertyName("id")] string Id,
            [property: JsonPropertyName("utterance")] string Utterance,
            [property: JsonPropertyName("kind")] string Kind,
            [property: JsonPropertyName("trigger")] string? Trigger = null,
            [property: JsonPropertyName("action")] string? Action = null);

        [JsonPropertyName("schemaVersion")]
        public required int SchemaVersion { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("wakeWord")]
        public required string WakeWord { get; init; }

        [JsonPropertyName("intents")]
        public required IReadOnlyList<IntentVector> Intents { get; init; }

        [JsonPropertyName("endpoint")]
        public required IReadOnlyList<EndpointVector> Endpoint { get; init; }

        [JsonPropertyName("shortcuts")]
        public IReadOnlyList<ShortcutVector>? Shortcuts { get; init; }
    }

    public static Corpus DecodeCorpus(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize<Corpus>(utf8Json, JsonOptions)
        ?? throw new InvalidDataException("Failed to decode voice regression corpus.");

    public static Corpus DecodeCorpus(string json) =>
        JsonSerializer.Deserialize<Corpus>(json, JsonOptions)
        ?? throw new InvalidDataException("Failed to decode voice regression corpus.");

    public static GoldenVectors DecodeGoldenVectors(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize<GoldenVectors>(utf8Json, JsonOptions)
        ?? throw new InvalidDataException("Failed to decode voice golden vectors.");

    public static GoldenVectors DecodeGoldenVectors(string json) =>
        JsonSerializer.Deserialize<GoldenVectors>(json, JsonOptions)
        ?? throw new InvalidDataException("Failed to decode voice golden vectors.");

    /// <summary>
    /// Evaluates all intent and endpoint vectors in <paramref name="golden"/>. Returns an empty list on full pass.
    /// </summary>
    public static IReadOnlyList<string> EvaluateGoldenVectors(
        GoldenVectors golden,
        VoiceLexicon.Resolved? lexicon = null)
    {
        ArgumentNullException.ThrowIfNull(golden);
        var lex = lexicon ?? new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["en-US"]);
        var failures = new List<string>();

        foreach (var v in golden.Intents)
        {
            var result = VoiceIntentClassifier.Classify(v.Transcript, v.Context, golden.WakeWord, lex);
            if (result.Intent != v.Intent)
            {
                failures.Add($"[{v.Id}] expected intent {v.Intent} but got {result.Intent} for \"{v.Transcript}\" in {v.Context}");
            }
            else if (v.Command is not null && !string.Equals(result.Command, v.Command, StringComparison.Ordinal))
            {
                failures.Add($"[{v.Id}] expected command \"{v.Command}\" but got \"{result.Command}\"");
            }
        }

        foreach (var v in golden.Endpoint)
        {
            bool usingEarlybird = string.Equals(v.Engine, "earlybird", StringComparison.OrdinalIgnoreCase);
            int ms = VoiceEndpointPolicy.TargetSilenceMs(
                v.Partial,
                new VoiceEndpointPolicy.Context(usingEarlybird),
                lex);
            if (ms != v.SilenceMs)
            {
                failures.Add($"[{v.Id}] expected {v.SilenceMs} ms but got {ms} ms for \"{v.Partial}\" on {v.Engine}");
            }
        }

        return failures;
    }

    // MARK: - Wake replay

    public sealed record WakeOutcome(
        string Id,
        bool Woke,
        int? WordsAtWake,
        string Command);

    /// <summary>
    /// Streams <paramref name="text"/> word by word through the dormant wake decision.
    /// A direct address wakes on the first partial that triggers it; a deferred ambiguous bare wake
    /// ("a benson") fires only if nothing follows it.
    /// </summary>
    public static WakeOutcome ReplayWake(
        string id,
        string text,
        string wakeWord,
        VoiceLexicon.Resolved lexicon)
    {
        var words = (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return new WakeOutcome(id, false, null, string.Empty);

        for (int count = 1; count <= words.Length; count++)
        {
            var partial = string.Join(' ', words[..count]);
            if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(partial)) continue;

            var decision = VoiceTurnPolicy.ClassifyDormantWake(partial, wakeWord, lexicon);
            bool fires = decision.Kind switch
            {
                DormantWakeKind.Direct => true,
                DormantWakeKind.AmbiguousBare => count == words.Length,
                _ => false
            };
            if (!fires) continue;

            var command = VoiceTurnPolicy.ExtractActiveCommand(
                text ?? string.Empty,
                wakeWord,
                capturedViaWakeWord: true,
                baseline: partial,
                lexicon: lexicon);
            return new WakeOutcome(id, true, count, command);
        }

        return new WakeOutcome(id, false, null, string.Empty);
    }

    // MARK: - Endpoint replay

    public sealed record EndpointOutcome(
        string Id,
        string Kind,
        int? CutAfterWord,
        bool CutPrefixWasInstant,
        bool? RemainderKept,
        int FinalDelayMs);

    public static EndpointOutcome ReplayEndpoint(
        Corpus.Utterance utterance,
        bool usingEarlybird,
        VoiceLexicon.Resolved lexicon,
        double remainderDelaySeconds = 2.5)
    {
        var words = (utterance.Text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var context = new VoiceEndpointPolicy.Context(usingEarlybird);
        int? cutAfter = null;
        bool cutPrefixWasInstant = false;
        bool? remainderKept = null;

        if (words.Length >= 2)
        {
            for (int idx = 0; idx < words.Length - 1; idx++)
            {
                var partial = string.Join(' ', words[..(idx + 1)]);
                int gap = idx < utterance.GapsMs.Count ? utterance.GapsMs[idx] : 0;
                int target = VoiceEndpointPolicy.TargetSilenceMs(partial, context, lexicon);
                if (gap < target) continue;

                cutAfter = idx;
                var remainder = string.Join(' ', words[(idx + 1)..]);
                cutPrefixWasInstant = VoiceEndpointPolicy.IsCompleteInstantCommand(partial, lexicon);
                if (cutPrefixWasInstant)
                {
                    remainderKept = !VoiceTurnPolicy.ShouldDropOpenMicCommand(
                        remainder,
                        filterEnabled: true,
                        answerWindowOpen: false,
                        lexicon: lexicon);
                }
                else
                {
                    remainderKept = OpenMicAddressee.AllowsSteering(
                        remainder,
                        secondsSinceOwnCommand: remainderDelaySeconds,
                        lexicon: lexicon);
                }
                break;
            }
        }

        int finalDelay = VoiceEndpointPolicy.TargetSilenceMs(utterance.Text ?? string.Empty, context, lexicon);
        return new EndpointOutcome(
            utterance.Id,
            utterance.Kind,
            cutAfter,
            cutPrefixWasInstant,
            remainderKept,
            finalDelay);
    }

    // MARK: - Report & Gate

    public sealed record KindStats(
        int Count,
        int EarlyCuts,
        int InstantSplits,
        int LostRemainders,
        int DelayP50Ms,
        int DelayP95Ms)
    {
        public double EarlyCutRate => Count == 0 ? 0.0 : (double)EarlyCuts / Count;
    }

    public sealed record Report(
        double WakeRecall,
        IReadOnlyList<string> MissedWakeIds,
        IReadOnlyList<string> WrongCommandIds,
        IReadOnlyList<string> FalseWakeIds,
        int SideConversationDropped,
        int SideConversationTotal,
        IReadOnlyList<string> CommandsWronglyDropped,
        IReadOnlyDictionary<string, KindStats> EndpointByKind,
        IReadOnlyList<string> CutUtteranceIds,
        IReadOnlyList<string> LostRemainderIds)
    {
        public int FalseWakeCount => FalseWakeIds.Count;

        public string Summary
        {
            get
            {
                var lines = new List<string>
                {
                    string.Format(CultureInfo.InvariantCulture, "wake recall: {0:F0}% ({1} missed)", WakeRecall * 100.0, MissedWakeIds.Count),
                    $"wake command captured wrongly: {WrongCommandIds.Count}",
                    $"false wakes on mentions: {FalseWakeIds.Count}",
                    $"side conversation dropped: {SideConversationDropped}/{SideConversationTotal}",
                    $"open-mic commands wrongly dropped: {CommandsWronglyDropped.Count}"
                };

                foreach (var kind in EndpointByKind.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    var stats = EndpointByKind[kind];
                    lines.Add(
                        $"endpoint [{kind}]: n={stats.Count}, early cuts {stats.EarlyCuts}, " +
                        $"instant splits {stats.InstantSplits}, rest of sentence lost {stats.LostRemainders}, " +
                        $"delay p50 {stats.DelayP50Ms} ms, p95 {stats.DelayP95Ms} ms");
                }
                return string.Join('\n', lines);
            }
        }
    }

    public sealed class Limits
    {
        public double MinWakeRecall { get; set; } = 1.0;
        public int MaxFalseWakes { get; set; } = 0;
        public int MaxWrongCommands { get; set; } = 0;
        public int MinSideConversationDropped { get; set; } = 10;
        public int MaxCommandsWronglyDropped { get; set; } = 0;
        public IReadOnlyList<string> KindsWithNoEarlyCuts { get; set; } = ["complete", "deictic", "instant", "thinkingPause"];
        public int MaxMidPauseEarlyCuts { get; set; } = 1;
        public int MaxMidPauseInstantSplits { get; set; } = 2;
        public int MaxLostRemainders { get; set; } = 0;
        public Dictionary<string, int> MaxDelayP50Ms { get; set; } = new(StringComparer.Ordinal)
        {
            ["complete"] = 460,
            ["instant"] = 300,
            ["deictic"] = 700
        };
    }

    public static int Percentile(IReadOnlyList<int> sorted, double q)
    {
        if (sorted is null || sorted.Count == 0) return 0;
        int idx = Math.Clamp(
            (int)Math.Round((sorted.Count - 1) * q, MidpointRounding.AwayFromZero),
            0,
            sorted.Count - 1);
        return sorted[idx];
    }

    public static Report Run(
        Corpus corpus,
        bool usingEarlybird = true,
        VoiceLexicon.Resolved? lexicon = null)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        var lex = lexicon ?? new VoiceLexicon.Resolved(VoiceLexicon.BuiltIn, ["en-US"]);

        var missed = new List<string>();
        var wrongCommand = new List<string>();
        foreach (var item in corpus.WakePositives)
        {
            var outcome = ReplayWake(item.Id, item.Text, corpus.WakeWord, lex);
            if (!outcome.Woke)
            {
                missed.Add(item.Id);
            }
            else if (item.Command is not null &&
                     !string.Equals(
                         WakeWordMatcher.NormalizeForTimerComparison(outcome.Command),
                         WakeWordMatcher.NormalizeForTimerComparison(item.Command),
                         StringComparison.Ordinal))
            {
                wrongCommand.Add(item.Id);
            }
        }
        int positives = Math.Max(1, corpus.WakePositives.Count);
        double recall = (double)(corpus.WakePositives.Count - missed.Count) / positives;

        var falseWakes = new List<string>();
        foreach (var item in corpus.WakeNegatives)
        {
            if (ReplayWake(item.Id, item.Text, corpus.WakeWord, lex).Woke)
            {
                falseWakes.Add(item.Id);
            }
        }

        int dropped = corpus.SideConversation.Count(s =>
            VoiceTurnPolicy.ShouldDropOpenMicCommand(s, filterEnabled: true, answerWindowOpen: false, lexicon: lex));
        var wronglyDropped = corpus.OpenMicCommands
            .Where(s => VoiceTurnPolicy.ShouldDropOpenMicCommand(s, filterEnabled: true, answerWindowOpen: false, lexicon: lex))
            .ToList();

        var byKind = new Dictionary<string, List<EndpointOutcome>>(StringComparer.Ordinal);
        var cutIds = new List<string>();
        var lostIds = new List<string>();
        foreach (var utterance in corpus.Utterances)
        {
            var outcome = ReplayEndpoint(utterance, usingEarlybird, lex);
            if (!byKind.TryGetValue(outcome.Kind, out var list))
            {
                list = [];
                byKind[outcome.Kind] = list;
            }
            list.Add(outcome);
            if (outcome.CutAfterWord.HasValue) cutIds.Add(outcome.Id);
            if (outcome.RemainderKept == false) lostIds.Add(outcome.Id);
        }

        var stats = new Dictionary<string, KindStats>(StringComparer.Ordinal);
        foreach (var (kind, outcomes) in byKind)
        {
            var delays = outcomes.Select(o => o.FinalDelayMs).OrderBy(d => d).ToList();
            stats[kind] = new KindStats(
                Count: outcomes.Count,
                EarlyCuts: outcomes.Count(o => o.CutAfterWord.HasValue && !o.CutPrefixWasInstant),
                InstantSplits: outcomes.Count(o => o.CutAfterWord.HasValue && o.CutPrefixWasInstant),
                LostRemainders: outcomes.Count(o => o.RemainderKept == false),
                DelayP50Ms: Percentile(delays, 0.5),
                DelayP95Ms: Percentile(delays, 0.95));
        }

        return new Report(
            WakeRecall: recall,
            MissedWakeIds: missed,
            WrongCommandIds: wrongCommand,
            FalseWakeIds: falseWakes,
            SideConversationDropped: dropped,
            SideConversationTotal: corpus.SideConversation.Count,
            CommandsWronglyDropped: wronglyDropped,
            EndpointByKind: stats,
            CutUtteranceIds: cutIds,
            LostRemainderIds: lostIds);
    }

    public static IReadOnlyList<string> Violations(Report report, Limits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var lim = limits ?? new Limits();
        var problems = new List<string>();

        if (report.WakeRecall < lim.MinWakeRecall)
        {
            problems.Add($"wake recall fell to {(int)(report.WakeRecall * 100)}% (missed [{string.Join(", ", report.MissedWakeIds)}])");
        }
        if (report.FalseWakeIds.Count > lim.MaxFalseWakes)
        {
            problems.Add($"false wakes on mentions: [{string.Join(", ", report.FalseWakeIds)}]");
        }
        if (report.WrongCommandIds.Count > lim.MaxWrongCommands)
        {
            problems.Add($"command after the wake word captured wrongly: [{string.Join(", ", report.WrongCommandIds)}]");
        }
        if (report.SideConversationDropped < lim.MinSideConversationDropped)
        {
            problems.Add($"side conversation dropped only {report.SideConversationDropped}/{report.SideConversationTotal}");
        }
        if (report.CommandsWronglyDropped.Count > lim.MaxCommandsWronglyDropped)
        {
            problems.Add($"open-mic commands dropped as chatter: [{string.Join(", ", report.CommandsWronglyDropped)}]");
        }
        foreach (var kind in lim.KindsWithNoEarlyCuts)
        {
            if (report.EndpointByKind.TryGetValue(kind, out var s) && s.EarlyCuts + s.InstantSplits > 0)
            {
                problems.Add($"{kind} utterances cut early: {s.EarlyCuts + s.InstantSplits}");
            }
        }
        if (report.EndpointByKind.TryGetValue("midPause", out var mid))
        {
            if (mid.EarlyCuts > lim.MaxMidPauseEarlyCuts)
            {
                problems.Add($"natural mid-sentence pauses cut early: {mid.EarlyCuts} (limit {lim.MaxMidPauseEarlyCuts})");
            }
            if (mid.InstantSplits > lim.MaxMidPauseInstantSplits)
            {
                problems.Add($"instant commands split from the rest of the sentence: {mid.InstantSplits} (limit {lim.MaxMidPauseInstantSplits})");
            }
        }
        if (report.LostRemainderIds.Count > lim.MaxLostRemainders)
        {
            problems.Add($"rest of the sentence thrown away after a cut: [{string.Join(", ", report.LostRemainderIds)}]");
        }
        foreach (var (kind, limit) in lim.MaxDelayP50Ms.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (report.EndpointByKind.TryGetValue(kind, out var s) && s.DelayP50Ms > limit)
            {
                problems.Add($"{kind} endpoint delay p50 rose to {s.DelayP50Ms} ms (limit {limit} ms)");
            }
        }
        return problems;
    }

    // MARK: - Timed partials & audio helpers

    public readonly record struct TimedPartial(double Time, string Text);

    public static double? WakeTime(
        IReadOnlyList<TimedPartial> partials,
        string wakeWord,
        VoiceLexicon.Resolved lexicon) =>
        WakeTrigger(partials, wakeWord, lexicon)?.Time;

    public static TimedPartial? WakeTrigger(
        IReadOnlyList<TimedPartial> partials,
        string wakeWord,
        VoiceLexicon.Resolved lexicon)
    {
        if (partials is null || partials.Count == 0) return null;
        double bareDelay = Math.Max(100, lexicon.Wake.AmbiguousBareWakeDelayMs) / 1000.0;
        (string Text, double Since)? pendingBare = null;

        for (int i = 0; i < partials.Count; i++)
        {
            var partial = partials[i];
            if (string.IsNullOrEmpty(partial.Text) || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(partial.Text))
            {
                pendingBare = null;
                continue;
            }

            var decision = VoiceTurnPolicy.ClassifyDormantWake(partial.Text, wakeWord, lexicon);
            switch (decision.Kind)
            {
                case DormantWakeKind.Direct:
                    return partial;
                case DormantWakeKind.AmbiguousBare:
                    if (pendingBare is { } pending && string.Equals(pending.Text, partial.Text, StringComparison.Ordinal))
                    {
                        if (partial.Time - pending.Since >= bareDelay) return partial;
                    }
                    else
                    {
                        pendingBare = (partial.Text, partial.Time);
                    }
                    break;
                default:
                    pendingBare = null;
                    break;
            }
        }
        return null;
    }

    /// <summary>
    /// End of speech in seconds: the end of the last 20 ms frame whose RMS level is above the floor.
    /// </summary>
    public static double SpeechEndSeconds(ReadOnlySpan<float> samples, int sampleRate = 16_000)
    {
        int frame = Math.Max(1, sampleRate / 50);
        if (samples.Length < frame) return 0.0;

        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak) peak = abs;
        }
        float floor = MathF.Max(0.004f, peak * 0.04f);

        int lastActiveEnd = 0;
        int start = 0;
        while (start + frame <= samples.Length)
        {
            float sum = 0f;
            for (int idx = start; idx < start + frame; idx++)
            {
                float v = samples[idx];
                sum += v * v;
            }
            if (MathF.Sqrt(sum / frame) > floor)
            {
                lastActiveEnd = start + frame;
            }
            start += frame;
        }
        return (double)lastActiveEnd / sampleRate;
    }

    /// <summary>
    /// Validates synthesized speech samples and treats silent or near-silent audio as "no speech"
    /// (returning <c>null</c>) so headless machines returning silent WAV files never register as results.
    /// </summary>
    public static float[]? ValidateSynthesizedSpeech(ReadOnlySpan<float> samples)
    {
        if (samples.Length < MinSynthesizedSpeechSamples) return null;
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (float.IsFinite(abs) && abs > peak) peak = abs;
        }
        return peak >= MinSynthesizedPeakAmplitude ? samples.ToArray() : null;
    }

    /// <summary>
    /// Converts 16-bit PCM to normalized Float32 and rejects silent/too-short audio as "no speech".
    /// </summary>
    public static float[]? ValidateSynthesizedSpeech(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.Length < MinSynthesizedSpeechSamples) return null;
        var floats = new float[pcm16k.Length];
        float peak = 0f;
        const float inv = 1.0f / 32_768.0f;
        for (int i = 0; i < pcm16k.Length; i++)
        {
            float v = pcm16k[i] * inv;
            floats[i] = v;
            float abs = MathF.Abs(v);
            if (abs > peak) peak = abs;
        }
        return peak >= MinSynthesizedPeakAmplitude ? floats : null;
    }

    /// <summary>
    /// Extracts 16-bit mono PCM samples from a canonical WAV buffer, tolerating extra chunks and
    /// streamed placeholder <c>data</c> sizes (<c>0</c> or <c>0xFFFFFFFF</c>).
    /// </summary>
    public static short[]? Pcm16SamplesFromWav(ReadOnlySpan<byte> data)
    {
        if (data.Length <= 44) return null;
        if (data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F') return null;
        if (data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E') return null;

        int offset = 12;
        while (offset + 8 <= data.Length)
        {
            bool isDataChunk =
                data[offset] == (byte)'d' &&
                data[offset + 1] == (byte)'a' &&
                data[offset + 2] == (byte)'t' &&
                data[offset + 3] == (byte)'a';
            uint declared = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            int bodyStart = offset + 8;

            if (isDataChunk)
            {
                int available = data.Length - bodyStart;
                int length = (declared > 0 && declared <= (uint)available) ? (int)declared : available;
                int sampleCount = length / 2;
                if (sampleCount <= 0) return null;
                var samples = new short[sampleCount];
                for (int i = 0; i < sampleCount; i++)
                {
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(bodyStart + i * 2, 2));
                }
                return samples;
            }

            long nextOffset = bodyStart + (long)declared + (declared & 1u);
            if (nextOffset <= offset || nextOffset > data.Length) break;
            offset = (int)nextOffset;
        }
        return null;
    }

    /// <summary>
    /// Streams 16 kHz Float32 samples through an <see cref="EarlybirdModel"/> in 80 ms steps,
    /// mirroring the live microphone path.
    /// </summary>
    public static IReadOnlyList<TimedPartial> StreamPartials(
        EarlybirdModel model,
        ReadOnlySpan<float> samples,
        string? dormantWakeBias)
    {
        ArgumentNullException.ThrowIfNull(model);
        var stream = model.MakeStream(guessWords: 2);
        stream.SetDormantWakeBias(dormantWakeBias);
        var partials = new List<TimedPartial>();
        const int step = EarlybirdModel.StepSamples;
        int offset = 0;
        while (offset < samples.Length)
        {
            int len = Math.Min(step, samples.Length - offset);
            foreach (var update in stream.Feed(samples.Slice(offset, len)))
            {
                partials.Add(new TimedPartial(update.Time, update.Text));
            }
            offset += len;
        }
        var final = stream.Finish();
        partials.Add(new TimedPartial(final.Time, final.Text));
        return partials;
    }

    // MARK: - Command line (`Benson --voice-regression`)

    public static int RunCommandLine(IReadOnlyList<string> arguments, TextWriter? output = null)
    {
        var writer = output ?? Console.Out;
        string? ValueAfter(string flag)
        {
            for (int i = 0; i < arguments.Count - 1; i++)
            {
                if (string.Equals(arguments[i], flag, StringComparison.Ordinal))
                    return arguments[i + 1];
            }
            return null;
        }

        var corpusCandidates = new List<string>();
        if (ValueAfter("--corpus") is { Length: > 0 } explicitCorpus)
        {
            corpusCandidates.Add(explicitCorpus);
        }
        foreach (var dir in VoiceLexicon.SharedResourceDirectories())
        {
            corpusCandidates.Add(Path.Combine(dir, CorpusFileName));
        }

        Corpus? corpus = null;
        foreach (var path in corpusCandidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                corpus = DecodeCorpus(File.ReadAllBytes(path));
                break;
            }
            catch
            {
                // Try next candidate.
            }
        }

        if (corpus is null)
        {
            writer.WriteLine($"voice regression: could not find {CorpusFileName}. Pass --corpus <file>.");
            return 2;
        }

        var report = Run(corpus);
        writer.WriteLine("Voice regression, transcript layer");
        writer.WriteLine(report.Summary);
        var problems = Violations(report);
        foreach (var problem in problems)
        {
            writer.WriteLine($"REGRESSION: {problem}");
        }

        return problems.Count == 0 ? 0 : 1;
    }
}
