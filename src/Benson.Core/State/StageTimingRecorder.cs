using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Benson.Core.Models;

namespace Benson.Core.State;

/// <summary>
/// One voice or typed turn, timed stage by stage in milliseconds after speech ended (or Return was pressed).
/// Never stores spoken text.
/// </summary>
public sealed record VoiceTurnTiming(
    int Id,
    DateTimeOffset EndedSpeakingAt,
    string Source,
    int WordCount,
    string? SttBackend = null,
    int? CommitMs = null,
    int? SttDoneMs = null,
    int? DispatchMs = null,
    int? FirstTokenMs = null,
    int? FirstActionMs = null,
    int? DoneMs = null);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TimingStage
{
    Commit,
    SttDone,
    Dispatch,
    FirstToken,
    FirstAction,
    Done
}

/// <summary>
/// Thread-safe per-stage latency recorder (endpoint commit, STT done, dispatch, first token, first action, done)
/// with rolling history, summary formatting, percentile computation, and optional JSONL persistence.
/// </summary>
public sealed class StageTimingRecorder
{
    public static StageTimingRecorder Shared { get; } = new(
        Path.Combine(BensonPaths.LogsDirectory, "stage-timings.jsonl"));

    public const int MaxHistory = 50;
    private const int MaxPersistedLines = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _lock = new();
    private readonly object _persistLock = new();
    private readonly string? _persistPath;
    private readonly Func<double> _nowSeconds;

    private int _nextId = 1;
    private VoiceTurnTiming? _active;
    private double _activeStartSeconds;
    private readonly List<VoiceTurnTiming> _history = [];

    public StageTimingRecorder(string? persistPath = null, Func<double>? nowSeconds = null)
    {
        _persistPath = string.IsNullOrWhiteSpace(persistPath) ? null : persistPath;
        _nowSeconds = nowSeconds ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    /// <summary>
    /// Starts timing a turn. <paramref name="silenceMsAlreadyElapsed"/> backdates the start to when speech actually ended.
    /// </summary>
    public void BeginTurn(string source, int wordCount, int silenceMsAlreadyElapsed = 0)
    {
        double t = _nowSeconds();
        double back = Math.Max(0, silenceMsAlreadyElapsed) / 1000.0;
        lock (_lock)
        {
            int id = _nextId++;
            _activeStartSeconds = t - back;
            _active = new VoiceTurnTiming(
                Id: id,
                EndedSpeakingAt: DateTimeOffset.UtcNow.AddSeconds(-back),
                Source: source ?? string.Empty,
                WordCount: Math.Max(0, wordCount));
        }
    }

    /// <summary>
    /// Records the first occurrence of <paramref name="stage"/> for the active turn; later marks of the same stage are ignored.
    /// </summary>
    public void Mark(TimingStage stage, string? backend = null, int? wordCount = null)
    {
        double t = _nowSeconds();
        lock (_lock)
        {
            if (_active is null)
                return;

            var turn = _active;
            int ms = Math.Max(0, (int)Math.Round((t - _activeStartSeconds) * 1000.0, MidpointRounding.AwayFromZero));

            turn = stage switch
            {
                TimingStage.Commit when turn.CommitMs is null => turn with { CommitMs = ms },
                TimingStage.SttDone when turn.SttDoneMs is null => turn with { SttDoneMs = ms },
                TimingStage.Dispatch when turn.DispatchMs is null => turn with { DispatchMs = ms },
                TimingStage.FirstToken when turn.DispatchMs.HasValue && turn.FirstTokenMs is null => turn with { FirstTokenMs = ms },
                TimingStage.FirstAction when turn.DispatchMs.HasValue && turn.FirstActionMs is null => turn with { FirstActionMs = ms },
                TimingStage.Done when turn.DispatchMs.HasValue && turn.DoneMs is null => turn with { DoneMs = ms },
                _ => turn
            };

            if (!string.IsNullOrEmpty(backend) && turn.SttBackend is null)
                turn = turn with { SttBackend = backend };
            if (wordCount.HasValue)
                turn = turn with { WordCount = Math.Max(0, wordCount.Value) };

            _active = turn;
        }
    }

    public bool HasDispatchedTurn
    {
        get { lock (_lock) return _active?.DispatchMs is not null; }
    }

    public void DiscardActiveTurn()
    {
        lock (_lock) _active = null;
    }

    /// <summary>
    /// Marks the active turn done, appends it to history, optionally persists it, and returns it.
    /// </summary>
    public VoiceTurnTiming? FinishTurn()
    {
        Mark(TimingStage.Done);
        VoiceTurnTiming? finished;
        lock (_lock)
        {
            if (_active is null || _active.DoneMs is null)
                return null;

            finished = _active;
            _active = null;
            _history.Add(finished);
            if (_history.Count > MaxHistory)
                _history.RemoveRange(0, _history.Count - MaxHistory);
        }

        if (_persistPath is not null)
        {
            var captured = finished;
            _ = Task.Run(() => Persist(captured));
        }

        return finished;
    }

    public IReadOnlyList<VoiceTurnTiming> Recent(int limit = MaxHistory)
    {
        lock (_lock)
        {
            int count = Math.Clamp(limit, 0, _history.Count);
            if (count == 0) return [];
            return _history.GetRange(_history.Count - count, count);
        }
    }

    public VoiceTurnTiming? Latest
    {
        get { lock (_lock) return _history.Count > 0 ? _history[^1] : null; }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _active = null;
            _history.Clear();
        }
    }

    // MARK: - Formatting & percentiles

    private static string FormatMs(int? ms)
    {
        if (ms is not { } v)
            return "n/a";
        return v >= 1000
            ? string.Format(CultureInfo.InvariantCulture, "{0:F1} s", v / 1000.0)
            : $"{v} ms";
    }

    /// <summary>
    /// Formats one compact latency summary line:
    /// <c>wake 5w: commit 460 ms, STT 560 ms (Parakeet), first token 1.0 s, first action 1.2 s, done 2.4 s</c>.
    /// </summary>
    public static string SummaryLine(VoiceTurnTiming t)
    {
        var parts = new List<string>(5);
        if (!string.Equals(t.Source, "typed", StringComparison.Ordinal))
        {
            parts.Add($"commit {FormatMs(t.CommitMs)}");
            string backend = !string.IsNullOrEmpty(t.SttBackend) ? $" ({t.SttBackend})" : string.Empty;
            parts.Add($"STT {FormatMs(t.SttDoneMs)}{backend}");
        }
        if (t.FirstTokenMs.HasValue)
            parts.Add($"first token {FormatMs(t.FirstTokenMs)}");
        if (t.FirstActionMs.HasValue)
            parts.Add($"first action {FormatMs(t.FirstActionMs)}");
        parts.Add($"done {FormatMs(t.DoneMs)}");
        return $"{t.Source} {t.WordCount}w: {string.Join(", ", parts)}";
    }

    /// <summary>
    /// Median (p50) and 95th percentile (p95) in milliseconds for <paramref name="stage"/> across <paramref name="turns"/>.
    /// </summary>
    public static (int P50, int P95)? Percentiles(IReadOnlyList<VoiceTurnTiming> turns, TimingStage stage)
    {
        if (turns is null || turns.Count == 0)
            return null;

        var values = new List<int>(turns.Count);
        foreach (var t in turns)
        {
            int? val = stage switch
            {
                TimingStage.Commit => t.CommitMs,
                TimingStage.SttDone => t.SttDoneMs,
                TimingStage.Dispatch => t.DispatchMs,
                TimingStage.FirstToken => t.FirstTokenMs,
                TimingStage.FirstAction => t.FirstActionMs,
                TimingStage.Done => t.DoneMs,
                _ => null
            };
            if (val.HasValue)
                values.Add(val.Value);
        }

        if (values.Count == 0)
            return null;

        values.Sort();
        int Pick(double q)
        {
            int idx = Math.Clamp((int)Math.Round((values.Count - 1) * q, MidpointRounding.AwayFromZero), 0, values.Count - 1);
            return values[idx];
        }
        return (Pick(0.5), Pick(0.95));
    }

    private void Persist(VoiceTurnTiming turn)
    {
        if (_persistPath is null)
            return;

        lock (_persistLock)
        {
            string? tmp = null;
            try
            {
                var fi = new FileInfo(_persistPath);
                if (fi.LinkTarget is not null || (fi.Exists && (fi.Attributes & FileAttributes.ReparsePoint) != 0))
                    return;

                var dir = Path.GetDirectoryName(_persistPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var lines = new List<string>();
                if (File.Exists(_persistPath))
                {
                    foreach (var line in File.ReadAllLines(_persistPath, Encoding.UTF8))
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                            lines.Add(line);
                    }
                }
                lines.Add(JsonSerializer.Serialize(turn, JsonOptions));
                if (lines.Count > MaxPersistedLines)
                    lines.RemoveRange(0, lines.Count - MaxPersistedLines);

                var content = string.Join("\n", lines) + "\n";
                var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
                tmp = $"{_persistPath}.{Guid.NewGuid():N}.tmp";

                var opts = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                    opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                using (var fs = new FileStream(tmp, opts))
                {
                    fs.Write(bytes, 0, bytes.Length);
                }

                File.Move(tmp, _persistPath, overwrite: true);
                tmp = null;
            }
            catch
            {
                // Non-fatal diagnostics persistence error.
            }
            finally
            {
                if (tmp is not null)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }
    }
}
