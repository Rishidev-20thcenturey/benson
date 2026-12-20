using System.Diagnostics;
using System.Globalization;
using System.IO;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using NAudio.Wave;
using SapiTts = System.Speech.Synthesis;
using WinTts = Windows.Media.SpeechSynthesis;

namespace Benson.Windows.Audio;

/// <summary>
/// Local zero-idle-RAM TTS player with sentence-by-sentence streaming:
/// - Splits full or streaming replies at sentence boundaries via <see cref="StreamingSentenceChunker"/>
///   so speech starts immediately on the first sentence without waiting for the whole reply.
/// - Prefers bundled standalone <c>Helpers\darian-{pico,nano,clear}.exe</c> (<c>--raw -- &lt;text&gt;</c>,
///   24 kHz mono PCM, 8 s watchdog, 2,880,000-byte cap).
/// - Falls back seamlessly to Windows OneCore <see cref="WinTts.SpeechSynthesizer"/>, then
///   <see cref="SapiTts.SpeechSynthesizer"/> when the Darian helper is not bundled or returns no audio.
/// - Holds the microphone gate once across an entire multi-sentence reply and supports clean
///   interrupt/barge-in with reverb tail delays (360 ms normal finish, 140 ms interrupt without AEC,
///   0 ms with AEC or skipEchoTail).
/// </summary>
public sealed class WindowsDarianTtsPlayer : ITtsPlayer
{
    private const int MaxPcmBytes = 2_880_000; // 60 s @ 24 kHz 16-bit mono
    private const int SynthWatchdogMs = 8_000;
    private const float PlaybackVolume = 0.92f;
    private const int NormalUnmuteTailMs = 360;
    private const int InterruptUnmuteTailMs = 140;

    private readonly object _lock = new();
    private readonly Queue<string> _pendingSentences = new();
    private readonly StreamingSentenceChunker _replyChunker = new();

    private CancellationTokenSource? _synthCts;
    private CancellationTokenSource? _unmuteCts;
    private Process? _activeProcess;
    private WaveOutEvent? _player;
    private WaveFileReader? _reader;
    private MemoryStream? _stream;
    private int _generation;
    private bool _workerRunning;
    private bool _isSynthesizing;
    private bool _isPlaying;
    private bool _isStreamingReply;
    private int _spokenCharsThisReply;
    private bool _forceSystemVoiceForReply;
    private bool _speechSessionActive;
    private bool _usingBargeInAec;
    private bool _micCurrentlyGated;
    private DarianVoiceChoice _queueVoice = DarianVoiceChoice.Off;
    private bool _queueAllowBargeIn;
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
                return !_disposed && (_isSynthesizing || _isPlaying || _workerRunning || _pendingSentences.Count > 0);
            }
        }
    }

    public bool IsDarianBinaryAvailable(DarianVoiceChoice voice) =>
        ResolveHelperPath(voice) is not null;

    /// <summary>
    /// Speaks a full reply sentence by sentence, interrupting any prior speech cleanly.
    /// </summary>
    public void Speak(
        string text,
        DarianVoiceChoice voice,
        bool allowBargeIn = false,
        Action<bool>? setMicMuted = null,
        Func<bool, bool>? setBargeIn = null)
    {
        if (voice == DarianVoiceChoice.Off) return;
        var sentences = StreamingSentenceChunker.SpeakableSentences(text);
        if (sentences.Count == 0) return;

        StopInternal(unmuteImmediately: false, skipEchoTail: false);

        int gen;
        CancellationToken token;
        lock (_lock)
        {
            if (_disposed) return;
            gen = ++_generation;
            _queueVoice = voice;
            _queueAllowBargeIn = allowBargeIn;
            _activeSetMicMuted = setMicMuted;
            _activeSetBargeIn = setBargeIn;
            _isStreamingReply = false;
            _forceSystemVoiceForReply = false;
            _spokenCharsThisReply = 0;
            _pendingSentences.Clear();
            foreach (var sentence in sentences)
            {
                _pendingSentences.Enqueue(sentence);
                _spokenCharsThisReply += sentence.Length;
            }
            token = EnsureSessionCtsLocked();
            _workerRunning = true;
            _isSynthesizing = true;
        }

        EnsureMicGateActive(gen, allowBargeIn, setMicMuted, setBargeIn);
        StartQueueWorker(gen, token);
    }

    /// <summary>
    /// Feeds a growing streaming reply snapshot; newly completed sentences are queued and spoken right away.
    /// </summary>
    public void SpeakStreamingSnapshot(
        string snapshot,
        DarianVoiceChoice voice,
        bool allowBargeIn = false,
        Action<bool>? setMicMuted = null,
        Func<bool, bool>? setBargeIn = null)
    {
        if (voice == DarianVoiceChoice.Off || string.IsNullOrWhiteSpace(snapshot)) return;

        bool startFresh;
        lock (_lock)
        {
            if (_disposed) return;
            startFresh = !_isStreamingReply;
        }

        if (startFresh)
        {
            StopInternal(unmuteImmediately: false, skipEchoTail: false);
            lock (_lock)
            {
                if (_disposed) return;
                _generation++;
                _isStreamingReply = true;
                _replyChunker.Reset();
                _spokenCharsThisReply = 0;
                _forceSystemVoiceForReply = false;
                _queueVoice = voice;
                _queueAllowBargeIn = allowBargeIn;
                _activeSetMicMuted = setMicMuted;
                _activeSetBargeIn = setBargeIn;
            }
        }

        IReadOnlyList<string> ready;
        lock (_lock)
        {
            if (_disposed || !_isStreamingReply) return;
            _queueVoice = voice;
            _queueAllowBargeIn = allowBargeIn;
            if (setMicMuted is not null) _activeSetMicMuted = setMicMuted;
            if (setBargeIn is not null) _activeSetBargeIn = setBargeIn;
            ready = _replyChunker.Feed(snapshot);
        }

        EnqueueRawSentences(ready);
    }

    /// <summary>
    /// Finalizes a streaming reply and speaks any remaining unsaid sentences.
    /// If no stream was in progress, behaves identically to <see cref="Speak"/>.
    /// </summary>
    public void FinishStreamingReply(
        string finalText,
        DarianVoiceChoice voice,
        bool allowBargeIn = false,
        Action<bool>? setMicMuted = null,
        Func<bool, bool>? setBargeIn = null)
    {
        if (voice == DarianVoiceChoice.Off) return;

        bool wasStreaming;
        IReadOnlyList<string> remaining = [];
        lock (_lock)
        {
            if (_disposed) return;
            wasStreaming = _isStreamingReply;
            if (wasStreaming)
            {
                _isStreamingReply = false;
                _queueVoice = voice;
                _queueAllowBargeIn = allowBargeIn;
                if (setMicMuted is not null) _activeSetMicMuted = setMicMuted;
                if (setBargeIn is not null) _activeSetBargeIn = setBargeIn;
                remaining = _replyChunker.Finish(finalText);
            }
        }

        if (!wasStreaming)
        {
            Speak(finalText, voice, allowBargeIn, setMicMuted, setBargeIn);
            return;
        }

        if (remaining.Count > 0)
        {
            EnqueueRawSentences(remaining);
            return;
        }

        // Stream ended with no additional sentences; if nothing is playing, release any active mic gate.
        int gen;
        bool shouldRelease;
        bool usingAec;
        lock (_lock)
        {
            gen = _generation;
            usingAec = _usingBargeInAec;
            shouldRelease = !_workerRunning && _pendingSentences.Count == 0 && _micCurrentlyGated;
        }
        if (shouldRelease)
        {
            ScheduleUnmute(gen, usingAec ? 0 : NormalUnmuteTailMs);
        }
    }

    /// <summary>
    /// Ends a streaming reply silently without speaking any trailing fragment.
    /// </summary>
    public void EndStreamingReplySilently()
    {
        lock (_lock)
        {
            _isStreamingReply = false;
            _replyChunker.Reset();
        }
    }

    public void Stop() => StopInternal(unmuteImmediately: true, skipEchoTail: false);

    public void Stop(bool skipEchoTail) => StopInternal(unmuteImmediately: true, skipEchoTail: skipEchoTail);

    private void EnqueueRawSentences(IReadOnlyList<string> rawSentences)
    {
        if (rawSentences.Count == 0) return;

        int gen;
        bool shouldStartWorker = false;
        bool allowBargeIn;
        Action<bool>? setMicMuted;
        Func<bool, bool>? setBargeIn;
        CancellationToken token = CancellationToken.None;
        CancellationTokenSource? cancelPendingUnmute = null;

        lock (_lock)
        {
            if (_disposed || _queueVoice == DarianVoiceChoice.Off) return;
            int added = 0;
            for (int i = 0; i < rawSentences.Count; i++)
            {
                if (_spokenCharsThisReply >= StreamingSentenceChunker.MaxSpokenCharsPerReply) break;
                string cleaned = DarianTextSanitizer.SanitizeForSpeech(rawSentences[i]);
                if (cleaned.Length == 0) continue;
                _spokenCharsThisReply += cleaned.Length;
                _pendingSentences.Enqueue(cleaned);
                added++;
            }
            if (added == 0) return;

            // Cancel any pending post-sentence unmute timer so the mic stays gated continuously.
            cancelPendingUnmute = _unmuteCts;
            _unmuteCts = null;

            gen = _generation;
            allowBargeIn = _queueAllowBargeIn;
            setMicMuted = _activeSetMicMuted;
            setBargeIn = _activeSetBargeIn;

            if (!_workerRunning)
            {
                token = EnsureSessionCtsLocked();
                _workerRunning = true;
                _isSynthesizing = true;
                shouldStartWorker = true;
            }
        }

        try { cancelPendingUnmute?.Cancel(); } catch { }
        try { cancelPendingUnmute?.Dispose(); } catch { }

        if (shouldStartWorker)
        {
            EnsureMicGateActive(gen, allowBargeIn, setMicMuted, setBargeIn);
            StartQueueWorker(gen, token);
        }
    }

    private CancellationToken EnsureSessionCtsLocked()
    {
        if (_synthCts is null || _synthCts.IsCancellationRequested)
        {
            try { _synthCts?.Dispose(); } catch { }
            _synthCts = new CancellationTokenSource();
        }
        return _synthCts.Token;
    }

    private void EnsureMicGateActive(
        int expectedGen,
        bool allowBargeIn,
        Action<bool>? setMicMuted,
        Func<bool, bool>? setBargeIn)
    {
        CancellationTokenSource? oldUnmute;
        lock (_lock)
        {
            if (_disposed || _generation != expectedGen) return;
            oldUnmute = _unmuteCts;
            _unmuteCts = null;
            if (_speechSessionActive)
            {
                goto CancelUnmuteOnly;
            }
            _speechSessionActive = true;
        }

        try { oldUnmute?.Cancel(); } catch { }
        try { oldUnmute?.Dispose(); } catch { }

        bool useBargeIn = false;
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
            if (_generation != expectedGen || _disposed) return;
            _usingBargeInAec = useBargeIn;
            _micCurrentlyGated = setMicMuted is not null || useBargeIn;
        }
        return;

    CancelUnmuteOnly:
        try { oldUnmute?.Cancel(); } catch { }
        try { oldUnmute?.Dispose(); } catch { }
    }

    private void StartQueueWorker(int gen, CancellationToken ct)
    {
        _ = Task.Run(() => RunSentenceQueueAsync(gen, ct), CancellationToken.None);
    }

    private async Task RunSentenceQueueAsync(int gen, CancellationToken ct)
    {
        bool playedAnyAudio = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string sentence;
                DarianVoiceChoice voice;
                bool forceSystem;

                lock (_lock)
                {
                    if (_disposed || _generation != gen) return;
                    if (_pendingSentences.Count == 0)
                    {
                        _workerRunning = false;
                        _isSynthesizing = false;
                        _isPlaying = false;
                        break;
                    }
                    sentence = _pendingSentences.Dequeue();
                    voice = _queueVoice;
                    forceSystem = _forceSystemVoiceForReply;
                    _isSynthesizing = true;
                    _isPlaying = false;
                }

                byte[]? wav = await SynthesizeSentenceWavAsync(sentence, voice, forceSystem, gen, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                lock (_lock)
                {
                    if (_disposed || _generation != gen) return;
                }

                if (wav is null || wav.Length <= 44)
                {
                    continue;
                }

                bool played = await PlayWavBufferAsync(wav, gen, ct).ConfigureAwait(false);
                if (played) playedAnyAudio = true;
                if (ct.IsCancellationRequested) return;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Non-fatal playback error; ensure mic gate is always released below.
        }
        finally
        {
            bool shouldUnmute = false;
            bool usingAec = false;
            lock (_lock)
            {
                if (_generation == gen)
                {
                    _workerRunning = false;
                    _isSynthesizing = false;
                    _isPlaying = false;
                    if (_pendingSentences.Count == 0 && _micCurrentlyGated)
                    {
                        usingAec = _usingBargeInAec;
                        shouldUnmute = true;
                    }
                }
            }

            if (shouldUnmute)
            {
                int tailMs = usingAec ? 0 : (playedAnyAudio ? NormalUnmuteTailMs : 0);
                ScheduleUnmute(gen, tailMs);
            }
        }
    }

    private async Task<byte[]?> SynthesizeSentenceWavAsync(
        string sentence,
        DarianVoiceChoice voice,
        bool forceSystemVoice,
        int gen,
        CancellationToken ct)
    {
        try
        {
            if (!forceSystemVoice)
            {
                string? helperPath = ResolveHelperPath(voice);
                if (helperPath is not null)
                {
                    byte[]? pcm = await SynthesizeWithDarianAsync(helperPath, sentence, gen, ct).ConfigureAwait(false);
                    if (pcm is { Length: > 0 })
                    {
                        return DarianTextSanitizer.WrapPcm24kMonoInWav(pcm);
                    }
                    // Darian helper produced no audio; switch to system voice for the rest of this reply.
                    lock (_lock)
                    {
                        if (_generation == gen) _forceSystemVoiceForReply = true;
                    }
                }
                else
                {
                    lock (_lock)
                    {
                        if (_generation == gen) _forceSystemVoiceForReply = true;
                    }
                }
            }

            if (ct.IsCancellationRequested) return null;

            return await SynthesizeWithWinRtAsync(sentence, voice, ct).ConfigureAwait(false)
                   ?? SynthesizeWithSapi(sentence, voice);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return SynthesizeWithSapi(sentence, voice);
        }
    }

    private async Task<bool> PlayWavBufferAsync(byte[] wav, int gen, CancellationToken ct)
    {
        MemoryStream? ms = null;
        WaveFileReader? reader = null;
        WaveOutEvent? output = null;
        var finishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool attached = false;

        try
        {
            ms = new MemoryStream(wav, writable: false);
            reader = new WaveFileReader(ms);
            output = new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 2 };
            output.Init(reader);
            output.Volume = PlaybackVolume;
            output.PlaybackStopped += (_, _) => finishedTcs.TrySetResult(true);

            lock (_lock)
            {
                if (_disposed || _generation != gen || ct.IsCancellationRequested)
                {
                    DisposePlayer(output, reader, ms);
                    return false;
                }
                _stream = ms;
                _reader = reader;
                _player = output;
                _isSynthesizing = false;
                _isPlaying = true;
                attached = true;
            }

            using var cancelReg = ct.Register(() =>
            {
                finishedTcs.TrySetResult(false);
                WaveOutEvent? p = null;
                lock (_lock)
                {
                    if (ReferenceEquals(_player, output)) p = _player;
                }
                try { p?.Stop(); } catch { }
            });

            output.Play();
            bool completedNaturally = await finishedTcs.Task.ConfigureAwait(false);
            return completedNaturally;
        }
        catch
        {
            return false;
        }
        finally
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
                }
            }
            else
            {
                toDisposePlayer = output;
                toDisposeReader = reader;
                toDisposeStream = ms;
            }
            if (toDisposePlayer is not null || toDisposeReader is not null || toDisposeStream is not null)
            {
                _ = Task.Run(() => DisposePlayer(toDisposePlayer, toDisposeReader, toDisposeStream));
            }
        }
    }

    private void StopInternal(bool unmuteImmediately, bool skipEchoTail)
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
            _workerRunning = false;
            _isSynthesizing = false;
            _isPlaying = false;
            _isStreamingReply = false;
            _spokenCharsThisReply = 0;
            _forceSystemVoiceForReply = false;
            _pendingSentences.Clear();
            _replyChunker.Reset();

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
            int delayMs = (usingAec || skipEchoTail) ? 0 : (wasAudiblyPlaying ? InterruptUnmuteTailMs : 0);
            ScheduleUnmute(gen, delayMs);
        }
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
                _speechSessionActive = false;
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
            if (!_micCurrentlyGated)
            {
                _speechSessionActive = false;
                return;
            }
            if (!_disposed && _generation != expectedGen) return;
            _micCurrentlyGated = false;
            _speechSessionActive = false;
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
            var uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var allVoices = WinTts.SpeechSynthesizer.AllVoices;
            var voices = allVoices
                .Where(v => v.Language.StartsWith(uiLang, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (voices.Count == 0)
            {
                voices = allVoices
                    .Where(v => v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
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
            SelectSapiVoice(synth, voice);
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

    private static void SelectSapiVoice(SapiTts.SpeechSynthesizer synth, DarianVoiceChoice voice)
    {
        try
        {
            var uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var installed = synth.GetInstalledVoices()
                .Where(v => v.Enabled && v.VoiceInfo is not null)
                .ToList();
            if (installed.Count == 0) return;

            var langPool = installed
                .Where(v => v.VoiceInfo.Culture is { } c &&
                            string.Equals(c.TwoLetterISOLanguageName, uiLang, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (langPool.Count == 0)
            {
                langPool = installed
                    .Where(v => v.VoiceInfo.Culture is { } c &&
                                string.Equals(c.TwoLetterISOLanguageName, "en", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            if (langPool.Count == 0) return;

            string[] preferred = voice switch
            {
                DarianVoiceChoice.Pico => ["Zira", "Hazel", "Aria"],
                DarianVoiceChoice.Nano => ["David", "Mark", "George"],
                DarianVoiceChoice.Clear => ["George", "David", "Zira"],
                _ => []
            };

            foreach (string name in preferred)
            {
                var match = langPool.FirstOrDefault(v =>
                    v.VoiceInfo.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    synth.SelectVoice(match.VoiceInfo.Name);
                    return;
                }
            }
            synth.SelectVoice(langPool[0].VoiceInfo.Name);
        }
        catch
        {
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
        StopInternal(unmuteImmediately: true, skipEchoTail: true);
    }
}
