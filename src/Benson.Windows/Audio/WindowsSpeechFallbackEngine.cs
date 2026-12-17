using System.IO;
using System.Runtime.InteropServices;
using System.Speech.AudioFormat;
using Benson.Core.Abstractions;
using SapiRec = System.Speech.Recognition;

namespace Benson.Windows.Audio;

/// <summary>
/// Offline Windows SAPI (<see cref="SapiRec.SpeechRecognitionEngine"/>) dictation fallback fed
/// 16 kHz mono Int16 PCM via a bounded blocking ring stream. Gracefully no-ops if no Windows
/// speech recognition language pack is installed.
/// </summary>
public sealed class WindowsSpeechFallbackEngine : IWindowsSpeechEngine
{
    private readonly object _lock = new();
    private SapiRec.SpeechRecognitionEngine? _engine;
    private BlockingPcmStream? _stream;
    private bool _isActive;
    private bool _disposed;

    public event Action<string, bool>? TranscriptReceived;

    public WindowsSpeechFallbackEngine()
    {
    }

    public bool IsActive
    {
        get
        {
            lock (_lock) return _isActive && !_disposed;
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _isActive) return;

            SapiRec.RecognizerInfo? info = SelectRecognizer();
            if (info is null) return;

            BlockingPcmStream? stream = null;
            SapiRec.SpeechRecognitionEngine? engine = null;
            try
            {
                stream = new BlockingPcmStream(capacityBytes: 160_000); // 5 s @ 16 kHz mono Int16
                engine = new SapiRec.SpeechRecognitionEngine(info);
                engine.LoadGrammar(new SapiRec.DictationGrammar());
                var fmt = new SpeechAudioFormatInfo(16_000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
                engine.SetInputToAudioStream(stream, fmt);
                engine.InitialSilenceTimeout = TimeSpan.Zero;
                engine.BabbleTimeout = TimeSpan.Zero;
                engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(450);
                engine.EndSilenceTimeoutAmbiguous = TimeSpan.FromMilliseconds(650);
                engine.SpeechHypothesized += OnSpeechHypothesized;
                engine.SpeechRecognized += OnSpeechRecognized;
                engine.RecognizeAsync(SapiRec.RecognizeMode.Multiple);

                _stream = stream;
                _engine = engine;
                _isActive = true;
            }
            catch
            {
                stream?.Complete();
                try { engine?.Dispose(); } catch { }
                try { stream?.Dispose(); } catch { }
            }
        }
    }

    public void Stop()
    {
        SapiRec.SpeechRecognitionEngine? engine;
        BlockingPcmStream? stream;

        lock (_lock)
        {
            _isActive = false;
            engine = _engine;
            stream = _stream;
            _engine = null;
            _stream = null;
        }

        stream?.Complete();
        if (engine is not null)
        {
            try { engine.SpeechHypothesized -= OnSpeechHypothesized; } catch { }
            try { engine.SpeechRecognized -= OnSpeechRecognized; } catch { }
            try { engine.RecognizeAsyncCancel(); } catch { }
            try { engine.Dispose(); } catch { }
        }
        try { stream?.Dispose(); } catch { }
    }

    public void FeedAudio16k(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.IsEmpty) return;
        BlockingPcmStream? stream;
        lock (_lock)
        {
            if (!_isActive || _disposed) return;
            stream = _stream;
        }
        if (stream is null) return;
        stream.WritePcm(MemoryMarshal.AsBytes(pcm16k));
    }

    public void ResetBuffer()
    {
        BlockingPcmStream? stream;
        lock (_lock)
        {
            stream = _stream;
        }
        stream?.Clear();
    }

    public void Flush()
    {
        BlockingPcmStream? stream;
        lock (_lock)
        {
            if (!_isActive || _disposed) return;
            stream = _stream;
        }
        // Inject ~600 ms of trailing silence so SAPI commits the current phrase cleanly.
        stream?.WriteSilence(19_200);
    }

    private void OnSpeechHypothesized(object? sender, SapiRec.SpeechHypothesizedEventArgs e)
    {
        string text = (e.Result?.Text ?? string.Empty).Trim();
        if (text.Length == 0) return;
        try { TranscriptReceived?.Invoke(text, false); } catch { }
    }

    private void OnSpeechRecognized(object? sender, SapiRec.SpeechRecognizedEventArgs e)
    {
        string text = (e.Result?.Text ?? string.Empty).Trim();
        if (text.Length == 0) return;
        try { TranscriptReceived?.Invoke(text, true); } catch { }
    }

    private static SapiRec.RecognizerInfo? SelectRecognizer()
    {
        try
        {
            var installed = SapiRec.SpeechRecognitionEngine.InstalledRecognizers();
            if (installed.Count == 0) return null;
            return installed.FirstOrDefault(r => r.Culture.Name.Equals("en-US", StringComparison.OrdinalIgnoreCase))
                   ?? installed.FirstOrDefault(r => r.Culture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase))
                   ?? installed[0];
        }
        catch
        {
            return null;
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

    private sealed class BlockingPcmStream : Stream
    {
        private readonly object _sync = new();
        private readonly byte[] _ring;
        private readonly ManualResetEventSlim _dataAvailable = new(false);
        private int _head;
        private int _tail;
        private int _count;
        private bool _completed;
        private bool _disposed;

        public BlockingPcmStream(int capacityBytes)
        {
            _ring = new byte[Math.Max(3200, capacityBytes)];
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void WritePcm(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            lock (_sync)
            {
                if (_completed || _disposed) return;
                ReadOnlySpan<byte> src = data.Length >= _ring.Length
                    ? data.Slice(data.Length - _ring.Length)
                    : data;

                int overflow = (_count + src.Length) - _ring.Length;
                if (overflow > 0)
                {
                    _head = (_head + overflow) % _ring.Length;
                    _count -= overflow;
                }

                int first = Math.Min(src.Length, _ring.Length - _tail);
                src.Slice(0, first).CopyTo(_ring.AsSpan(_tail, first));
                int second = src.Length - first;
                if (second > 0)
                {
                    src.Slice(first, second).CopyTo(_ring.AsSpan(0, second));
                }
                _tail = (_tail + src.Length) % _ring.Length;
                _count += src.Length;
                _dataAvailable.Set();
            }
        }

        public void WriteSilence(int byteCount)
        {
            if (byteCount <= 0) return;
            WritePcm(new byte[Math.Min(byteCount, _ring.Length)]);
        }

        public void Clear()
        {
            lock (_sync)
            {
                _head = 0;
                _tail = 0;
                _count = 0;
                Array.Clear(_ring);
                if (!_completed) _dataAvailable.Reset();
            }
        }

        public void Complete()
        {
            lock (_sync)
            {
                _completed = true;
                if (!_disposed) _dataAvailable.Set();
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return 0;
            while (true)
            {
                lock (_sync)
                {
                    if (_count > 0)
                    {
                        int toRead = Math.Min(count, _count);
                        int first = Math.Min(toRead, _ring.Length - _head);
                        Array.Copy(_ring, _head, buffer, offset, first);
                        int second = toRead - first;
                        if (second > 0)
                        {
                            Array.Copy(_ring, 0, buffer, offset + first, second);
                        }
                        _head = (_head + toRead) % _ring.Length;
                        _count -= toRead;
                        if (_count == 0 && !_completed) _dataAvailable.Reset();
                        return toRead;
                    }
                    if (_completed || _disposed) return 0;
                }

                try
                {
                    _dataAvailable.Wait(100);
                }
                catch (ObjectDisposedException)
                {
                    return 0;
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WritePcm(buffer.AsSpan(offset, count));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_sync)
                {
                    if (_disposed) return;
                    _disposed = true;
                    _completed = true;
                }
                try { _dataAvailable.Set(); } catch { }
                try { _dataAvailable.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
