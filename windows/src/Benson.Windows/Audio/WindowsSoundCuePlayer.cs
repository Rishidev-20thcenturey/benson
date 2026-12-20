using System.Buffers.Binary;
using System.IO;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.State;
using NAudio.Wave;
using ThreadingTimer = System.Threading.Timer;

namespace Benson.Windows.Audio;

/// <summary>
/// Full earcon catalog matching macOS <c>SoundCuePlayer.Cue</c>, including error, sleep,
/// session-closed, noted, and tick cues in addition to the core <see cref="SoundCue"/> set.
/// </summary>
public enum ExtendedSoundCue
{
    Wake,
    Done,
    Confirm,
    Abort,
    Noted,
    Sleep,
    Tick,
    /// <summary>Something failed and Benson stopped (bad key, provider error, mic unavailable).</summary>
    Error,
    /// <summary>The open-mic window closed on its own; the wake word is needed again.</summary>
    SessionClosed
}

/// <summary>
/// Procedural zero-asset warm-glass earcon player powered by harmonic synthesis and
/// <see cref="WaveOutEvent"/>, automatically releasing the audio device after 1.5 s of idle time.
/// </summary>
public sealed class WindowsSoundCuePlayer : ISoundCuePlayer
{
    private const int IdleDisposeDelayMs = 1500;
    private const double MasterGain = 0.24;

    private readonly AppState _appState;
    private readonly object _lock = new();
    private readonly Dictionary<ExtendedSoundCue, byte[]> _wavCache = [];
    private WaveOutEvent? _output;
    private WaveFileReader? _reader;
    private MemoryStream? _stream;
    private ThreadingTimer? _idleTimer;
    private int _generation;
    private bool _disposed;

    public WindowsSoundCuePlayer(AppState appState)
    {
        _appState = appState ?? throw new ArgumentNullException(nameof(appState));
    }

    public void Play(SoundCue cue) => Play(MapCue(cue));

    public void PlayError() => Play(ExtendedSoundCue.Error);
    public void PlaySessionClosed() => Play(ExtendedSoundCue.SessionClosed);
    public void PlaySleep() => Play(ExtendedSoundCue.Sleep);
    public void PlayNoted() => Play(ExtendedSoundCue.Noted);
    public void PlayTick() => Play(ExtendedSoundCue.Tick);

    public void Play(ExtendedSoundCue cue)
    {
        if (!_appState.EnableChimes) return;

        byte[] wav;
        WaveOutEvent? oldOut;
        WaveFileReader? oldReader;
        MemoryStream? oldStream;
        int gen;

        lock (_lock)
        {
            if (_disposed) return;
            if (!_wavCache.TryGetValue(cue, out wav!))
            {
                wav = BuildWarmGlassWav(cue);
                _wavCache[cue] = wav;
            }

            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            (oldOut, oldReader, oldStream) = DetachPlayerLocked();
            gen = ++_generation;
        }

        DisposeResources(oldOut, oldReader, oldStream);

        MemoryStream? ms = null;
        WaveFileReader? reader = null;
        WaveOutEvent? output = null;
        try
        {
            ms = new MemoryStream(wav, writable: false);
            reader = new WaveFileReader(ms);
            output = new WaveOutEvent { DesiredLatency = 60, NumberOfBuffers = 2 };
            output.Init(reader);

            int durationMs = Math.Clamp((int)reader.TotalTime.TotalMilliseconds, 40, 2000);
            int capturedGen = gen;
            lock (_lock)
            {
                if (_disposed || _generation != capturedGen)
                {
                    DisposeResources(output, reader, ms);
                    return;
                }
                _stream = ms;
                _reader = reader;
                _output = output;
                output.Play();

                _idleTimer ??= new ThreadingTimer(OnIdleTimer, null, Timeout.Infinite, Timeout.Infinite);
                _idleTimer.Change(durationMs + IdleDisposeDelayMs, Timeout.Infinite);
            }
        }
        catch
        {
            DisposeResources(output, reader, ms);
        }
    }

    private static ExtendedSoundCue MapCue(SoundCue cue) => cue switch
    {
        SoundCue.Wake => ExtendedSoundCue.Wake,
        SoundCue.Done => ExtendedSoundCue.Done,
        SoundCue.Confirm => ExtendedSoundCue.Confirm,
        SoundCue.Abort => ExtendedSoundCue.Abort,
        _ => Enum.TryParse<ExtendedSoundCue>(cue.ToString(), ignoreCase: true, out var ext)
            ? ext
            : ExtendedSoundCue.Wake
    };

    /// <summary>
    /// Synthesizes warm-glass harmonic earcons (fundamental + soft 2nd/3rd harmonics with
    /// overlapping exponential tails), matching macOS <c>SoundCuePlayer</c>.
    /// </summary>
    public static byte[] BuildWarmGlassWav(ExtendedSoundCue cue)
    {
        (double[] freqs, double noteStep, double ringDuration, double peakGain) = cue switch
        {
            ExtendedSoundCue.Wake => (new[] { 587.33, 880.0 }, 0.055, 0.19, 0.78),
            ExtendedSoundCue.Done => (new[] { 659.25, 987.77 }, 0.048, 0.17, 0.76),
            ExtendedSoundCue.Confirm => (new[] { 523.25, 659.25, 783.99 }, 0.050, 0.20, 0.78),
            ExtendedSoundCue.Abort => (new[] { 329.63, 220.0 }, 0.068, 0.21, 0.76),
            ExtendedSoundCue.Noted => (new[] { 783.99 }, 0.045, 0.14, 0.62),
            ExtendedSoundCue.Sleep => (new[] { 659.25, 493.88, 392.0 }, 0.065, 0.24, 0.68),
            ExtendedSoundCue.Tick => (new[] { 1046.5 }, 0.018, 0.045, 0.42),
            ExtendedSoundCue.Error => (new[] { 311.13, 293.66 }, 0.090, 0.24, 0.74),
            ExtendedSoundCue.SessionClosed => (new[] { 440.0, 349.23 }, 0.070, 0.20, 0.36),
            _ => (new[] { 587.33, 880.0 }, 0.055, 0.19, 0.78)
        };

        const double sr = 24_000.0;
        int stepSamples = Math.Max(1, (int)Math.Round(sr * noteStep));
        int ringSamples = Math.Max(1, (int)Math.Round(sr * ringDuration));
        int totalSamples = stepSamples * Math.Max(0, freqs.Length - 1) + ringSamples;

        var mix = new double[totalSamples];
        const double attackSec = 0.004;
        double releaseFadeSec = Math.Min(0.008, ringDuration * 0.25);
        double decaySpan = Math.Max(0.01, ringDuration - attackSec);
        double decayRate = 4.4 / decaySpan;

        for (int idx = 0; idx < freqs.Length; idx++)
        {
            double freq = freqs[idx];
            int offset = idx * stepSamples;
            for (int i = 0; i < ringSamples; i++)
            {
                double t = i / sr;
                double attackEnv = t < attackSec ? Math.Sin(0.5 * Math.PI * (t / attackSec)) : 1.0;
                double decayEnv = t > attackSec ? Math.Exp(-decayRate * (t - attackSec)) : 1.0;
                double remaining = ringDuration - t;
                double tailFade = remaining < releaseFadeSec ? Math.Max(0.0, remaining / releaseFadeSec) : 1.0;
                double env = attackEnv * decayEnv * tailFade;

                double fundamental = Math.Sin(2.0 * Math.PI * freq * t);
                double harmonic2 = 0.22 * Math.Sin(2.0 * Math.PI * (freq * 2.0) * t);
                double harmonic3 = 0.06 * Math.Sin(2.0 * Math.PI * (freq * 3.0) * t);
                mix[offset + i] += (fundamental + harmonic2 + harmonic3) * env;
            }
        }

        double peak = 0.0;
        for (int i = 0; i < totalSamples; i++)
        {
            double mag = Math.Abs(mix[i]);
            if (mag > peak) peak = mag;
        }

        double targetPeak = Math.Clamp(peakGain, 0.0, 0.85) * MasterGain;
        double scale = peak > 0.0 ? targetPeak / peak : 0.0;

        var pcm = new byte[totalSamples * 2];
        var pcmSpan = pcm.AsSpan();
        for (int i = 0; i < totalSamples; i++)
        {
            short sample = (short)Math.Clamp((int)Math.Round(mix[i] * scale * 32767.0), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcmSpan.Slice(i * 2, 2), sample);
        }

        return DarianTextSanitizer.WrapPcm24kMonoInWav(pcmSpan);
    }

    private void OnIdleTimer(object? state)
    {
        WaveOutEvent? oldOut;
        WaveFileReader? oldReader;
        MemoryStream? oldStream;

        lock (_lock)
        {
            if (_output is null || _output.PlaybackState == PlaybackState.Playing)
                return;
            (oldOut, oldReader, oldStream) = DetachPlayerLocked();
        }

        DisposeResources(oldOut, oldReader, oldStream);
    }

    private (WaveOutEvent?, WaveFileReader?, MemoryStream?) DetachPlayerLocked()
    {
        var o = _output;
        var r = _reader;
        var s = _stream;
        _output = null;
        _reader = null;
        _stream = null;
        return (o, r, s);
    }

    private static void DisposeResources(WaveOutEvent? output, WaveFileReader? reader, MemoryStream? stream)
    {
        try { output?.Stop(); } catch { }
        try { output?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        try { stream?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        WaveOutEvent? oldOut;
        WaveFileReader? oldReader;
        MemoryStream? oldStream;
        ThreadingTimer? timer;

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            (oldOut, oldReader, oldStream) = DetachPlayerLocked();
            timer = _idleTimer;
            _idleTimer = null;
        }

        try { timer?.Dispose(); } catch { }
        DisposeResources(oldOut, oldReader, oldStream);
    }
}
