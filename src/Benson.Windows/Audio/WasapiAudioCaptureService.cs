using System.Buffers.Binary;
using System.Runtime.InteropServices;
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
    private readonly WindowsAudioInputDevices _devices;

    private IWaveIn? _capture;
    private MMDevice? _activeDevice;
    private CancellationTokenSource? _reconnectCts;
    private string? _selectedDeviceId;
    private bool _preferBuiltInMicOverBluetooth = true;
    private string? _activeDeviceName;
    private bool _shouldBeRunning;
    private bool _isRunning;
    private bool _voiceProcessingRequested;
    private int _reconnectAttempt;
    private int _consecutiveStartFailures;
    private bool _hasNotifiedCaptureFailure;
    private long _startedAtTick;
    private string? _lastLoggedFormat;
    private bool _disposed;

    public event Action<float[], short[]>? AudioFrameCaptured16k;
    public event Action<string>? CaptureFailed;
    public event Action? CaptureRecovered;

    public WasapiAudioCaptureService(Action<string>? log = null)
        : this(log, null)
    {
    }

    public WasapiAudioCaptureService(Action<string>? log, WindowsAudioInputDevices? deviceProvider)
    {
        _log = log;
        _devices = deviceProvider ?? new WindowsAudioInputDevices();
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

    public string? SelectedDeviceId
    {
        get
        {
            lock (_lock) return _selectedDeviceId;
        }
    }

    public bool PreferBuiltInMicOverBluetooth
    {
        get
        {
            lock (_lock) return _preferBuiltInMicOverBluetooth;
        }
    }

    public string? ActiveDeviceName
    {
        get
        {
            lock (_lock) return _activeDeviceName;
        }
    }

    public void ConfigureInputDevice(string? selectedDeviceId, bool preferBuiltInMicOverBluetooth)
    {
        string? normalized = string.IsNullOrWhiteSpace(selectedDeviceId) ? null : selectedDeviceId.Trim();
        bool changed;
        bool shouldReopen;
        lock (_lock)
        {
            changed = !string.Equals(_selectedDeviceId, normalized, StringComparison.OrdinalIgnoreCase)
                      || _preferBuiltInMicOverBluetooth != preferBuiltInMicOverBluetooth;
            _selectedDeviceId = normalized;
            _preferBuiltInMicOverBluetooth = preferBuiltInMicOverBluetooth;
            shouldReopen = changed && _shouldBeRunning && !_disposed;
        }

        if (!shouldReopen) return;
        ReopenCaptureForDeviceSwitch();
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _shouldBeRunning) return;
            _shouldBeRunning = true;
            _reconnectAttempt = 0;
            _consecutiveStartFailures = 0;
            CancelReconnectLocked();
        }
        StartCaptureInternal();
    }

    public void Stop()
    {
        IWaveIn? active;
        MMDevice? device;
        lock (_lock)
        {
            _shouldBeRunning = false;
            _isRunning = false;
            CancelReconnectLocked();
            active = _capture;
            device = _activeDevice;
            _capture = null;
            _activeDevice = null;
            _activeDeviceName = null;
            _resampler.Reset();
        }
        DetachAndDispose(active, device);
    }

    public bool SetVoiceProcessingEnabled(bool enabled)
    {
        lock (_lock)
        {
            _voiceProcessingRequested = enabled;
        }
        return false;
    }

    private void ReopenCaptureForDeviceSwitch()
    {
        IWaveIn? oldCapture;
        MMDevice? oldDevice;
        lock (_lock)
        {
            if (_disposed || !_shouldBeRunning) return;
            CancelReconnectLocked();
            oldCapture = _capture;
            oldDevice = _activeDevice;
            _capture = null;
            _activeDevice = null;
            _activeDeviceName = null;
            _isRunning = false;
            _lastLoggedFormat = null;
            _reconnectAttempt = 0;
            _resampler.Reset();
        }

        DetachAndDispose(oldCapture, oldDevice);
        StartCaptureInternal();
    }

    private void StartCaptureInternal()
    {
        lock (_lock)
        {
            if (_disposed || !_shouldBeRunning || _capture is not null) return;
        }

        if (!TryStartCaptureInstance(allowPinnedDevice: true))
        {
            // If a pinned microphone could not open (e.g. unplugged or held exclusively), try system default once.
            bool hadPin;
            lock (_lock)
            {
                hadPin = _selectedDeviceId is not null || _preferBuiltInMicOverBluetooth;
            }
            if (!hadPin || !TryStartCaptureInstance(allowPinnedDevice: false))
            {
                RecordStartFailure();
                ScheduleReconnect();
            }
        }
    }

    private bool TryStartCaptureInstance(bool allowPinnedDevice)
    {
        MMDevice? ownedDevice = null;
        string? deviceLabel = null;
        IWaveIn? created = TryCreateWasapi(allowPinnedDevice, out ownedDevice, out deviceLabel);
        if (created is null)
        {
            ownedDevice?.Dispose();
            ownedDevice = null;
            deviceLabel = null;
            created = TryCreateWaveInFallback();
        }
        if (created is null)
        {
            return false;
        }

        created.DataAvailable += OnDataAvailable;
        created.RecordingStopped += OnRecordingStopped;

        try
        {
            bool recovered = false;
            lock (_lock)
            {
                if (_disposed || !_shouldBeRunning)
                {
                    DetachAndDispose(created, ownedDevice);
                    return true;
                }
                _resampler.Reset();
                _capture = created;
                _activeDevice = ownedDevice;
                _activeDeviceName = deviceLabel;
                _startedAtTick = Environment.TickCount64;
                _isRunning = true;
                _consecutiveStartFailures = 0;
                if (_hasNotifiedCaptureFailure)
                {
                    _hasNotifiedCaptureFailure = false;
                    recovered = true;
                }
            }
            created.StartRecording();
            if (recovered)
            {
                try { CaptureRecovered?.Invoke(); } catch { }
            }
            if (_log is not null)
            {
                string backend = created is WasapiCapture ? "WASAPI" : "WaveIn";
                var fmt = created.WaveFormat;
                string suffix = string.IsNullOrWhiteSpace(deviceLabel) ? string.Empty : $" [{deviceLabel}]";
                string fmtKey = $"{backend} {fmt.SampleRate}Hz {fmt.Channels}ch {fmt.BitsPerSample}-bit{suffix}";
                bool emit;
                lock (_lock)
                {
                    emit = !string.Equals(_lastLoggedFormat, fmtKey, StringComparison.Ordinal);
                    if (emit) _lastLoggedFormat = fmtKey;
                }
                if (emit) _log($"Mic capture: {fmtKey}");
            }
            return true;
        }
        catch (COMException ex)
        {
            _log?.Invoke($"Mic capture COM error: {ex.Message}");
            CleanupFailedStart(created, ownedDevice);
            return false;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Mic capture start error: {ex.Message}");
            CleanupFailedStart(created, ownedDevice);
            return false;
        }
    }

    private void CleanupFailedStart(IWaveIn created, MMDevice? ownedDevice)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_capture, created)) _capture = null;
            if (ReferenceEquals(_activeDevice, ownedDevice)) _activeDevice = null;
            _activeDeviceName = null;
            _isRunning = false;
        }
        DetachAndDispose(created, ownedDevice);
    }

    private void RecordStartFailure()
    {
        bool notify = false;
        lock (_lock)
        {
            _consecutiveStartFailures++;
            if (_consecutiveStartFailures >= 3 && !_hasNotifiedCaptureFailure)
            {
                _hasNotifiedCaptureFailure = true;
                notify = true;
            }
        }
        if (notify)
        {
            try
            {
                CaptureFailed?.Invoke("The microphone could not start. Another app may be holding it, or no input device is connected.");
            }
            catch
            {
            }
        }
    }

    private IWaveIn? TryCreateWasapi(bool allowPinnedDevice, out MMDevice? ownedDevice, out string? deviceLabel)
    {
        ownedDevice = null;
        deviceLabel = null;

        if (allowPinnedDevice)
        {
            string? selectedId;
            bool preferBuiltIn;
            lock (_lock)
            {
                selectedId = _selectedDeviceId;
                preferBuiltIn = _preferBuiltInMicOverBluetooth;
            }

            if (selectedId is not null || preferBuiltIn)
            {
                MMDevice? resolvedDevice = null;
                try
                {
                    resolvedDevice = _devices.ResolveCaptureDevice(selectedId, preferBuiltIn, out var info);
                    if (resolvedDevice is not null)
                    {
                        var capture = new WasapiCapture(resolvedDevice);
                        ownedDevice = resolvedDevice;
                        deviceLabel = info?.Name;
                        return capture;
                    }
                }
                catch (COMException ex)
                {
                    try { resolvedDevice?.Dispose(); } catch { }
                    _log?.Invoke($"Could not open selected microphone (COM error {ex.HResult:X8}); falling back to system default");
                }
                catch (Exception ex)
                {
                    try { resolvedDevice?.Dispose(); } catch { }
                    _log?.Invoke($"Could not open selected microphone ({ex.Message}); falling back to system default");
                }
            }
        }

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
        MMDevice? endedDevice = null;

        lock (_lock)
        {
            if (ended is not null && ReferenceEquals(_capture, ended))
            {
                _capture = null;
                endedDevice = _activeDevice;
                _activeDevice = null;
                _activeDeviceName = null;
                _isRunning = false;
                shouldReconnect = _shouldBeRunning && !_disposed;
            }
        }

        if (e.Exception is not null)
        {
            _log?.Invoke($"Mic capture stopped: {e.Exception.Message}");
        }

        DetachAndDispose(ended, endedDevice);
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

    private void DetachAndDispose(IWaveIn? capture, MMDevice? device = null)
    {
        if (capture is not null)
        {
            try { capture.DataAvailable -= OnDataAvailable; } catch { }
            try { capture.RecordingStopped -= OnRecordingStopped; } catch { }
            try { capture.StopRecording(); } catch { }
            try { capture.Dispose(); } catch { }
        }
        if (device is not null)
        {
            try { device.Dispose(); } catch { }
        }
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
