using System.Diagnostics;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.State;

namespace Benson.Linux.Platform.Audio;

/// <summary>
/// The same warm-glass earcons as the Mac and Windows apps (synthesized, no sound files), played
/// through libpulse-simple on a background thread.
/// </summary>
internal sealed class LinuxSoundCuePlayer : ISoundCuePlayer
{
    private const double MasterGain = 0.24;
    private readonly AppState? _state;
    private readonly Dictionary<SoundCue, short[]> _cache = new();
    private readonly object _lock = new();
    private int _generation;
    private bool _disposed;

    public LinuxSoundCuePlayer(AppState? state)
    {
        _state = state;
    }

    public void Play(SoundCue cue)
    {
        if (_disposed || _state is { EnableChimes: false }) return;
        short[] pcm;
        int gen;
        lock (_lock)
        {
            if (!_cache.TryGetValue(cue, out pcm!))
            {
                pcm = Synthesize(cue);
                _cache[cue] = pcm;
            }
            gen = ++_generation;
        }
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try { PulseSimple.PlayPcm16(pcm, 24_000, "Benson chime", () => _disposed || Volatile.Read(ref _generation) != gen); }
            catch { }
        }, null);
    }

    /// <summary>Fundamental plus soft second and third harmonics with overlapping exponential tails, 24 kHz mono.</summary>
    public static short[] Synthesize(SoundCue cue)
    {
        (double[] freqs, double noteStep, double ringDuration, double peakGain) = cue switch
        {
            SoundCue.Wake => (new[] { 587.33, 880.0 }, 0.055, 0.19, 0.78),
            SoundCue.Done => (new[] { 659.25, 987.77 }, 0.048, 0.17, 0.76),
            SoundCue.Confirm => (new[] { 523.25, 659.25, 783.99 }, 0.050, 0.20, 0.78),
            SoundCue.Abort => (new[] { 329.63, 220.0 }, 0.068, 0.21, 0.76),
            _ => (new[] { 587.33, 880.0 }, 0.055, 0.19, 0.78)
        };
        const double sr = 24_000.0;
        int stepSamples = Math.Max(1, (int)Math.Round(sr * noteStep));
        int ringSamples = Math.Max(1, (int)Math.Round(sr * ringDuration));
        int total = stepSamples * Math.Max(0, freqs.Length - 1) + ringSamples;
        var mix = new double[total];
        const double attack = 0.004;
        double release = Math.Min(0.008, ringDuration * 0.25);
        double decayRate = 4.4 / Math.Max(0.01, ringDuration - attack);
        for (int idx = 0; idx < freqs.Length; idx++)
        {
            double f = freqs[idx];
            int offset = idx * stepSamples;
            for (int i = 0; i < ringSamples; i++)
            {
                double t = i / sr;
                double env = (t < attack ? Math.Sin(0.5 * Math.PI * (t / attack)) : 1.0)
                             * (t > attack ? Math.Exp(-decayRate * (t - attack)) : 1.0)
                             * (ringDuration - t < release ? Math.Max(0.0, (ringDuration - t) / release) : 1.0);
                mix[offset + i] += (Math.Sin(2 * Math.PI * f * t) + 0.22 * Math.Sin(4 * Math.PI * f * t) + 0.06 * Math.Sin(6 * Math.PI * f * t)) * env;
            }
        }
        double peak = mix.Max(Math.Abs);
        double scale = peak > 0 ? Math.Clamp(peakGain, 0, 0.85) * MasterGain / peak : 0;
        var pcm = new short[total];
        for (int i = 0; i < total; i++)
            pcm[i] = (short)Math.Clamp((int)Math.Round(mix[i] * scale * 32767.0), short.MinValue, short.MaxValue);
        return pcm;
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Increment(ref _generation);
    }
}

/// <summary>
/// Spoken replies with the desktop's speech service: speech-dispatcher (spd-say) when present, else
/// espeak-ng. The microphone is muted while speaking so Benson never hears itself.
/// </summary>
internal sealed class LinuxTtsPlayer : ITtsPlayer
{
    private static readonly string? SpdSay = new[] { "/usr/bin/spd-say", "/usr/local/bin/spd-say" }.FirstOrDefault(File.Exists);
    private static readonly string? Espeak = new[] { "/usr/bin/espeak-ng", "/usr/bin/espeak", "/usr/local/bin/espeak-ng" }.FirstOrDefault(File.Exists);

    private readonly object _lock = new();
    private Process? _current;
    private Action<bool>? _setMicMuted;
    private int _generation;
    private bool _disposed;

    public static bool IsAvailable => SpdSay is not null || Espeak is not null;
    public static string EngineName => SpdSay is not null ? "speech-dispatcher" : Espeak is not null ? "eSpeak NG" : "none";

    public bool IsSpeaking
    {
        get
        {
            lock (_lock) return _current is { HasExited: false };
        }
    }

    /// <summary>Darian voice binaries are Windows and Mac only; every choice uses the system voice here.</summary>
    public bool IsDarianBinaryAvailable(DarianVoiceChoice voice) => false;

    public void Speak(string text, DarianVoiceChoice voice, bool allowBargeIn = false, Action<bool>? setMicMuted = null, Func<bool, bool>? setBargeIn = null)
    {
        if (_disposed || voice == DarianVoiceChoice.Off || string.IsNullOrWhiteSpace(text) || !IsAvailable) return;
        string clean = text.Replace('\n', ' ').Trim();
        if (clean.Length > 1200) clean = clean[..1200];
        Stop();
        int gen;
        lock (_lock)
        {
            gen = ++_generation;
            _setMicMuted = setMicMuted;
        }

        _ = Task.Run(async () =>
        {
            var psi = new ProcessStartInfo { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            if (SpdSay is not null)
            {
                psi.FileName = SpdSay;
                psi.ArgumentList.Add("-w");
                psi.ArgumentList.Add("-e");
            }
            else
            {
                psi.FileName = Espeak!;
                psi.ArgumentList.Add("-s");
                psi.ArgumentList.Add("175");
                psi.ArgumentList.Add("--stdin");
            }
            Process? p = null;
            try
            {
                setMicMuted?.Invoke(true);
                psi.RedirectStandardInput = true;
                p = Process.Start(psi);
                if (p is null) return;
                lock (_lock)
                {
                    if (gen != _generation) { try { p.Kill(); } catch { } return; }
                    _current = p;
                }
                await p.StandardInput.WriteAsync(clean).ConfigureAwait(false);
                p.StandardInput.Close();
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120)).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_current, p)) _current = null;
                }
                try { p?.Dispose(); } catch { }
                if (Volatile.Read(ref _generation) == gen) setMicMuted?.Invoke(false);
            }
        });
    }

    public void Stop()
    {
        Process? p;
        Action<bool>? unmute;
        lock (_lock)
        {
            p = _current;
            _current = null;
            _generation++;
            unmute = _setMicMuted;
        }
        if (p is not null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            if (SpdSay is not null)
            {
                try { using var cancel = Process.Start(new ProcessStartInfo(SpdSay, "-C") { UseShellExecute = false }); } catch { }
            }
            unmute?.Invoke(false);
        }
    }

    public void Dispose()
    {
        Stop();
        _disposed = true;
    }
}

/// <summary>Linux has no built-in system speech recognizer; Earlybird (bundled) and Parakeet cover local voice.</summary>
internal sealed class NoSystemSpeechEngine : IWindowsSpeechEngine
{
    public event Action<string, bool>? TranscriptReceived { add { } remove { } }
    public bool IsActive => false;
    public void Start() { }
    public void Stop() { }
    public void FeedAudio16k(ReadOnlySpan<short> pcm16k) { }
    public void ResetBuffer() { }
    public void Flush() { }
    public void Dispose() { }
}
