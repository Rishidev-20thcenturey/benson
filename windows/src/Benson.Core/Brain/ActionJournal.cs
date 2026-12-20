using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.State;

namespace Benson.Core.Brain;

public enum ReversibleEntryKind
{
    SwitchedFromApp,
    OpenedUrl,
    TypedText,
    ReplacedSelection,
    ModifiedClipboard
}

public sealed record ReversibleEntry(
    ReversibleEntryKind Kind,
    string? ProcessOrBundle = null,
    string? AppName = null,
    IntPtr WindowHandle = default,
    string? Url = null,
    int CharCount = 0,
    string? PreviousClipboard = null)
{
    public static ReversibleEntry SwitchedFromApp(string processOrBundle, string appName, IntPtr hwnd = default) =>
        new(ReversibleEntryKind.SwitchedFromApp, ProcessOrBundle: processOrBundle, AppName: appName, WindowHandle: hwnd);
    public static ReversibleEntry OpenedUrl(string url) => new(ReversibleEntryKind.OpenedUrl, Url: url);
    public static ReversibleEntry TypedText(int charCount, string? processOrBundle = null, string? appName = null, IntPtr hwnd = default) =>
        new(ReversibleEntryKind.TypedText, ProcessOrBundle: processOrBundle, AppName: appName, WindowHandle: hwnd, CharCount: charCount);
    public static ReversibleEntry ReplacedSelection(int charCount, string? processOrBundle = null, string? appName = null, IntPtr hwnd = default) =>
        new(ReversibleEntryKind.ReplacedSelection, ProcessOrBundle: processOrBundle, AppName: appName, WindowHandle: hwnd, CharCount: charCount);
    public static ReversibleEntry ModifiedClipboard(string? previous) => new(ReversibleEntryKind.ModifiedClipboard, PreviousClipboard: previous);
}

public sealed record TaskSnapshot(string Command, IReadOnlyList<ReversibleEntry> Entries, DateTimeOffset FinishedAt);

public sealed class ActionJournal
{
    public const string CompactionHeader = "COMPACTED EARLIER SESSION MEMORY (historical log only):";
    /// <summary>Every user command survives compaction (newest kept up to this cap).</summary>
    public const int CompactionMaxCommandLines = 10;
    /// <summary>Most recent <c>Ran:</c> / <c>Replied:</c> notes kept alongside commands.</summary>
    public const int CompactionMaxOtherLines = 14;

    private readonly object _lock = new();
    private string? _currentCommand;
    private readonly List<ReversibleEntry> _currentEntries = [];
    private readonly List<string> _currentProgressNotes = [];
    public TaskSnapshot? LastCompletedTask { get; private set; }

    public void BeginTask(string command, string? priorProcessOrBundle, string? priorAppName, IntPtr priorHwnd = default)
    {
        lock (_lock)
        {
            _currentCommand = command;
            _currentEntries.Clear();
            _currentProgressNotes.Clear();
            if (!string.IsNullOrEmpty(priorProcessOrBundle) &&
                !PrivacyAppPolicy.IsSystemSecurityOrSelf(priorProcessOrBundle))
            {
                _currentEntries.Add(ReversibleEntry.SwitchedFromApp(priorProcessOrBundle, priorAppName ?? string.Empty, priorHwnd));
            }
        }
    }

    public void Record(ReversibleEntry entry)
    {
        lock (_lock)
        {
            if (_currentCommand is null) return;
            if (entry.Kind == ReversibleEntryKind.SwitchedFromApp &&
                _currentEntries.Any(e => e.Kind == ReversibleEntryKind.SwitchedFromApp))
                return;
            _currentEntries.Add(entry);
        }
    }

    /// <summary>
    /// Records a model-reported progress note for the active task (redacted and cleaned).
    /// </summary>
    public string RecordProgress(string? rawProgress, bool redactSecrets = true)
    {
        var cleaned = TurnBudgetPolicy.CleanedProgress(
            redactSecrets ? PrivacyRedactor.RedactText(rawProgress) : rawProgress);
        if (cleaned.Length == 0)
            return string.Empty;

        lock (_lock)
        {
            if (_currentCommand is not null)
                _currentProgressNotes.Add(cleaned);
        }
        return cleaned;
    }

    public IReadOnlyList<string> CurrentProgressNotes
    {
        get { lock (_lock) return [.. _currentProgressNotes]; }
    }

    public string? LastProgressNote
    {
        get { lock (_lock) return _currentProgressNotes.Count > 0 ? _currentProgressNotes[^1] : null; }
    }

    public string? FinishTask()
    {
        lock (_lock)
        {
            var cmd = _currentCommand;
            var entries = _currentEntries.ToList();
            _currentCommand = null;
            _currentEntries.Clear();
            _currentProgressNotes.Clear();
            if (cmd is null || !entries.Any(e => e.Kind != ReversibleEntryKind.SwitchedFromApp))
                return null;
            LastCompletedTask = new TaskSnapshot(cmd, entries, DateTimeOffset.UtcNow);
            return Summarize(entries);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _currentCommand = null;
            _currentEntries.Clear();
            _currentProgressNotes.Clear();
            LastCompletedTask = null;
        }
    }

    /// <summary>
    /// Builds the pinned <c>USER GOAL:</c> line injected on turns &gt;= 2 so long tasks never lose their goal.
    /// </summary>
    public static string? PinnedGoalLine(string? goal, int maxLength = 480)
    {
        if (string.IsNullOrWhiteSpace(goal))
            return null;

        var parts = goal
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0);
        var flat = string.Join(" ; ", parts);
        if (flat.Length == 0)
            return null;

        var capped = flat.Length > maxLength ? flat[..maxLength] + "..." : flat;
        return $"USER GOAL: {capped}";
    }

    /// <summary>
    /// Builds the session compaction digest for compacted turns. Preserves <see cref="CompactionHeader"/>,
    /// carries earlier digests forward line by line, keeps up to <see cref="CompactionMaxCommandLines"/> newest
    /// <c>USER COMMAND:</c> lines and <see cref="CompactionMaxOtherLines"/> newest <c>Ran:</c>/<c>Replied:</c> lines
    /// (including <c>Progress:</c> suffixes). Only inspects line 0 of each message so forged headers inside
    /// untrusted payloads can never leak into the digest.
    /// </summary>
    public static string CompactedSummaryText(IReadOnlyList<ConversationMessage> head)
    {
        var entries = new List<(string Line, bool IsCommand)>();
        if (head is not null)
        {
            foreach (var m in head)
            {
                var text = m.Text ?? string.Empty;
                int nl = text.IndexOfAny(['\r', '\n']);
                var firstLine = nl >= 0 ? text[..nl] : text;

                if (m.Role == ConversationRole.User && string.Equals(firstLine, CompactionHeader, StringComparison.Ordinal))
                {
                    foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
                    {
                        if (!rawLine.StartsWith("- [", StringComparison.Ordinal))
                            continue;
                        entries.Add((rawLine, rawLine.StartsWith("- [user] USER COMMAND:", StringComparison.Ordinal)));
                    }
                    continue;
                }

                if (m.Role == ConversationRole.User && firstLine.StartsWith("USER COMMAND:", StringComparison.Ordinal))
                {
                    var clipped = firstLine.Length <= 200 ? firstLine : firstLine[..200];
                    entries.Add(($"- [user] {clipped}", true));
                }
                else if (m.Role == ConversationRole.Assistant &&
                         (firstLine.StartsWith("Replied:", StringComparison.Ordinal) ||
                          firstLine.StartsWith("Ran:", StringComparison.Ordinal)))
                {
                    var clipped = firstLine.Length <= 240 ? firstLine : firstLine[..240];
                    entries.Add(($"- [assistant] {clipped}", false));
                }
                else if (m.Role == ConversationRole.Assistant)
                {
                    entries.Add(("- [assistant] Turn observation.", false));
                }
            }
        }

        int commandCount = entries.Count(e => e.IsCommand);
        int otherCount = entries.Count - commandCount;
        int commandsToDrop = Math.Max(0, commandCount - CompactionMaxCommandLines);
        int othersToDrop = Math.Max(0, otherCount - CompactionMaxOtherLines);

        var lines = new List<string> { CompactionHeader };
        foreach (var entry in entries)
        {
            if (entry.IsCommand)
            {
                if (commandsToDrop > 0) { commandsToDrop--; continue; }
            }
            else
            {
                if (othersToDrop > 0) { othersToDrop--; continue; }
            }
            lines.Add(entry.Line);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Compacts long session history using <see cref="CompactedSummaryText"/> and prunes old screenshots.
    /// </summary>
    public static List<ConversationMessage> PruneAndCompact(
        IReadOnlyList<ConversationMessage> messages,
        int maxScreenshots,
        int maxMessagesBeforeCompact = 24)
    {
        var msgs = messages.Select(m => m.Clone()).ToList();
        int keepCount = Math.Max(3, maxScreenshots);
        bool didCompact = false;

        if (msgs.Count > maxMessagesBeforeCompact)
        {
            didCompact = true;
            int keepTail = Math.Max(8, keepCount * 2);
            int splitCount = Math.Max(0, msgs.Count - keepTail);
            var head = msgs.Take(splitCount).ToList();
            var tail = msgs.Skip(splitCount).ToList();

            var digestText = CompactedSummaryText(head);
            var summaryMsg = new ConversationMessage(ConversationRole.User, digestText);
            msgs = [summaryMsg, .. tail];
        }

        int totalShots = msgs.Count(m => m.HasImage);
        if (didCompact || totalShots > Math.Max(keepCount * 2, 8))
        {
            int seen = 0;
            for (int i = msgs.Count - 1; i >= 0; i--)
            {
                if (msgs[i].HasImage)
                {
                    seen++;
                    if (seen > keepCount) msgs[i].ClearImage();
                }
            }
        }

        return msgs;
    }

    public static string Summarize(IReadOnlyList<ReversibleEntry> entries)
    {
        var parts = new List<string>();
        int urls = entries.Count(e => e.Kind == ReversibleEntryKind.OpenedUrl);
        int typed = entries.Where(e => e.Kind is ReversibleEntryKind.TypedText or ReversibleEntryKind.ReplacedSelection)
            .Sum(e => e.CharCount);
        bool clip = entries.Any(e => e.Kind == ReversibleEntryKind.ModifiedClipboard);
        if (urls > 0) parts.Add($"{urls} tab{(urls == 1 ? "" : "s")}");
        if (typed > 0) parts.Add("typed text");
        if (clip) parts.Add("clipboard");
        return parts.Count == 0 ? "last action" : string.Join(", ", parts);
    }

    public static List<string> RewindPlan(IReadOnlyList<ReversibleEntry> entries)
    {
        var steps = new List<string>();
        string? priorApp = null;
        bool restoredClipboard = false;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var e = entries[i];
            switch (e.Kind)
            {
                case ReversibleEntryKind.OpenedUrl:
                    steps.Add($"close_tab:{e.Url}");
                    break;
                case ReversibleEntryKind.TypedText:
                case ReversibleEntryKind.ReplacedSelection:
                    steps.Add("ctrl_z");
                    break;
                case ReversibleEntryKind.ModifiedClipboard:
                    if (!restoredClipboard)
                    {
                        restoredClipboard = true;
                        steps.Add($"restore_clipboard:{(e.PreviousClipboard is null ? string.Empty : PrivacyRedactor.RedactText(e.PreviousClipboard))}");
                    }
                    break;
                case ReversibleEntryKind.SwitchedFromApp:
                    priorApp = e.ProcessOrBundle;
                    break;
            }
        }
        if (priorApp is not null) steps.Add($"activate_app:{priorApp}");
        return steps;
    }

    public async Task<string> RewindLastTaskAsync(
        AppState appState,
        ISystemToolsEngine tools,
        IInputInjector input,
        IAccessibilityEngine accessibility,
        bool allowScriptReuse,
        int? cdpPort)
    {
        TaskSnapshot? snap;
        lock (_lock)
        {
            snap = LastCompletedTask;
            LastCompletedTask = null;
        }
        if (snap is null) return "Nothing recent to undo.";
        appState.CanUndoLastTask = false;

        var undone = new List<string>();
        ReversibleEntry? priorApp = null;
        bool restoredClipboard = false;

        for (int i = snap.Entries.Count - 1; i >= 0; i--)
        {
            var e = snap.Entries[i];
            switch (e.Kind)
            {
                case ReversibleEntryKind.OpenedUrl when !string.IsNullOrEmpty(e.Url):
                {
                    var res = await tools.CloseBrowserTabAsync(e.Url, allowScriptReuse, cdpPort).ConfigureAwait(false);
                    if (res.Ok) undone.Add("closed tab");
                    break;
                }
                case ReversibleEntryKind.TypedText:
                case ReversibleEntryKind.ReplacedSelection:
                {
                    if (!string.IsNullOrEmpty(e.ProcessOrBundle) || e.WindowHandle != IntPtr.Zero)
                    {
                        if (!string.IsNullOrEmpty(e.ProcessOrBundle) &&
                            PrivacyAppPolicy.IsSystemSecurityOrSelf(e.ProcessOrBundle))
                        {
                            break;
                        }
                        var front = accessibility.GetFrontmostApp();
                        bool sameWindow = e.WindowHandle != IntPtr.Zero && front.MainWindowHandle == e.WindowHandle;
                        bool sameProc = e.WindowHandle == IntPtr.Zero &&
                                        !string.IsNullOrEmpty(e.ProcessOrBundle) &&
                                        string.Equals(
                                            PrivacyAppPolicy.NormalizeProcessName(front.ProcessName),
                                            PrivacyAppPolicy.NormalizeProcessName(e.ProcessOrBundle),
                                            StringComparison.OrdinalIgnoreCase);
                        if (!sameWindow && !sameProc)
                        {
                            accessibility.ActivateWindow(e.WindowHandle, e.ProcessOrBundle);
                            await Task.Delay(80).ConfigureAwait(false);
                        }
                    }
                    await Task.Run(() => input.PressHotkey(["ctrl", "z"])).ConfigureAwait(false);
                    await Task.Delay(60).ConfigureAwait(false);
                    undone.Add("reverted typing");
                    break;
                }
                case ReversibleEntryKind.ModifiedClipboard:
                {
                    if (!restoredClipboard)
                    {
                        restoredClipboard = true;
                        if (e.PreviousClipboard is not null)
                        {
                            tools.SetClipboard(e.PreviousClipboard);
                            undone.Add("restored clipboard");
                        }
                    }
                    break;
                }
                case ReversibleEntryKind.SwitchedFromApp:
                    priorApp = e;
                    break;
            }
        }

        if (priorApp is not null)
        {
            accessibility.ActivateWindow(priorApp.WindowHandle, priorApp.ProcessOrBundle);
            var label = string.IsNullOrWhiteSpace(priorApp.AppName) ? "previous app" : priorApp.AppName;
            undone.Add($"restored {label}");
        }

        if (undone.Count == 0) return "Rewound previous step.";
        return "Undid: " + string.Join(", ", undone.Distinct(StringComparer.Ordinal)) + ".";
    }
}
