using System.Globalization;
using System.Text;
using System.Text.Json;
using Benson.Core.Models;

namespace Benson.Core.Brain;

/// <summary>
/// One command or reminder waiting for its scheduled wall-clock time.
/// <see cref="FromUntrustedPlan"/> propagates prompt-injection taint across persistence and firing.
/// </summary>
public sealed record ScheduledItem(
    Guid Id,
    string Label,
    string Command,
    DateTimeOffset FireAt,
    bool FromUntrustedPlan = true);

public enum ScheduleError
{
    TooMany,
    NoTime,
    TooSoonOrTooFar
}

public sealed record ScheduleFireDateResult(DateTimeOffset? FireAt, ScheduleError? Error)
{
    public bool Ok => FireAt.HasValue && Error is null;
}

public sealed record ScheduleAddResult(ScheduledItem? Item, ScheduleError? Error)
{
    public bool Ok => Item is not null && Error is null;
}

/// <summary>
/// Local time-based triggers (reminders and delayed commands):
/// - Persisted atomically to <c>%LOCALAPPDATA%\Benson\schedules.json</c> (optional/injectable path for tests)
/// - Wall-clock wake-safe polling in short chunks (&lt;= 5 s) comparing <c>DateTimeOffset.UtcNow &gt;= item.FireAt</c>
/// - Untrusted-plan taint propagation via <see cref="ScheduledItem.FromUntrustedPlan"/>
/// - Natural-time parsing with &lt;5 s ahead clock-time clamping and strict <see cref="CommandAsksForLater"/> gating
/// </summary>
public sealed class LocalScheduler : IDisposable
{
    public const int MaxPending = 8;
    public const double MinDelaySeconds = 5.0;
    public const double MaxDelaySeconds = 24.0 * 60.0 * 60.0;
    public const double MaxPollChunkSeconds = 5.0;

    public static string DefaultStoragePath => Path.Combine(BensonPaths.DataDirectory, "schedules.json");

    public static LocalScheduler Shared { get; } = new(DefaultStoragePath);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class PendingEntry
    {
        public required ScheduledItem Item { get; init; }
        public Action<ScheduledItem>? OnFire { get; init; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<Guid, PendingEntry> _pending = new();
    private readonly string? _storagePath;
    private readonly Func<DateTimeOffset> _utcNow;
    private CancellationTokenSource? _driverCts;
    private bool _disposed;

    /// <summary>
    /// Raised whenever any scheduled item fires (useful for persisted items loaded on app launch).
    /// </summary>
    public event Action<ScheduledItem>? ItemFired;

    /// <summary>
    /// Creates a scheduler. Pass <c>null</c> for <paramref name="storagePath"/> for pure in-memory use (e.g. unit tests),
    /// or pass <see cref="DefaultStoragePath"/> / a custom file path for atomic JSON persistence.
    /// </summary>
    public LocalScheduler(string? storagePath = null, Func<DateTimeOffset>? utcNow = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (_storagePath is not null)
        {
            LoadPersisted();
            if (_pending.Count > 0)
                RescheduleDriverLocked();
        }
    }

    public IReadOnlyList<ScheduledItem> Items
    {
        get
        {
            lock (_lock)
            {
                return _pending.Values
                    .Select(e => e.Item)
                    .OrderBy(i => i.FireAt)
                    .ToList();
            }
        }
    }

    // MARK: - Pure time resolution

    /// <summary>
    /// Parses "17:30", "5:30pm", "5 PM", "5 p.m.", or "0900" as the next occurrence of that local clock time.
    /// Clock times less than <see cref="MinDelaySeconds"/> ahead clamp to <c>now + MinDelaySeconds</c> instead
    /// of wrapping to tomorrow and failing the 24-hour ceiling.
    /// </summary>
    public static DateTimeOffset? NextOccurrence(
        string? raw,
        DateTimeOffset now,
        TimeZoneInfo? timeZone = null)
    {
        var text = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0)
            return null;

        string? meridiem = null;
        string[] markers = ["a.m.", "p.m.", "am", "pm"];
        foreach (var marker in markers)
        {
            if (text.EndsWith(marker, StringComparison.Ordinal))
            {
                meridiem = marker[0] == 'a' ? "am" : "pm";
                text = text[..^marker.Length].Trim();
                break;
            }
        }

        int? hour = null;
        int minute = 0;

        if (text.Contains(':'))
        {
            var parts = text.Split(':');
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m))
            {
                return null;
            }
            hour = h;
            minute = m;
        }
        else if (text.Length == 4 && meridiem is null && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int packed))
        {
            hour = packed / 100;
            minute = packed % 100;
        }
        else if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int hOnly))
        {
            hour = hOnly;
        }

        if (hour is not { } parsedHour || minute is < 0 or > 59)
            return null;

        if (meridiem is not null)
        {
            if (parsedHour is < 1 or > 12)
                return null;
            parsedHour = meridiem == "am"
                ? (parsedHour == 12 ? 0 : parsedHour)
                : (parsedHour == 12 ? 12 : parsedHour + 12);
        }

        if (parsedHour is < 0 or > 23)
            return null;

        var tz = timeZone ?? TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now, tz);
        var today = BuildLocalDateTimeOffset(localNow.Year, localNow.Month, localNow.Day, parsedHour, minute, tz);
        double delta = (today - now).TotalSeconds;
        if (delta >= MinDelaySeconds)
            return today;
        if (delta > 0)
            return now.AddSeconds(MinDelaySeconds);

        var nextDay = localNow.Date.AddDays(1);
        return BuildLocalDateTimeOffset(nextDay.Year, nextDay.Month, nextDay.Day, parsedHour, minute, tz);
    }

    private static DateTimeOffset BuildLocalDateTimeOffset(int year, int month, int day, int hour, int minute, TimeZoneInfo tz)
    {
        var wall = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        var offset = tz.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    public static ScheduleFireDateResult ResolveFireDate(
        DateTimeOffset now,
        int? delaySeconds,
        string? clockTime,
        TimeZoneInfo? timeZone = null)
    {
        if (delaySeconds.HasValue)
        {
            double delay = delaySeconds.Value;
            if (delay < MinDelaySeconds || delay > MaxDelaySeconds)
                return new ScheduleFireDateResult(null, ScheduleError.TooSoonOrTooFar);
            return new ScheduleFireDateResult(now.AddSeconds(delay), null);
        }

        if (!string.IsNullOrWhiteSpace(clockTime) &&
            NextOccurrence(clockTime, now, timeZone) is { } dt)
        {
            double delay = (dt - now).TotalSeconds;
            if (delay < MinDelaySeconds || delay > MaxDelaySeconds)
                return new ScheduleFireDateResult(null, ScheduleError.TooSoonOrTooFar);
            return new ScheduleFireDateResult(dt, null);
        }

        return new ScheduleFireDateResult(null, ScheduleError.NoTime);
    }

    public static string DescribeDelay(double delaySeconds)
    {
        int seconds = (int)Math.Round(delaySeconds, MidpointRounding.AwayFromZero);
        if (seconds < 90)
            return $"{seconds} seconds";
        int minutes = (int)Math.Round(delaySeconds / 60.0, MidpointRounding.AwayFromZero);
        if (minutes < 90)
            return $"{minutes} minutes";
        double hours = delaySeconds / 3600.0;
        return Math.Abs(hours - Math.Round(hours)) < 1e-9
            ? $"{(int)Math.Round(hours)} hours"
            : string.Format(CultureInfo.InvariantCulture, "{0:F1} hours", hours);
    }

    public static string DescribeDelay(TimeSpan delay) => DescribeDelay(delay.TotalSeconds);

    private static readonly string[] ExplicitLaterCues =
    [
        "remind me", "reminder", "schedule", "set a timer", "set timer", "timer for",
        "later today", "tonight", "tomorrow", "after lunch", "after dinner", "wake me",
        "at noon", "at midnight", "every day", "every morning", "every evening", "every night",
        "every hour", "every minute", "every week",
        " in an hour", " in a minute", " in a second", " in half an hour",
        " in a few minutes", " in a couple minutes", " in a couple of minutes",
        " after an hour", " after a minute", " after half an hour"
    ];

    private static readonly HashSet<string> NumberWords = new(StringComparer.Ordinal)
    {
        "a", "an", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "fifteen", "twenty", "thirty", "forty", "forty-five", "fifty", "sixty", "half"
    };

    private static readonly HashSet<string> TimeUnits = new(StringComparer.Ordinal)
    {
        "second", "seconds", "sec", "secs",
        "minute", "minutes", "min", "mins",
        "hour", "hours", "hr", "hrs"
    };

    private static readonly HashSet<string> DurationPrepositions = new(StringComparer.Ordinal)
    {
        "in", "after", "every"
    };

    private static readonly HashSet<string> NonTimeVerbsBeforeAt = new(StringComparer.Ordinal)
    {
        "look", "looking", "looked", "stare", "staring", "point", "pointing",
        "click", "clicking", "tap", "tapping", "hover", "hovering", "zoom", "zooming",
        "scroll", "scrolling", "glance", "peek", "aim", "stop", "stopped", "capped", "priced", "starts", "starting"
    };

    private static readonly HashSet<string> NonTimeWordsAfterBareHour = new(StringComparer.Ordinal)
    {
        "item", "items", "thing", "things", "people", "person", "percent", "dollars", "bucks",
        "euros", "pounds", "px", "pixels", "points", "page", "pages", "line", "lines",
        "file", "files", "result", "results", "option", "options", "tab", "tabs",
        "window", "windows", "message", "messages", "email", "emails", "photo", "photos",
        "video", "videos", "song", "songs", "second", "seconds", "minute", "minutes",
        "hour", "hours", "x", "by", "of", "out"
    };

    private static readonly HashSet<string> MeridiemTokens = new(StringComparer.Ordinal)
    {
        "am", "pm", "a.m", "p.m", "a.m.", "p.m.", "o'clock", "oclock"
    };

    private static readonly HashSet<string> ClockPrepositions = new(StringComparer.Ordinal)
    {
        "at", "by", "around", "until"
    };

    private static readonly string[] CompactDurationSuffixes =
    [
        "secs", "sec", "mins", "min", "hrs", "hr", "s", "m", "h"
    ];

    private static bool IsCompactDurationToken(string token)
    {
        foreach (var suffix in CompactDurationSuffixes)
        {
            if (token.EndsWith(suffix, StringComparison.Ordinal) && token.Length > suffix.Length)
            {
                var numPart = token[..^suffix.Length];
                if (int.TryParse(numPart, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0)
                    return true;
            }
        }
        return false;
    }

    private static bool IsExplicitClockToken(string token)
    {
        var core = token;
        bool hasMeridiem = false;
        foreach (var marker in new[] { "a.m.", "p.m.", "a.m", "p.m", "am", "pm" })
        {
            if (core.EndsWith(marker, StringComparison.Ordinal) && core.Length > marker.Length)
            {
                hasMeridiem = true;
                core = core[..^marker.Length];
                break;
            }
        }

        if (core.Contains(':'))
        {
            var parts = core.Split(':');
            if (parts.Length != 2 || parts[1].Length != 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m)
                || m is < 0 or > 59)
            {
                return false;
            }
            return hasMeridiem ? h is >= 1 and <= 12 : h is >= 0 and <= 23;
        }

        if (hasMeridiem)
            return int.TryParse(core, NumberStyles.None, CultureInfo.InvariantCulture, out int h) && h is >= 1 and <= 12;

        if (core.Length == 4 && int.TryParse(core, NumberStyles.None, CultureInfo.InvariantCulture, out int packed))
        {
            int h = packed / 100;
            int m = packed % 100;
            return h is >= 0 and <= 23 && m is >= 0 and <= 59;
        }

        return false;
    }

    private static bool IsNumberToken(string tok) =>
        NumberWords.Contains(tok)
        || (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n > 0);

    private static string TrimTokenPunctuation(string raw)
    {
        int start = 0;
        int end = raw.Length - 1;
        while (start <= end && char.IsPunctuation(raw[start]) && raw[start] is not ':' and not '\'') start++;
        while (end >= start && char.IsPunctuation(raw[end]) && raw[end] is not ':' and not '\'') end--;
        return start > end ? string.Empty : raw[start..(end + 1)];
    }

    /// <summary>
    /// True only when the user's own words ask for something later (relative duration introduced by "in"/"after"/"every",
    /// explicit scheduling phrase, or a clock time). Rejects retrospective phrases like "summarize the last 5 minutes"
    /// and non-time numbers like "look at 5 items" or "click at 500 300".
    /// </summary>
    public static bool CommandAsksForLater(string? command)
    {
        var normalized = (command ?? string.Empty).Replace('\u2019', '\'').ToLowerInvariant();
        if (normalized.Trim().Length == 0)
            return false;

        var low = " " + normalized + " ";
        foreach (var cue in ExplicitLaterCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal))
                return true;
        }

        var rawSplit = normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var tokens = new List<string>(rawSplit.Length);
        foreach (var piece in rawSplit)
        {
            var trimmed = TrimTokenPunctuation(piece);
            if (trimmed.Length > 0)
                tokens.Add(trimmed);
        }
        if (tokens.Count == 0)
            return false;

        // Relative durations MUST be introduced by a scheduling preposition ("in 5 minutes", "after 10 mins", "every 15 minutes").
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!DurationPrepositions.Contains(tokens[i]))
                continue;
            if (i + 2 < tokens.Count && IsNumberToken(tokens[i + 1]) && TimeUnits.Contains(tokens[i + 2]))
                return true;
            if (i + 1 < tokens.Count && IsCompactDurationToken(tokens[i + 1]))
                return true;
        }

        // Clock times ("at 5pm", "at 17:30", "at 7:30 am", "at 5 open my calendar") excluding non-time verbs/nouns.
        for (int i = 0; i < tokens.Count - 1; i++)
        {
            var prep = tokens[i];
            if (!ClockPrepositions.Contains(prep))
                continue;

            var prev = i > 0 ? tokens[i - 1] : string.Empty;
            if (prep == "at" && NonTimeVerbsBeforeAt.Contains(prev))
                continue;

            var next = tokens[i + 1];
            var after = i + 2 < tokens.Count ? tokens[i + 2] : null;

            if (IsExplicitClockToken(next))
                return true;

            if (int.TryParse(next, NumberStyles.None, CultureInfo.InvariantCulture, out int hour) && hour is >= 1 and <= 23)
            {
                if (after is not null && MeridiemTokens.Contains(after))
                    return true;
                if (prep == "at")
                {
                    if (after is not null && (NonTimeWordsAfterBareHour.Contains(after) || char.IsDigit(after[0])))
                        continue;
                    return true;
                }
            }
        }

        return false;
    }

    // MARK: - Scheduling & wake-safe wall-clock polling

    public ScheduleAddResult Schedule(
        string label,
        string command,
        DateTimeOffset fireAt,
        DateTimeOffset? now = null,
        bool fromUntrustedPlan = true,
        Action<ScheduledItem>? onFire = null)
    {
        var current = now ?? _utcNow();
        ScheduledItem item;
        lock (_lock)
        {
            if (_disposed)
                return new ScheduleAddResult(null, ScheduleError.NoTime);
            if (_pending.Count >= MaxPending)
                return new ScheduleAddResult(null, ScheduleError.TooMany);

            double delay = (fireAt - current).TotalSeconds;
            if (delay < MinDelaySeconds - 0.5 || delay > MaxDelaySeconds)
                return new ScheduleAddResult(null, ScheduleError.TooSoonOrTooFar);

            item = new ScheduledItem(Guid.NewGuid(), label ?? string.Empty, command ?? string.Empty, fireAt, fromUntrustedPlan);
            _pending[item.Id] = new PendingEntry { Item = item, OnFire = onFire };
            PersistLocked();
            RescheduleDriverLocked();
        }
        return new ScheduleAddResult(item, null);
    }

    /// <summary>
    /// Immediately evaluates wall-clock deadlines (call on system wake/unlock or from tests).
    /// </summary>
    public int CheckDueItemsNow(DateTimeOffset? now = null)
    {
        var current = now ?? _utcNow();
        List<PendingEntry> due;
        lock (_lock)
        {
            if (_disposed)
                return 0;
            due = CollectDueLocked(current);
            if (due.Count > 0)
                PersistLocked();
            RescheduleDriverLocked();
        }

        foreach (var entry in due)
        {
            try { entry.OnFire?.Invoke(entry.Item); } catch { }
            try { ItemFired?.Invoke(entry.Item); } catch { }
        }
        return due.Count;
    }

    /// <summary>
    /// Cancels all pending items, or only items whose label contains <paramref name="matching"/>.
    /// Returns the number of cancelled items.
    /// </summary>
    public int Cancel(string? matching = null)
    {
        var needle = (matching ?? string.Empty).Trim();
        int cancelled = 0;
        lock (_lock)
        {
            var toRemove = new List<Guid>();
            foreach (var (id, entry) in _pending)
            {
                if (needle.Length == 0 || entry.Item.Label.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    toRemove.Add(id);
            }
            foreach (var id in toRemove)
            {
                _pending.Remove(id);
                cancelled++;
            }
            if (cancelled > 0)
                PersistLocked();
            RescheduleDriverLocked();
        }
        return cancelled;
    }

    private List<PendingEntry> CollectDueLocked(DateTimeOffset now)
    {
        var due = new List<PendingEntry>();
        foreach (var entry in _pending.Values)
        {
            if (now >= entry.Item.FireAt)
                due.Add(entry);
        }
        if (due.Count == 0)
            return due;

        due.Sort(static (a, b) => a.Item.FireAt.CompareTo(b.Item.FireAt));
        foreach (var entry in due)
            _pending.Remove(entry.Item.Id);
        return due;
    }

    private void RescheduleDriverLocked()
    {
        CancelDriverLocked();
        if (_disposed || _pending.Count == 0)
            return;

        var cts = new CancellationTokenSource();
        _driverCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    List<PendingEntry> due;
                    double chunkSeconds;
                    lock (_lock)
                    {
                        if (_disposed || _pending.Count == 0)
                        {
                            if (ReferenceEquals(_driverCts, cts))
                                _driverCts = null;
                            return;
                        }

                        var now = _utcNow();
                        due = CollectDueLocked(now);
                        if (due.Count > 0)
                            PersistLocked();

                        if (_pending.Count == 0)
                        {
                            chunkSeconds = -1;
                            if (ReferenceEquals(_driverCts, cts))
                                _driverCts = null;
                        }
                        else
                        {
                            var nextFireAt = _pending.Values.Min(e => e.Item.FireAt);
                            double remaining = (nextFireAt - _utcNow()).TotalSeconds;
                            chunkSeconds = remaining <= 0
                                ? 0
                                : Math.Max(0.05, Math.Min(remaining, MaxPollChunkSeconds));
                        }
                    }

                    foreach (var entry in due)
                    {
                        try { entry.OnFire?.Invoke(entry.Item); } catch { }
                        try { ItemFired?.Invoke(entry.Item); } catch { }
                    }

                    if (chunkSeconds < 0)
                        return;
                    if (chunkSeconds == 0)
                        continue;

                    await Task.Delay(TimeSpan.FromSeconds(chunkSeconds), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_driverCts, cts))
                        _driverCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
        }, token);
    }

    private void CancelDriverLocked()
    {
        var old = _driverCts;
        _driverCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    // MARK: - Persistence

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.LinkTarget is not null || (fi.Exists && (fi.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        catch
        {
            return true;
        }
    }

    private void LoadPersisted()
    {
        if (_storagePath is null || !File.Exists(_storagePath) || IsReparsePoint(_storagePath))
            return;

        try
        {
            var json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<ScheduledItem>>(json, JsonOptions);
            if (loaded is null)
                return;

            var cutoff = _utcNow().AddHours(-24);
            foreach (var item in loaded.OrderBy(i => i.FireAt))
            {
                if (_pending.Count >= MaxPending)
                    break;
                if (item.FireAt < cutoff)
                    continue;
                var id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id;
                _pending[id] = new PendingEntry { Item = item with { Id = id }, OnFire = null };
            }
        }
        catch
        {
            // Ignore malformed persisted schedule file.
        }
    }

    private void PersistLocked()
    {
        if (_storagePath is null || IsReparsePoint(_storagePath))
            return;

        string? tmp = null;
        try
        {
            var dir = Path.GetDirectoryName(_storagePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var snapshot = _pending.Values.Select(e => e.Item).OrderBy(i => i.FireAt).ToList();
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);

            tmp = $"{_storagePath}.{Guid.NewGuid():N}.tmp";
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
                fs.Flush(flushToDisk: true);
            }

            if (IsReparsePoint(_storagePath))
                return;

            File.Move(tmp, _storagePath, overwrite: true);
            tmp = null;
        }
        catch
        {
            // Non-fatal persistence error.
        }
        finally
        {
            if (tmp is not null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            CancelDriverLocked();
            _pending.Clear();
        }
    }
}
