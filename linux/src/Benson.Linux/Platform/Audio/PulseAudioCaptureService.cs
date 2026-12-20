using Benson.Core.Abstractions;

namespace Benson.Linux.Platform.Audio;

/// <summary>
/// Microphone capture at 16 kHz mono through libpulse-simple, in 32 ms frames like the Windows WASAPI
/// service. The sound server resamples, so any microphone works. A dropped device is retried every 2 s.
/// </summary>
internal sealed unsafe class PulseAudioCaptureService : IAudioCaptureService
{
    public const int SampleRate = 16_000;
    public const int FrameSamples = 512;

    private readonly Action<string>? _log;
    private readonly PulseAudioDevices _devices;
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _running;
    private string? _selectedDeviceId;
    private bool _preferBuiltIn = true;
    private bool _failureReported;
    private bool _disposed;

    public event Action<float[], short[]>? AudioFrameCaptured16k;
    public event Action<string>? CaptureFailed;
    public event Action? CaptureRecovered;

    public PulseAudioCaptureService(PulseAudioDevices devices, Action<string>? log = null)
    {
        _devices = devices;
        _log = log;
    }

    public bool IsRunning => _running;
    public bool IsVoiceProcessingEnabled => false;
    public string? SelectedDeviceId { get { lock (_lock) return _selectedDeviceId; } }
    public bool PreferBuiltInMicOverBluetooth { get { lock (_lock) return _preferBuiltIn; } }
    public string? ActiveDeviceName { get; private set; }

    public void ConfigureInputDevice(string? selectedDeviceId, bool preferBuiltInMicOverBluetooth)
    {
        bool restart;
        lock (_lock)
        {
            restart = _running && (selectedDeviceId != _selectedDeviceId || preferBuiltInMicOverBluetooth != _preferBuiltIn);
            _selectedDeviceId = string.IsNullOrWhiteSpace(selectedDeviceId) ? null : selectedDeviceId;
            _preferBuiltIn = preferBuiltInMicOverBluetooth;
        }
        if (restart)
        {
            Stop();
            Start();
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _running) return;
            _running = true;
            _thread = new Thread(CaptureLoop) { Name = "Benson.MicCapture", IsBackground = true, Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    public void Stop()
    {
        Thread? t;
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            t = _thread;
            _thread = null;
        }
        if (t is not null && t != Thread.CurrentThread) t.Join(800);
    }

    /// <summary>Echo cancellation is left to the sound server's echo-cancel module on Linux.</summary>
    public bool SetVoiceProcessingEnabled(bool enabled) => false;

    private string? ResolveDevice()
    {
        string? selected;
        bool preferBuiltIn;
        lock (_lock)
        {
            selected = _selectedDeviceId;
            preferBuiltIn = _preferBuiltIn;
        }
        try
        {
            var devices = _devices.GetInputDevices();
            if (selected is not null && devices.Any(d => d.Id == selected)) return selected;
            var def = devices.FirstOrDefault(d => d.IsDefault);
            if (preferBuiltIn && def is { IsBluetooth: true })
            {
                var builtIn = devices.FirstOrDefault(d => d.IsBuiltIn);
                if (builtIn is not null) return builtIn.Id;
            }
        }
        catch
        {
        }
        return null; // server default
    }

    private void CaptureLoop()
    {
        var buffer = new byte[FrameSamples * 2];
        while (_running)
        {
            string? device = ResolveDevice();
            var spec = new PulseSimple.SampleSpec { format = PulseSimple.SampleS16LE, rate = SampleRate, channels = 1 };
            var attr = new PulseSimple.BufferAttr
            {
                maxlength = uint.MaxValue,
                tlength = uint.MaxValue,
                prebuf = uint.MaxValue,
                minreq = uint.MaxValue,
                fragsize = (uint)buffer.Length
            };
            IntPtr s = IntPtr.Zero;
            int err = 0;
            try
            {
                s = PulseSimple.pa_simple_new(null, "Benson", PulseSimple.StreamRecord, device, "Voice commands", ref spec, IntPtr.Zero, ref attr, out err);
            }
            catch (DllNotFoundException)
            {
                ReportFailure("libpulse-simple is not installed (package libpulse0).");
                SleepWhileRunning(5000);
                continue;
            }
            if (s == IntPtr.Zero)
            {
                ReportFailure($"Microphone unavailable: {PulseSimple.ErrorText(err)}");
                SleepWhileRunning(2000);
                continue;
            }

            ActiveDeviceName = device ?? "System default";
            if (_failureReported)
            {
                _failureReported = false;
                try { CaptureRecovered?.Invoke(); } catch { }
            }
            _log?.Invoke($"Microphone capture started ({ActiveDeviceName}).");

            try
            {
                fixed (byte* p = buffer)
                {
                    while (_running)
                    {
                        if (PulseSimple.pa_simple_read(s, p, (nuint)buffer.Length, out err) < 0)
                        {
                            ReportFailure($"Microphone read failed: {PulseSimple.ErrorText(err)}");
                            break;
                        }
                        var pcm = new short[FrameSamples];
                        var floats = new float[FrameSamples];
                        for (int i = 0; i < FrameSamples; i++)
                        {
                            short v = (short)(p[i * 2] | (p[i * 2 + 1] << 8));
                            pcm[i] = v;
                            floats[i] = v / 32768f;
                        }
                        try { AudioFrameCaptured16k?.Invoke(floats, pcm); } catch { }
                    }
                }
            }
            finally
            {
                PulseSimple.pa_simple_free(s);
            }
            if (_running) SleepWhileRunning(2000);
        }
    }

    private void ReportFailure(string detail)
    {
        _log?.Invoke(detail);
        if (_failureReported) return;
        _failureReported = true;
        try { CaptureFailed?.Invoke(detail); } catch { }
    }

    private void SleepWhileRunning(int ms)
    {
        for (int waited = 0; waited < ms && _running; waited += 100) Thread.Sleep(100);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
    }
}
