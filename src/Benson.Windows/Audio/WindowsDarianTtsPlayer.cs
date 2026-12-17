using System.Diagnostics;
using System.IO;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using NAudio.Wave;
using SapiTts = System.Speech.Synthesis;
using WinTts = Windows.Media.SpeechSynthesis;

namespace Benson.Windows.Audio;

/// <summary>
/// Local zero-idle-RAM TTS player:
/// - Prefers bundled standalone <c>Helpers\darian-{pico,nano,clear}.exe</c> (<c>--raw -- &lt;text&gt;</c>, 24 kHz mono PCM, 8 s watchdog, 2,880,000-byte cap).
/// - Falls back seamlessly to Windows OneCore <see cref="WinTts.SpeechSynthesizer"/>, then <see cref="SapiTts.SpeechSynthesizer"/>.
/// - Gates microphone capture / AEC barge-in with reverb tail unmute delays (360 ms normal finish, 140 ms interrupt without AEC, 0 ms with AEC).
/// </summary>
public sealed class WindowsDarianTtsPlayer : ITtsPlayer
{
    private const int MaxPcmBytes = 2_880_000; // 60 s @ 24 kHz 16-bit mono
    private const int SynthWatchdogMs = 8_000;
    private const float PlaybackVolume = 0.92f;
    private const int NormalUnmuteTailMs = 360;
    private const int InterruptUnmuteTailMs = 140;

    private readonly object _lock = new();
    private CancellationTokenSource? _synthCts;
    private CancellationTokenSource? _unmuteCts;
    private Process? _activeProcess;
    private WaveOutEvent? _player;
    private WaveFileReader? _reader;
    private MemoryStream? _stream;
    private int _generation;
    private bool _isSynthesizing;
    private bool _isPlaying;
    private bool _usingBargeInAec;
    private bool _micCurrentlyGated;
    private Action<bool>? _activeSetMicMuted;
    private Func<bool, bool>? _activeSetBargeIn;
    private bool _disposed;

    public WindowsDarianTtsPlayer()
    {
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_lock)
            {
                return !_disposed && (_isSynthesizing || _isPlaying);
            }
        }
    }

    public bool IsDarianBinaryAvailable(DarianVoiceChoice voice) =>
        ResolveHelperPath(voice) is not null;

    public void Speak(
        string text,
        DarianVoiceChoice voice,
        bool allowBargeIn = false,
        Action<bool>? setMicMuted = null,
        Func<bool, bool>? setBargeIn = null)
    {
        if (voice == DarianVoiceChoice.Off) return;
        string sanitized = DarianTextSanitizer.SanitizeForSpeech(text);
        if (sanitized.Length == 0) return;

        StopInternal(unmuteImmediately: false);

        int gen;
        CancellationTokenSource synthCts;
        bool useBargeIn = false;

        lock (_lock)
        {
            if (_disposed) return;
            gen = ++_generation;
            _isSynthesizing = true;
            synthCts = new CancellationTokenSource();
            _synthCts = synthCts;
            _activeSetMicMuted = setMicMuted;
            _activeSetBargeIn = setBargeIn;
        }

        if (allowBargeIn && setBargeIn is not null)
        {
            try { useBargeIn = setBargeIn(true); }
            catch { useBargeIn = false; }
        }
        if (!useBargeIn)
        {
            try { setMicMuted?.Invoke(true); }
            catch { }
        }

        lock (_lock)
        {
            if (_generation != gen || _disposed) return;
            _usingBargeInAec = useBargeIn;
            _micCurrentlyGated = setMicMuted is not null || useBargeIn;
        }

        _ = Task.Run(() => SynthesizeAndPlayAsync(sanitized, voice, gen, synthCts.Token), synthCts.Token);
    }

    public void Stop() => StopInternal(unmuteImmediately: true);

    private void StopInternal(bool unmuteImmediately)
    {
        bool wasAudiblyPlaying;
        bool usingAec;
        int gen;
        CancellationTokenSource? synthCts;
        CancellationTokenSource? unmuteCts;
        Process? proc;
        WaveOutEvent? player;
        WaveFileReader? reader;
        MemoryStream? stream;

        lock (_lock)
        {
            wasAudiblyPlaying = _isPlaying || _player?.PlaybackState == PlaybackState.Playing;
            usingAec = _usingBargeInAec;
            gen = ++_generation;
            _isSynthesizing = false;
            _isPlaying = false;

            synthCts = _synthCts; _synthCts = null;
            unmuteCts = _unmuteCts; _unmuteCts = null;
            proc = _activeProcess; _activeProcess = null;
            (player, reader, stream) = DetachPlayerLocked();
        }

        try { synthCts?.Cancel(); } catch { }
        try { synthCts?.Dispose(); } catch { }
        try { unmuteCts?.Cancel(); } catch { }
        try { unmuteCts?.Dispose(); } catch { }
        KillProcessQuietly(proc);
        DisposePlayer(player, reader, stream);

        if (unmuteImmediately)
        {
            int delayMs = usingAec ? 0 : (wasAudiblyPlaying ? InterruptUnmuteTailMs : 0);
            ScheduleUnmute(gen, delayMs);
        }
    }

    private async Task SynthesizeAndPlayAsync(string sanitized, DarianVoiceChoice voice, int gen, CancellationToken ct)
    {
        try
        {
            byte[]? wav = null;
            try
            {
                string? helperPath = ResolveHelperPath(voice);
                if (helperPath is not null)
                {
                    byte[]? pcm = await SynthesizeWithDarianAsync(helperPath, sanitized, gen, ct).ConfigureAwait(false);
                    if (pcm is { Length: > 0 })
                    {
                        wav = DarianTextSanitizer.WrapPcm24kMonoInWav(pcm);
                    }
                }

                if (wav is null && !ct.IsCancellationRequested)
                {
                    wav = await SynthesizeWithWinRtAsync(sanitized, voice, ct).ConfigureAwait(false)
                          ?? SynthesizeWithSapi(sanitized, voice);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                wav = null;
            }

            if (ct.IsCancellationRequested) return;

            bool stillCurrent;
            lock (_lock)
            {
                stillCurrent = !_disposed && _generation == gen;
            }
            if (!stillCurrent) return;

            if (wav is null || wav.Length <= 44)
            {
                lock (_lock)
                {
                    if (_generation == gen) _isSynthesizing = false;
                }
                ScheduleUnmute(gen, 0);
                return;
            }

            MemoryStream? ms = null;
            WaveFileReader? reader = null;
            WaveOutEvent? output = null;
            bool attached = false;
            try
            {
                ms = new MemoryStream(wav, writable: false);
                reader = new WaveFileReader(ms);
                output = new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 2 };
                output.Init(reader);
                output.Volume = PlaybackVolume;
                output.PlaybackStopped += (_, _) => HandlePlaybackFinished(gen);

                lock (_lock)
                {
                    if (_disposed || _generation != gen)
                    {
                        DisposePlayer(output, reader, ms);
                        return;
                    }
                    _stream = ms;
                    _reader = reader;
                    _player = output;
                    _isSynthesizing = false;
                    _isPlaying = true;
                    attached = true;
                }
                output.Play();
            }
            catch
            {
                WaveOutEvent? toDisposePlayer = null;
                WaveFileReader? toDisposeReader = null;
                MemoryStream? toDisposeStream = null;
                if (attached)
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_player, output))
                        {
                            (toDisposePlayer, toDisposeReader, toDisposeStream) = DetachPlayerLocked();
                        }
                        if (_generation == gen)
                        {
                            _isSynthesizing = false;
                            _isPlaying = false;
                        }
                    }
                }
                else
                {
                    toDisposePlayer = output;
                    toDisposeReader = reader;
                    toDisposeStream = ms;
                    lock (_lock)
                    {
                        if (_generation == gen)
                        {
                            _isSynthesizing = false;
                            _isPlaying = false;
                        }
                    }
                }
                DisposePlayer(toDisposePlayer, toDisposeReader, toDisposeStream);
                ScheduleUnmute(gen, 0);
            }
        }
        finally
        {
            bool needsUnmute = false;
            lock (_lock)
            {
                if (_generation == gen && _player is null)
                {
                    _isSynthesizing = false;
                    _isPlaying = false;
                    needsUnmute = _micCurrentlyGated;
                }
            }
            if (needsUnmute) ScheduleUnmute(gen, 0);
        }
    }

    private void HandlePlaybackFinished(int expectedGen)
    {
        bool usingAec;
        WaveOutEvent? player;
        WaveFileReader? reader;
        MemoryStream? stream;

        lock (_lock)
        {
            if (_generation != expectedGen) return;
            usingAec = _usingBargeInAec;
            (player, reader, stream) = DetachPlayerLocked();
        }

        // Dispose slightly off the NAudio callback thread to avoid deadlock inside waveOutClose.
        if (player is not null || reader is not null || stream is not null)
        {
            _ = Task.Run(() => DisposePlayer(player, reader, stream));
        }

        ScheduleUnmute(expectedGen, usingAec ? 0 : NormalUnmuteTailMs);
    }

    private void ScheduleUnmute(int expectedGen, int delayMs)
    {
        CancellationTokenSource? oldCts;
        CancellationTokenSource? nextCts = null;

        lock (_lock)
        {
            oldCts = _unmuteCts;
            _unmuteCts = null;
            if (!_micCurrentlyGated)
            {
                oldCts?.Cancel();
                oldCts?.Dispose();
                return;
            }
            if (delayMs > 0 && !_disposed)
            {
                nextCts = new CancellationTokenSource();
                _unmuteCts = nextCts;
            }
        }

        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }

        if (nextCts is null)
        {
            ReleaseMicGate(expectedGen);
            return;
        }

        var token = nextCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    ReleaseMicGate(expectedGen);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void ReleaseMicGate(int expectedGen)
    {
        bool usingAec;
        Action<bool>? setMuted;
        Func<bool, bool>? setBargeIn;

        lock (_lock)
        {
            if (!_micCurrentlyGated) return;
            if (!_disposed && _generation != expectedGen) return;
            _micCurrentlyGated = false;
            usingAec = _usingBargeInAec;
            _usingBargeInAec = false;
            setMuted = _activeSetMicMuted;
            setBargeIn = _activeSetBargeIn;
            _activeSetMicMuted = null;
            _activeSetBargeIn = null;
        }

        if (usingAec)
        {
            try { _ = setBargeIn?.Invoke(false); } catch { }
        }
        else
        {
            try { setMuted?.Invoke(false); } catch { }
        }
    }

    private async Task<byte[]?> SynthesizeWithDarianAsync(string binaryPath, string text, int gen, CancellationToken ct)
    {
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdogCts.CancelAfter(SynthWatchdogMs);

        var psi = new ProcessStartInfo
        {
            FileName = binaryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--raw");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(text);

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return null;

            bool attached;
            lock (_lock)
            {
                attached = !_disposed && _generation == gen && !watchdogCts.IsCancellationRequested;
                if (attached) _activeProcess = proc;
            }
            if (!attached)
            {
                KillProcessQuietly(proc);
                return null;
            }

            Task drainErr = Task.Run(async () =>
            {
                try
                {
                    var errBuf = new byte[4096];
                    var errStream = proc.StandardError.BaseStream;
                    while (await errStream.ReadAsync(errBuf, watchdogCts.Token).ConfigureAwait(false) > 0) { }
                }
                catch { }
            }, CancellationToken.None);

            using var collected = new MemoryStream(65_536);
            var outBuf = new byte[16_384];
            var outStream = proc.StandardOutput.BaseStream;
            int read;
            while ((read = await outStream.ReadAsync(outBuf, watchdogCts.Token).ConfigureAwait(false)) > 0)
            {
                int remaining = MaxPcmBytes - (int)collected.Length;
                if (remaining > 0)
                {
                    collected.Write(outBuf, 0, Math.Min(read, remaining));
                }
                if (collected.Length >= MaxPcmBytes)
                {
                    KillProcessQuietly(proc);
                    break;
                }
            }

            try { await proc.WaitForExitAsync(watchdogCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { KillProcessQuietly(proc); throw; }
            try { await drainErr.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false); } catch { }

            return collected.Length > 0 && proc.ExitCode == 0 ? collected.ToArray() : null;
        }
        catch (OperationCanceledException)
        {
            KillProcessQuietly(proc);
            if (ct.IsCancellationRequested) throw;
            return null;
        }
        catch
        {
            KillProcessQuietly(proc);
            return null;
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeProcess, proc)) _activeProcess = null;
            }
            try { proc?.Dispose(); } catch { }
        }
    }

    private static async Task<byte[]?> SynthesizeWithWinRtAsync(string text, DarianVoiceChoice voice, CancellationToken ct)
    {
        try
        {
            using var synth = new WinTts.SpeechSynthesizer();
            SelectOneCoreVoice(synth, voice);
            synth.Options.SpeakingRate = voice switch
            {
                DarianVoiceChoice.Pico => 1.12,
                DarianVoiceChoice.Nano => 1.04,
                DarianVoiceChoice.Clear => 0.98,
                _ => 1.0
            };

            using var winStream = await synth.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
            using var netStream = winStream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            return ms.Length > 44 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void SelectOneCoreVoice(WinTts.SpeechSynthesizer synth, DarianVoiceChoice voice)
    {
        try
        {
            var voices = WinTts.SpeechSynthesizer.AllVoices
                .Where(v => v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (voices.Count == 0) return;

            string[] preferred = voice switch
            {
                DarianVoiceChoice.Pico => ["Aria", "Zira", "Jenny", "Guy"],
                DarianVoiceChoice.Nano => ["Mark", "Guy", "David", "George"],
                DarianVoiceChoice.Clear => ["George", "David", "Ryan", "Zira"],
                _ => []
            };

            foreach (string name in preferred)
            {
                var match = voices.FirstOrDefault(v => v.DisplayName.Contains(name, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    synth.Voice = match;
                    return;
                }
            }
            synth.Voice = voices[0];
        }
        catch
        {
        }
    }

    private static byte[]? SynthesizeWithSapi(string text, DarianVoiceChoice voice)
    {
        try
        {
            using var synth = new SapiTts.SpeechSynthesizer();
            synth.Rate = voice switch
            {
                DarianVoiceChoice.Pico => 1,
                DarianVoiceChoice.Nano => 0,
                DarianVoiceChoice.Clear => 0,
                _ => 0
            };
            using var ms = new MemoryStream();
            synth.SetOutputToWaveStream(ms);
            synth.Speak(text);
            return ms.Length > 44 ? ms.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveHelperPath(DarianVoiceChoice voice)
    {
        string? bin = voice.HelperBinaryName();
        if (string.IsNullOrEmpty(bin)) return null;

        string baseDir = AppContext.BaseDirectory;
        List<string> candidates =
        [
            Path.Combine(baseDir, "Helpers", bin),
            Path.Combine(baseDir, "Resources", "Darian", bin)
        ];
#if DEBUG
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "Helpers", bin));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "resources", "Darian", bin));
#endif

        foreach (string path in candidates)
        {
            try
            {
                if (File.Exists(path)) return path;
            }
            catch
            {
            }
        }
        return null;
    }

    private (WaveOutEvent?, WaveFileReader?, MemoryStream?) DetachPlayerLocked()
    {
        var p = _player;
        var r = _reader;
        var s = _stream;
        _player = null;
        _reader = null;
        _stream = null;
        _isPlaying = false;
        return (p, r, s);
    }

    private static void DisposePlayer(WaveOutEvent? player, WaveFileReader? reader, MemoryStream? stream)
    {
        try { player?.Stop(); } catch { }
        try { player?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        try { stream?.Dispose(); } catch { }
    }

    private static void KillProcessQuietly(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopInternal(unmuteImmediately: true);
    }
}
