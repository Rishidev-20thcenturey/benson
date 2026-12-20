namespace Benson.Core.Audio;

/// <summary>
/// Pure cross-platform speech-to-text audio conditioning helpers shared by Parakeet TDT,
/// cloud STT (OpenAI / Groq), Silero VAD, and unit tests.
/// </summary>
public static class SttAudioHelpers
{
    public const int HistogramBins = 1024;
    public const float SoftClipKnee = 0.85f;
    public const float DefaultTargetRms = 0.12f;
    public const float DefaultMaxGain = 12.0f;
    public const float DefaultTargetCeiling = 0.88f;

    /// <summary>
    /// Tuned Silero VAD speech entry threshold (lowered from 0.40 to 0.32 so soft/quiet speech
    /// and trailing syllables are not clipped).
    /// </summary>
    public const float SileroDefaultThreshold = 0.32f;

    /// <summary>
    /// Hysteresis offset below <see cref="SileroDefaultThreshold"/> matching macOS Silero VAD
    /// (lowered from 0.17 to 0.15; exit threshold = 0.25).
    /// </summary>
    public const float SileroNegativeThresholdOffset = 0.15f;

    /// <summary>
    /// Effective Silero VAD speech exit threshold (<c>0.40 - 0.15 = 0.25</c>).
    /// Note: <c>sherpa-onnx</c> derives exit hysteresis internally from <c>Threshold</c>
    /// and does not expose separate negative/split threshold fields on <c>SileroVadModelConfig</c>.
    /// </summary>
    public const float SileroExitThreshold = SileroDefaultThreshold - SileroNegativeThresholdOffset;

    /// <summary>
    /// Split silence threshold matching macOS Silero VAD (lowered from 0.35 to 0.25).
    /// </summary>
    public const float SileroSplitSilenceThreshold = 0.25f;

    /// <summary>
    /// Gently normalizes quiet speech chunks before Silero VAD so soft/mumbled trailing consonants
    /// stay above the exit threshold without amplifying dead silence.
    /// Returns the original array instance when no boost is required.
    /// </summary>
    public static float[] NormalizeChunkForVad(float[] chunk)
    {
        if (chunk is null || chunk.Length == 0)
            return chunk ?? [];

        double sumSq = 0.0;
        float maxAbs = 0.0f;
        for (int i = 0; i < chunk.Length; i++)
        {
            float v = chunk[i];
            float a = MathF.Abs(v);
            if (a > maxAbs) maxAbs = a;
            sumSq += (double)v * v;
        }

        float rms = MathF.Sqrt((float)(sumSq / chunk.Length));
        if (rms <= 0.002f || rms >= 0.08f || maxAbs <= 0.002f)
            return chunk;

        float gain = MathF.Max(1.0f, MathF.Min(6.0f, MathF.Min(0.08f / rms, 0.90f / maxAbs)));
        if (gain <= 1.05f)
            return chunk;

        var output = new float[chunk.Length];
        for (int i = 0; i < chunk.Length; i++)
            output[i] = Math.Clamp(chunk[i] * gain, -1.0f, 1.0f);
        return output;
    }

    /// <summary>
    /// Smooth <c>tanh</c> soft-clipper above <see cref="SoftClipKnee"/> (0.85) so transient clicks/pops
    /// never hard-clip when AGC boosts quiet speech.
    /// </summary>
    public static float SoftClip(float x)
    {
        float a = MathF.Abs(x);
        if (a <= SoftClipKnee)
            return x;
        const float headroom = 1.0f - SoftClipKnee;
        return MathF.CopySign(SoftClipKnee + headroom * MathF.Tanh((a - SoftClipKnee) / headroom), x);
    }

    /// <summary>
    /// Computes AGC gain from the ~99.5th-percentile active magnitude instead of raw peak,
    /// so a single keyboard click or lip-smack never disables gain for a quiet utterance.
    /// </summary>
    public static float ComputeRobustGain(
        float activeRms,
        ReadOnlySpan<int> histogram,
        int activeCount,
        float targetRms = DefaultTargetRms,
        float maxGain = DefaultMaxGain,
        float targetCeiling = DefaultTargetCeiling)
    {
        if (activeCount <= 0 || activeRms <= 0.0012f || histogram.IsEmpty)
            return 1.0f;

        int bins = histogram.Length;
        int targetRank = Math.Max(1, (int)Math.Ceiling(activeCount * 0.995));
        int cumulative = 0;
        float p995 = 1.0f;
        for (int b = 0; b < bins; b++)
        {
            cumulative += histogram[b];
            if (cumulative >= targetRank)
            {
                p995 = (b + 1) / (float)bins;
                break;
            }
        }

        double robustSqSum = 0.0;
        int robustCount = 0;
        for (int b = 0; b < bins; b++)
        {
            int c = histogram[b];
            if (c <= 0) continue;
            float mag = MathF.Min(p995, (b + 0.5f) / bins);
            robustSqSum += (double)(mag * mag) * c;
            robustCount += c;
        }

        float effectiveRms = robustCount > 0
            ? MathF.Sqrt((float)(robustSqSum / robustCount))
            : activeRms;
        if (effectiveRms <= 0.0012f || effectiveRms >= targetRms)
            return 1.0f;

        float desiredGain = targetRms / effectiveRms;
        float ceilingGain = targetCeiling / MathF.Max(0.0015f, p995);
        return MathF.Max(1.0f, MathF.Min(maxGain, MathF.Min(desiredGain, ceilingGain)));
    }

    /// <summary>
    /// Percentile-based AGC with soft clipping for 16 kHz mono Int16 PCM clips
    /// (targets ~-18 dBFS active RMS, max +21.6 dB boost, ignores single-sample clicks/pops,
    /// never amplifies dead silence).
    /// </summary>
    public static short[] NormalizePcm16k(short[] samples)
    {
        if (samples is null || samples.Length == 0)
            return [];

        const float scale = 1.0f / 32768.0f;
        Span<int> histogram = stackalloc int[HistogramBins];
        double activeSqSum = 0.0;
        int activeCount = 0;
        float maxAbs = 0.0f;

        for (int i = 0; i < samples.Length; i++)
        {
            float v = Math.Clamp(samples[i] * scale, -1.0f, 1.0f);
            float a = MathF.Abs(v);
            if (a > maxAbs) maxAbs = a;
            if (a > 0.0015f)
            {
                activeSqSum += (double)v * v;
                activeCount++;
                int b = Math.Min(HistogramBins - 1, (int)(a * HistogramBins));
                histogram[b]++;
            }
        }

        if (activeCount == 0 || maxAbs <= 0.0015f)
            return samples;

        float activeRms = MathF.Sqrt((float)(activeSqSum / activeCount));
        float gain = ComputeRobustGain(activeRms, histogram, activeCount);
        if (gain <= 1.02f)
            return samples;

        var boosted = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            float shaped = SoftClip(samples[i] * scale * gain);
            float clamped = Math.Clamp(MathF.Round(shaped * 32768.0f, MidpointRounding.AwayFromZero), -32768.0f, 32767.0f);
            boosted[i] = (short)clamped;
        }
        return boosted;
    }

    /// <summary>
    /// Converts 16 kHz mono Int16 PCM into normalized <c>[-1, 1]</c> float samples ready for Parakeet TDT:
    /// applies 1024-bin 99.5th-percentile AGC with <see cref="SoftClip"/>, keeps the newest samples within
    /// <paramref name="maxSampleCount"/> (leaving room for <paramref name="trailingSilenceSamples"/>),
    /// and zero-pads short clips up to <paramref name="minSampleCount"/>.
    /// </summary>
    public static float[] PrepareParakeetAudio(
        short[] samples,
        int minSampleCount = 18_400,
        int trailingSilenceSamples = 1_600,
        int maxSampleCount = 240_000)
    {
        if (samples is null || samples.Length == 0)
            return [];

        int trailing = Math.Max(0, trailingSilenceSamples);
        int maxCap = Math.Max(1, maxSampleCount);
        int usableMax = Math.Max(1, maxCap - trailing);
        int start = samples.Length > usableMax ? samples.Length - usableMax : 0;
        int count = samples.Length - start;
        int targetCount = Math.Min(maxCap, Math.Max(Math.Max(1, minSampleCount), count + trailing));

        var output = new float[targetCount];
        const float scale = 1.0f / 32768.0f;
        Span<int> histogram = stackalloc int[HistogramBins];
        double activeSqSum = 0.0;
        int activeCount = 0;
        float maxAbs = 0.0f;

        for (int i = 0; i < count; i++)
        {
            float v = Math.Clamp(samples[start + i] * scale, -1.0f, 1.0f);
            output[i] = v;
            float a = MathF.Abs(v);
            if (a > maxAbs) maxAbs = a;
            if (a > 0.0015f)
            {
                activeSqSum += (double)v * v;
                activeCount++;
                int b = Math.Min(HistogramBins - 1, (int)(a * HistogramBins));
                histogram[b]++;
            }
        }

        if (maxAbs > 0.0015f && activeCount > 0)
        {
            float activeRms = MathF.Sqrt((float)(activeSqSum / activeCount));
            float gain = ComputeRobustGain(activeRms, histogram, activeCount);
            if (gain > 1.02f)
            {
                for (int i = 0; i < count; i++)
                    output[i] = SoftClip(output[i] * gain);
            }
        }

        return output;
    }
}
