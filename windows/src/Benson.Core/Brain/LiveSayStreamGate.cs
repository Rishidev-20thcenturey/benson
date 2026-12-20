using System.Diagnostics;

namespace Benson.Core.Brain;

/// <summary>
/// Thread-safe accumulator and anti-flicker throttle for live streamed <c>say</c> deltas from SSE tool calls.
/// Holds back short acknowledgement prefixes until <see cref="OrchestratorHelpers.ShouldPublishStreamingSay"/>
/// passes, blocks permanently once a non-annotate action streams in, and throttles UI snapshots to ~28 Hz.
/// </summary>
public sealed class LiveSayStreamGate
{
    private const long MinEmitIntervalMs = 35;

    private readonly object _lock = new();
    private string _buffer = string.Empty;
    private bool _blocked;
    private bool _published;
    private long _lastEmitTimestamp;

    public LiveSayStreamGate(bool initiallyAllowed)
    {
        _blocked = !initiallyAllowed;
    }

    public void Block()
    {
        lock (_lock) _blocked = true;
    }

    public bool IsBlocked
    {
        get { lock (_lock) return _blocked; }
    }

    public bool DidPublish
    {
        get { lock (_lock) return _published; }
    }

    public string CurrentText
    {
        get { lock (_lock) return _buffer; }
    }

    /// <summary>
    /// Appends a decoded <c>say</c> delta and returns the full text snapshot to render when it passes
    /// the anti-flicker gate and 35 ms UI throttle, or <see langword="null"/> otherwise.
    /// </summary>
    public string? Append(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
            return null;

        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (_blocked) return null;
            _buffer += delta;
            if (!_published)
            {
                if (!OrchestratorHelpers.ShouldPublishStreamingSay(_buffer))
                    return null;
                _published = true;
                _lastEmitTimestamp = now;
                return _buffer;
            }
            if (Stopwatch.GetElapsedTime(_lastEmitTimestamp, now).TotalMilliseconds < MinEmitIntervalMs)
                return null;
            _lastEmitTimestamp = now;
            return _buffer;
        }
    }
}
