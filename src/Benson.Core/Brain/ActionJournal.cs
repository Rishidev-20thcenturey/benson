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
    private readonly object _lock = new();
    private string? _currentCommand;
    private readonly List<ReversibleEntry> _currentEntries = [];
    public TaskSnapshot? LastCompletedTask { get; private set; }

    public void BeginTask(string command, string? priorProcessOrBundle, string? priorAppName, IntPtr priorHwnd = default)
    {
        lock (_lock)
        {
            _currentCommand = command;
            _currentEntries.Clear();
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

    public string? FinishTask()
    {
        lock (_lock)
        {
            var cmd = _currentCommand;
            var entries = _currentEntries.ToList();
            _currentCommand = null;
            _currentEntries.Clear();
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
            LastCompletedTask = null;
        }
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
