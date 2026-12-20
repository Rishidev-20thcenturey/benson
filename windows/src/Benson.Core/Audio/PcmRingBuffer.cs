using System.Numerics;
using Benson.Core.Models;

namespace Benson.Core.Audio;

/// <summary>
/// Shared scalar PCM helpers accompanying <see cref="PowerOfTwoPcmRingBuffer"/>,
/// <see cref="HighPassFilter85Hz"/>, and <see cref="RmsHysteresisVad"/>.
/// </summary>
public static class PcmRingBuffer
{
    /// <summary>
    /// Computes the root-mean-square amplitude of normalized float PCM samples.
    /// Returns <c>0f</c> for an empty span.
    /// </summary>
    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return 0f;
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            sumSq += v * v;
        }
        return MathF.Sqrt((float)(sumSq / samples.Length));
    }
}

/// <summary>
/// Power-of-two 16 kHz mono Int16 circular ring buffer (default 262,144 samples = ~16.384 s, 512 KB)
/// using bitmask wrap and contiguous span copies, protected by a lock for audio-tap safety.
/// </summary>
public sealed class PowerOfTwoPcmRingBuffer
{
    public const int DefaultCapacity = 262_144;

    private readonly object _lock = new();
    private readonly short[] _storage;
    private readonly int _mask;
    private long _totalWritten;
    private long _lastCommittedCursor;

    public int Capacity { get; }

    public long WriteCursor
    {
        get
        {
            lock (_lock) return _totalWritten;
        }
    }

    public long LastCommittedCursor
    {
        get
        {
            lock (_lock) return _lastCommittedCursor;
        }
    }

    /// <summary>
    /// Stamps the current write cursor after a command finishes or cancels so the next
    /// command's pre-roll never reaches back into prior-command audio.
    /// </summary>
    public long MarkCommandCommitted()
    {
        lock (_lock)
        {
            _lastCommittedCursor = Math.Max(_lastCommittedCursor, _totalWritten);
            return _lastCommittedCursor;
        }
    }

    /// <summary>
    /// Anchors a fresh push-to-talk or manual trigger near the current cursor, keeping a brief
    /// margin (default 0.20 s) so words started just before pressing the key are not clipped.
    /// </summary>
    public long MarkFreshManualStart(double marginSeconds = 0.20, long muteEndCursor = 0, int sampleRate = 16_000)
    {
        lock (_lock)
        {
            int sr = Math.Max(1, sampleRate);
            long margin = (long)(Math.Max(0.0, marginSeconds) * sr);
            long anchor = Math.Max(muteEndCursor, Math.Max(0L, _totalWritten - margin));
            _lastCommittedCursor = Math.Max(_lastCommittedCursor, anchor);
            return _lastCommittedCursor;
        }
    }

    /// <summary>
    /// Computes the clamped start cursor for a newly activated command capture, preferring a recent
    /// acoustic speech onset (&lt;= 10 s) when earlier than the pre-roll window while strictly clamping
    /// to <c>max(muteEndCursor, LastCommittedCursor)</c> so prior commands cannot bleed in.
    /// </summary>
    public long ComputeCommandStartCursor(double preRollSeconds, long lastSpeechOnsetCursor, long muteEndCursor = 0, int sampleRate = 16_000)
    {
        lock (_lock)
        {
            int sr = Math.Max(1, sampleRate);
            long totalWritten = _totalWritten;
            long floorCursor = Math.Max(muteEndCursor, _lastCommittedCursor);
            long preSamples = (long)(Math.Max(1.2, preRollSeconds) * sr);
            long fallbackStart = Math.Max(0L, totalWritten - preSamples);
            long candidate = (lastSpeechOnsetCursor > floorCursor && (totalWritten - lastSpeechOnsetCursor) <= (long)sr * 10L)
                ? Math.Min(fallbackStart, lastSpeechOnsetCursor)
                : fallbackStart;
            return Math.Max(floorCursor, candidate);
        }
    }

    public PowerOfTwoPcmRingBuffer(int capacity = DefaultCapacity)
    {
        int cap = Math.Max(16, capacity);
        if ((cap & (cap - 1)) != 0)
        {
            cap = (int)BitOperations.RoundUpToPowerOf2((uint)cap);
        }
        Capacity = cap;
        _mask = cap - 1;
        _storage = new short[cap];
    }

    public void Append(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;

        lock (_lock)
        {
            ReadOnlySpan<short> effective;
            if (samples.Length >= Capacity)
            {
                int skip = samples.Length - Capacity;
                effective = samples.Slice(skip, Capacity);
                _totalWritten += skip;
            }
            else
            {
                effective = samples;
            }

            int startIdx = (int)(_totalWritten & _mask);
            int firstPart = Math.Min(effective.Length, Capacity - startIdx);
            int secondPart = effective.Length - firstPart;

            effective.Slice(0, firstPart).CopyTo(_storage.AsSpan(startIdx, firstPart));
            if (secondPart > 0)
            {
                effective.Slice(firstPart, secondPart).CopyTo(_storage.AsSpan(0, secondPart));
            }
            _totalWritten += effective.Length;
        }
    }

    /// <summary>
    /// Returns samples written since <paramref name="cursor"/>, clamped to currently retained history
    /// and capped to the newest <paramref name="maxSamples"/> samples (default 240,000 = 15 s at 16 kHz).
    /// </summary>
    public short[] SnapshotSince(long cursor, int maxSamples = 240_000)
    {
        if (maxSamples <= 0) return [];
        lock (_lock)
        {
            long end = _totalWritten;
            long earliestAvailable = Math.Max(0L, end - Capacity);
            long start = Math.Max(earliestAvailable, cursor);
            long countLong = end - start;
            if (countLong <= 0) return [];
            if (countLong > maxSamples)
            {
                start = end - maxSamples;
                countLong = maxSamples;
            }
            return CopySliceLocked(start, (int)countLong);
        }
    }

    /// <summary>
    /// Reads samples in <c>[rawStart, rawEnd)</c>, clamped to retained history, <paramref name="earliestBound"/>,
    /// and <see cref="WriteCursor"/>.
    /// </summary>
    public short[] ReadRange(long rawStart, long rawEnd, long earliestBound = 0)
    {
        lock (_lock)
        {
            long end = Math.Min(rawEnd, _totalWritten);
            long earliestAvailable = Math.Max(earliestBound, Math.Max(0L, end - Capacity));
            long start = Math.Max(earliestAvailable, rawStart);
            int count = (int)Math.Max(0L, end - start);
            if (count <= 0) return [];
            return CopySliceLocked(start, count);
        }
    }

    public short[] SnapshotLast(int count)
    {
        if (count <= 0) return [];
        lock (_lock)
        {
            int n = (int)Math.Min(Math.Min(count, Capacity), _totalWritten);
            if (n <= 0) return [];
            return CopySliceLocked(_totalWritten - n, n);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_storage);
            _totalWritten = 0;
            _lastCommittedCursor = 0;
        }
    }

    private short[] CopySliceLocked(long start, int count)
    {
        var output = new short[count];
        int startIdx = (int)(start & _mask);
        int firstPart = Math.Min(count, Capacity - startIdx);
        int secondPart = count - firstPart;

        _storage.AsSpan(startIdx, firstPart).CopyTo(output.AsSpan(0, firstPart));
        if (secondPart > 0)
        {
            _storage.AsSpan(0, secondPart).CopyTo(output.AsSpan(firstPart, secondPart));
        }
        return output;
    }
}

/// <summary>
/// Single-pole causal 85 Hz high-pass filter (0-sample latency at 16 kHz) stripping DC offset,
/// 50/60 Hz AC hum, and fan rumble.
/// </summary>
public sealed class HighPassFilter85Hz
{
    public const float HpAlpha = 0.9677f;

    private float _prevIn;
    private float _prevOut;

    public void ProcessInPlace(Span<float> samples)
    {
        float prevIn = _prevIn;
        float prevOut = _prevOut;
        for (int i = 0; i < samples.Length; i++)
        {
            float rawF = samples[i];
            float hp = HpAlpha * (prevOut + rawF - prevIn);
            prevIn = rawF;
            prevOut = hp;
            samples[i] = hp;
        }
        _prevIn = prevIn;
        _prevOut = prevOut;
    }

    public void Reset()
    {
        _prevIn = 0f;
        _prevOut = 0f;
    }
}

/// <summary>
/// Dual-threshold hysteresis RMS acoustic VAD with optional fresh Silero neural VAD fusion
/// and a strictly capped ambient noise floor (<see cref="MaxAmbientFloorRms"/> = 0.016f).
/// </summary>
public sealed class RmsHysteresisVad
{
    public const float MaxAmbientFloorRms = 0.016f;
    public const float InitialAmbientFloorRms = 0.0012f;

    private bool _hasSpeech;

    public float AmbientFloor { get; private set; } = InitialAmbientFloorRms;
    public bool IsSpeechActive { get; private set; }
    public bool IsFrameSpeech { get; private set; }
    public bool HasSpeech => _hasSpeech;
    public double LastSpeechAtSeconds { get; private set; }
    public double LastSilentGapSeconds { get; private set; } = 10.0;

    public static (float Onset, float Hold) VadThresholds(float ambientFloorRms)
    {
        float clamped = Math.Clamp(ambientFloorRms, 0.0006f, MaxAmbientFloorRms);
        float onset = Math.Clamp(clamped * 2.1f, 0.0028f, 0.034f);
        float hold = Math.Clamp(clamped * 1.35f, 0.0015f, 0.022f);
        return (onset, hold);
    }

    public static float UpdatedAmbientFloorRms(float current, float sampleRms, bool speechActive)
    {
        float clampedCurrent = Math.Clamp(current, 0.0006f, MaxAmbientFloorRms);
        var (onset, _) = VadThresholds(clampedCurrent);
        if (sampleRms < onset * 0.85f)
        {
            float alpha = sampleRms < clampedCurrent ? 0.14f : 0.008f;
            return Math.Clamp(clampedCurrent * (1.0f - alpha) + sampleRms * alpha, 0.0006f, MaxAmbientFloorRms);
        }
        if (!speechActive && sampleRms <= MaxAmbientFloorRms * 2.0f)
        {
            const float alpha = 0.004f;
            float target = Math.Min(sampleRms, MaxAmbientFloorRms);
            return Math.Clamp(clampedCurrent * (1.0f - alpha) + target * alpha, 0.0006f, MaxAmbientFloorRms);
        }
        return clampedCurrent;
    }

    public (bool IsActive, bool SpeechOnset, double SilenceDurationMs) Update(float rms, VadSnapshot? silero, double nowSeconds)
    {
        var (onset, hold) = VadThresholds(AmbientFloor);
        bool rmsSpeech = IsSpeechActive ? rms > hold : rms > onset;
        bool sileroFresh = silero is { IsReady: true, UpdatedAtSeconds: > 0 } && (nowSeconds - silero.UpdatedAtSeconds) < 0.75;

        bool isSpeech;
        if (sileroFresh)
        {
            if (IsSpeechActive)
            {
                isSpeech = silero!.IsVoiceActive || (rms > onset * 1.4f && silero.Probability >= 0.15f);
            }
            else
            {
                isSpeech = silero!.IsVoiceActive || (rms > onset * 1.6f && silero.Probability >= 0.15f);
            }
        }
        else
        {
            isSpeech = rmsSpeech;
        }

        IsFrameSpeech = isSpeech;

        if (isSpeech)
        {
            double silentGap = _hasSpeech ? Math.Max(0.0, nowSeconds - LastSpeechAtSeconds) : 10.0;
            bool speechOnset = !IsSpeechActive || silentGap >= 0.85;
            LastSilentGapSeconds = silentGap;
            IsSpeechActive = true;
            _hasSpeech = true;
            LastSpeechAtSeconds = nowSeconds;
            return (true, speechOnset, 0.0);
        }

        AmbientFloor = UpdatedAmbientFloorRms(AmbientFloor, rms, IsSpeechActive);

        if (IsSpeechActive)
        {
            double silentFor = Math.Max(0.0, nowSeconds - LastSpeechAtSeconds);
            if (silentFor > 3.0)
            {
                IsSpeechActive = false;
                return (false, false, silentFor * 1000.0);
            }
            return (true, false, silentFor * 1000.0);
        }

        double idleSilenceMs = _hasSpeech ? Math.Max(0.0, (nowSeconds - LastSpeechAtSeconds) * 1000.0) : 0.0;
        return (false, false, idleSilenceMs);
    }

    public void Reset()
    {
        IsSpeechActive = false;
        IsFrameSpeech = false;
        _hasSpeech = false;
        LastSpeechAtSeconds = 0.0;
        LastSilentGapSeconds = 10.0;
    }

    public void ResetAll()
    {
        Reset();
        AmbientFloor = InitialAmbientFloorRms;
    }
}
