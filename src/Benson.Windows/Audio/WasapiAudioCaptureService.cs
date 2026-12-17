using System.Buffers.Binary;
using Benson.Core.Abstractions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Benson.Windows.Audio;

/// <summary>
/// Stateful, zero-blocking downmixer and linear-interpolated 16 kHz mono resampler shared by
/// <see cref="WasapiAudioCaptureService"/> (microphone) and WASAPI loopback capture (system audio).
/// </summary>
internal sealed class LinearPcm16kResampler
{
    private const int TargetSampleRate = 16_000;
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private float[] _monoScratch = [];
    private bool _hasPrev;
    private float _prevSample;
    private double _fracPos;
    private int _lpSampleRate;
    private double _lpB0, _lpB1, _lpB2, _lpA1, _lpA2;
    private double _lpZ1, _lpZ2;

    public void Reset()
    {
        if (_monoScratch.Length > 0)
        {
            Array.Clear(_monoScratch);
        }
        _hasPrev = false;
        _prevSample = 0f;
        _fracPos = 0.0;
        _lpZ1 = 0.0;
        _lpZ2 = 0.0;
    }

    public (float[] Float16k, short[] Pcm16k) Process(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        if (bytesRecorded <= 0 || format.Channels <= 0 || format.SampleRate <= 0 || format.BlockAlign <= 0)
        {
            return ([], []);
        }

        int channels = format.Channels;
        int bytesPerSample = format.BitsPerSample / 8;
        int frameBytes = format.BlockAlign;
        int frameCount = bytesRecorded / frameBytes;
        if (frameCount <= 0 || bytesPerSample <= 0)
        {
            return ([], []);
        }

        bool isFloat = IsFloatFormat(format);
        if (!isFloat && format.BitsPerSample is not (16 or 24 or 32))
        {
            return ([], []);
        }
        if (isFloat && format.BitsPerSample != 32)
        {
            return ([], []);
        }

        if (_monoScratch.Length < frameCount)
        {
            _monoScratch = new float[Math.Max(frameCount, _monoScratch.Length * 2)];
        }

        var span = buffer.AsSpan(0, frameCount * frameBytes);
        float invCh = 1.0f / channels;

        for (int f = 0; f < frameCount; f++)
        {
            int frameOff = f * frameBytes;
            float sum = 0f;
            for (int c = 0; c < channels; c++)
            {
                int off = frameOff + c * bytesPerSample;
                if (isFloat)
                {
                    float s = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off, 4));
                    if (float.IsFinite(s)) sum += s;
                }
                else if (format.BitsPerSample == 16)
                {
                    short s = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2));
                    sum += s * (1.0f / 32768.0f);
                }
                else if (format.BitsPerSample == 24)
                {
                    int b0 = span[off];
                    int b1 = span[off + 1];
                    int b2 = (sbyte)span[off + 2];
                    int s = (b2 << 16) | (b1 << 8) | b0;
                    sum += s * (1.0f / 8388608.0f);
                }
                else
                {
                    int s = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off, 4));
                    sum += s * (1.0f / 2147483648.0f);
                }
            }
            _monoScratch[f] = Math.Clamp(sum * invCh, -1.0f, 1.0f);
        }

        if (format.SampleRate == TargetSampleRate)
        {
            var fOut = new float[frameCount];
            var sOut = new short[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                float v = _monoScratch[i];
                fOut[i] = v;
                sOut[i] = FloatToInt16(v);
            }
            _prevSample = _monoScratch[frameCount - 1];
            _hasPrev = true;
            _fracPos = 0.0;
            return (fOut, sOut);
        }

        if (format.SampleRate > TargetSampleRate)
        {
            ApplyAntiAliasLowPass(frameCount, format.SampleRate);
        }

        double step = (double)format.SampleRate / TargetSampleRate;
        double pos = _fracPos;
        int estimated = (int)Math.Floor((frameCount - pos) / step) + 2;
        if (estimated <= 0)
        {
            _prevSample = _monoScratch[frameCount - 1];
            _hasPrev = true;
            _fracPos = pos - frameCount;
            return ([], []);
        }

        var floats = new float[estimated];
        var shorts = new short[estimated];
        int written = 0;
        float prev = _hasPrev ? _prevSample : _monoScratch[0];

        while (pos < frameCount && written < estimated)
        {
            int idx0 = (int)Math.Floor(pos);
            float frac = (float)(pos - idx0);
            float s0 = idx0 < 0 ? prev : _monoScratch[idx0];
            int idx1 = idx0 + 1;
            if (idx1 >= frameCount) break;
            float s1 = _monoScratch[idx1];
            float sample = Math.Clamp(s0 + (s1 - s0) * frac, -1.0f, 1.0f);
            floats[written] = sample;
            shorts[written] = FloatToInt16(sample);
            written++;
            pos += step;
        }

        _prevSample = _monoScratch[frameCount - 1];
        _hasPrev = true;
        _fracPos = pos - frameCount;

        if (written == 0) return ([], []);
        if (written == estimated) return (floats, shorts);
        return (floats[..written], shorts[..written]);
    }

    private void ApplyAntiAliasLowPass(int count, int sampleRate)
    {
        if (sampleRate != _lpSampleRate)
        {
            double fc = Math.Min(7_000.0, sampleRate * 0.45);
            double w0 = 2.0 * Math.PI * fc / sampleRate;
            double cosW0 = Math.Cos(w0);
            double alpha = Math.Sin(w0) / Math.Sqrt(2.0);
            double invA0 = 1.0 / (1.0 + alpha);
            _lpB0 = (1.0 - cosW0) * 0.5 * invA0;
            _lpB1 = (1.0 - cosW0) * invA0;
            _lpB2 = _lpB0;
            _lpA1 = -2.0 * cosW0 * invA0;
            _lpA2 = (1.0 - alpha) * invA0;
            _lpZ1 = 0.0;
            _lpZ2 = 0.0;
            _lpSampleRate = sampleRate;
        }

        double b0 = _lpB0, b1 = _lpB1, b2 = _lpB2, a1 = _lpA1, a2 = _lpA2;
        double z1 = _lpZ1, z2 = _lpZ2;
        for (int i = 0; i < count; i++)
        {
            double x = _monoScratch[i];
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            _monoScratch[i] = (float)y;
        }
        _lpZ1 = Math.Abs(z1) < 1e-20 ? 0.0 : z1;
        _lpZ2 = Math.Abs(z2) < 1e-20 ? 0.0 : z2;
    }

    private static bool IsFloatFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        if (format.Encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == SubtypeIeeeFloat) return true;
            if (ext.SubFormat == SubtypePcm) return false;
        }
        return false;
    }

    private static short FloatToInt16(float v)
    {
        float scaled = Math.Clamp(v * 32767.0f, -32768.0f, 32767.0f);
        return (short)MathF.Round(scaled);
    }
}

/// <summary>
/// Continuous microphone capture service using WASAPI (<see cref="WasapiCapture"/>) with
/// automatic <see cref="WaveInEvent"/> fallback, 16 kHz mono resampling, and exponential
/// backoff reconnect on unexpected device disconnect.
/// </summary>
public sealed class WasapiAudioCaptureService : IAudioCaptureService
{
    private static readonly int[] ReconnectBackoffMs = [250, 450, 800, 1200, 1800];

    private readonly object _lock = new();
    private readonly LinearPcm16kResampler _resampler = new();
    private readonly Action<string>? _log;

    private IWaveIn? _capture;
    private CancellationTokenSource? _reconnectCts;
    private bool _shouldBeRunning;
    private bool _isRunning;
    private bool _voiceProcessingRequested;
    private int _reconnectAttempt;
    private long _startedAtTick;
    private string? _lastLoggedFormat;
    private bool _disposed;

    public event Action<float[], short[]>? AudioFrameCaptured16k;

    public WasapiAudioCaptureService(Action<string>? log = null)
    {
        _log = log;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lock) return _isRunning && !_disposed;
        }
    }

    public bool IsVoiceProcessingEnabled
    {
        get
        {
            // Plain WASAPI shared capture does not perform hardware AEC.
            // Keep requested flag tracked while truthfully reporting false so callers keep mute gating active.
            lock (_lock) return false && _voiceProcessingRequested;
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _shouldBeRunning) return;
            _shouldBeRunning = true;
            _reconnectAttempt = 0;
            CancelReconnectLocked();
        }
        StartCaptureInternal();
    }

    public void Stop()
    {
        IWaveIn? active;
        lock (_lock)
        {
            _shouldBeRunning = false;
            _isRunning = false;
            CancelReconnectLocked();
            active = _capture;
            _capture = null;
            _resampler.Reset();
        }
        DetachAndDispose(active);
    }

    public bool SetVoiceProcessingEnabled(bool enabled)
    {
        lock (_lock)
        {
            _voiceProcessingRequested = enabled;
        }
        return false;
    }

    private void StartCaptureInternal()
    {
        lock (_lock)
        {
            if (_disposed || !_shouldBeRunning || _capture is not null) return;
        }

        IWaveIn? created = TryCreateWasapi() ?? TryCreateWaveInFallback();
        if (created is null)
        {
            ScheduleReconnect();
            return;
        }

        created.DataAvailable += OnDataAvailable;
        created.RecordingStopped += OnRecordingStopped;

        try
        {
            lock (_lock)
            {
                if (_disposed || !_shouldBeRunning)
                {
                    DetachAndDispose(created);
                    return;
                }
                _resampler.Reset();
                _capture = created;
                _startedAtTick = Environment.TickCount64;
                _isRunning = true;
            }
            created.StartRecording();
            if (_log is not null)
            {
                string backend = created is WasapiCapture ? "WASAPI" : "WaveIn";
                var fmt = created.WaveFormat;
                string fmtKey = $"{backend} {fmt.SampleRate}Hz {fmt.Channels}ch {fmt.BitsPerSample}-bit";
                bool emit;
                lock (_lock)
                {
                    emit = !string.Equals(_lastLoggedFormat, fmtKey, StringComparison.Ordinal);
                    if (emit) _lastLoggedFormat = fmtKey;
                }
                if (emit) _log($"Mic capture: {fmtKey}");
            }
        }
        catch
        {
            lock (_lock)
            {
                if (ReferenceEquals(_capture, created)) _capture = null;
                _isRunning = false;
            }
            DetachAndDispose(created);
            ScheduleReconnect();
        }
    }

    private static IWaveIn? TryCreateWasapi()
    {
        try
        {
            return new WasapiCapture();
        }
        catch
        {
            return null;
        }
    }

    private static IWaveIn? TryCreateWaveInFallback()
    {
        try
        {
            if (WaveInEvent.DeviceCount <= 0) return null;
            return new WaveInEvent
            {
                WaveFormat = new WaveFormat(16_000, 16, 1),
                BufferMilliseconds = 32,
                NumberOfBuffers = 4
            };
        }
        catch
        {
            return null;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || sender is not IWaveIn source) return;

        (float[] Float16k, short[] Pcm16k) converted;
        lock (_lock)
        {
            if (_disposed || !ReferenceEquals(_capture, source)) return;
            if (_reconnectAttempt > 0 && Environment.TickCount64 - _startedAtTick >= 2000)
            {
                _reconnectAttempt = 0;
            }
            converted = _resampler.Process(e.Buffer, e.BytesRecorded, source.WaveFormat);
        }

        if (converted.Float16k.Length == 0) return;
        try
        {
            AudioFrameCaptured16k?.Invoke(converted.Float16k, converted.Pcm16k);
        }
        catch
        {
            // Never allow listener exceptions to tear down the audio thread.
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        bool shouldReconnect = false;
        IWaveIn? ended = sender as IWaveIn;

        lock (_lock)
        {
            if (ended is not null && ReferenceEquals(_capture, ended))
            {
                _capture = null;
                _isRunning = false;
                shouldReconnect = _shouldBeRunning && !_disposed;
            }
        }

        if (e.Exception is not null)
        {
            _log?.Invoke($"Mic capture stopped: {e.Exception.Message}");
        }

        DetachAndDispose(ended);
        if (shouldReconnect)
        {
            ScheduleReconnect();
        }
    }

    private void ScheduleReconnect()
    {
        CancellationToken token;
        int delayMs;
        lock (_lock)
        {
            if (_disposed || !_shouldBeRunning) return;
            CancelReconnectLocked();
            int idx = Math.Min(_reconnectAttempt, ReconnectBackoffMs.Length - 1);
            delayMs = ReconnectBackoffMs[idx];
            if (_reconnectAttempt < ReconnectBackoffMs.Length - 1) _reconnectAttempt++;
            _reconnectCts = new CancellationTokenSource();
            token = _reconnectCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    StartCaptureInternal();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void CancelReconnectLocked()
    {
        if (_reconnectCts is null) return;
        try { _reconnectCts.Cancel(); } catch { }
        try { _reconnectCts.Dispose(); } catch { }
        _reconnectCts = null;
    }

    private void DetachAndDispose(IWaveIn? capture)
    {
        if (capture is null) return;
        try { capture.DataAvailable -= OnDataAvailable; } catch { }
        try { capture.RecordingStopped -= OnRecordingStopped; } catch { }
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
