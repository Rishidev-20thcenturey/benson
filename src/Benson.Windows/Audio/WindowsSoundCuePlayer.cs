using System.IO;
using Benson.Core.Abstractions;
using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.State;
using NAudio.Wave;
using ThreadingTimer = System.Threading.Timer;

namespace Benson.Windows.Audio;

/// <summary>
/// Procedural zero-asset earcon player powered by <see cref="DarianTextSanitizer.BuildEarconPcm24k"/>
/// and <see cref="WaveOutEvent"/>, automatically releasing the audio device after 1.5 s of idle time.
/// </summary>
public sealed class WindowsSoundCuePlayer : ISoundCuePlayer
{
    private const int IdleDisposeDelayMs = 1500;

    private readonly AppState _appState;
    private readonly object _lock = new();
    private readonly Dictionary<SoundCue, byte[]> _wavCache = [];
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

    public void Play(SoundCue cue)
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
                wav = DarianTextSanitizer.BuildEarconPcm24k(cue);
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
