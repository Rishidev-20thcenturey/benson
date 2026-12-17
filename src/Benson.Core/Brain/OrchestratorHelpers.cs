using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.Vision;

namespace Benson.Core.Brain;

public static class OrchestratorHelpers
{
    public static readonly HashSet<string> CompactUtilityApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "calculator", "calc", "calculatorapp", "clock", "time", "stickynotes", "stickies", "microsoft.notes",
        "settings", "systemsettings", "system settings", "system preferences",
        "snippingtool", "snipping tool", "screenclippinghost", "screenshot",
        "soundrecorder", "voice recorder", "voice memos", "reminders",
        "taskmgr", "task manager", "activity monitor", "charmap", "notepad"
    };

    public static readonly HashSet<string> VisualFirstApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "whatsapp", "brave", "brave browser", "chrome", "google chrome", "arc", "safari",
        "slack", "discord", "figma", "photoshop", "adobe photoshop", "telegram", "messages", "notion",
        "visual studio code", "code", "vs code", "cursor", "spotify", "linear",
        "obsidian", "firefox", "msedge", "edge", "microsoft edge", "preview", "photos", "zoom", "zoom.us",
        "ms-teams", "teams", "microsoft teams", "outlook", "olk", "vivaldi", "opera"
    };

    public static readonly HashSet<string> ObserveRequiredOps = new(StringComparer.Ordinal)
    {
        "web_search", "fetch_url", "cdp_eval", "shell", "applescript", "zoom"
    };

    public static readonly HashSet<string> UntrustedContentApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "brave browser", "chrome", "google chrome", "safari", "arc", "firefox",
        "msedge", "edge", "microsoft edge", "orion", "vivaldi", "opera",
        "mail", "outlook", "olk", "thunderbird", "slack", "discord", "whatsapp", "telegram",
        "messages", "ms-teams", "teams", "preview", "notion"
    };

    public static readonly HashSet<string> ExplicitOnlySingleWordTier0 = new(StringComparer.OrdinalIgnoreCase)
    {
        "copy", "paste", "undo", "redo", "save", "enter", "return", "escape",
        "refresh", "reload", "mute", "unmute", "louder", "quieter",
        "pause", "play", "resume", "unpause", "rewind", "captions",
        "minimize", "brighter", "dimmer"
    };

    public static bool ShouldSkipSpeculativeDraft(bool hasPendingPreOpen, bool fromOpenSession, bool hasGeminiDecisionKey) =>
        hasPendingPreOpen || (fromOpenSession && hasGeminiDecisionKey);

    public static bool ShouldReadSelectionContext(string command)
    {
        var low = " " + (command ?? string.Empty).ToLowerInvariant() + " ";
        var words = SplitAlphaWords(command ?? string.Empty);
        string[] cues =
        [
            "this", "selected", "selection", "highlight", "highlighted",
            "rewrite", "translate", "summarize", "shorten", "fix",
            "proofread", "rephrase", "rename", "file", "files", "folder"
        ];
        if (cues.Any(words.Contains)) return true;
        return low.Contains("what i selected", StringComparison.Ordinal) || low.Contains("selected text", StringComparison.Ordinal);
    }

    public static bool ShouldReadClipboardContext(string command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant();
        string[] cues = ["clipboard", "what i copied", "i copied", "copied text", "copied link", "copied url", "my copy", "paste buffer"];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool LooksLikeCursorThisCommand(string text)
    {
        var low = " " + (text ?? string.Empty).ToLowerInvariant() + " ";
        string[] cues = [" under my cursor", " under my mouse", " pointing at", " right here", " click this", " click here", " what is this", " what's this", " circle this", " explain this", " highlight this"];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool ShouldStartWithVision(string command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant();
        string[] cues =
        [
            "look", "see", "screen", "screenshot", "picture", "image", "photo", "video", "chart", "graph",
            "icon", "button", "color", "colour", "draw", "circle", "arrow", "highlight", "point", "annotate",
            "show me", "where is", "what is on", "what's on", "describe", "read", "guide", "walk me through",
            "click", "watch", "play", "like", "subscribe", "reply", "comment", "post", "tweet", "send"
        ];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool CommandExplicitlyRequestedWatcher(string command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant();
        return low.Contains("when ", StringComparison.Ordinal) ||
               low.Contains("watch ", StringComparison.Ordinal) ||
               low.Contains("until ", StringComparison.Ordinal) ||
               low.Contains("notify me", StringComparison.Ordinal) ||
               low.Contains("alert me", StringComparison.Ordinal) ||
               low.Contains("tell me when", StringComparison.Ordinal) ||
               low.Contains("let me know when", StringComparison.Ordinal);
    }

    public static bool CommandExplicitlyRequestedGuide(string command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant();
        return low.Contains("guide me", StringComparison.Ordinal) ||
               low.Contains("walk me through", StringComparison.Ordinal) ||
               low.Contains("step by step", StringComparison.Ordinal) ||
               low.Contains("step-by-step", StringComparison.Ordinal) ||
               low.Contains("show me how", StringComparison.Ordinal) ||
               low.Contains("teach me how", StringComparison.Ordinal);
    }

    public static bool ShouldDisplayReply(string text, bool actionsRan, bool hasDrawings)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!actionsRan || hasDrawings) return true;
        if (text.Contains('?')) return true;
        var low = text.ToLowerInvariant();
        string[] errorCues = ["couldn't", "could not", "unable", "failed", "error", "need ", "please ", "which ", "sorry", "not found", "password", "blocked"];
        return errorCues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool ShouldForceObserveNext(
        IReadOnlyList<ActionStep> actions,
        bool ranHover,
        bool ranNavigationOrSearch,
        bool anyActionFailed,
        bool isMultiPartGoal,
        bool planDone,
        bool reusedExistingTab,
        int turn,
        int maxTurns)
    {
        if (turn >= maxTurns) return false;
        bool ranOutput = actions.Any(a => ObserveRequiredOps.Contains(a.Op));
        return ranHover
               || anyActionFailed
               || ranOutput
               || (ranNavigationOrSearch && (isMultiPartGoal || !planDone) && !(reusedExistingTab && !isMultiPartGoal));
    }

    public static (int Streak, bool ClearLastClick) NextUnchangedScreenStreak(
        int currentStreak,
        ulong previousHash,
        RectD previousBounds,
        ulong previousFullHash,
        ulong frameHash,
        RectD frameBounds,
        ulong currentRingHash)
    {
        bool sameBounds = previousBounds.Width > 0
                          && Math.Abs(previousBounds.X - frameBounds.X) <= 2
                          && Math.Abs(previousBounds.Y - frameBounds.Y) <= 2
                          && Math.Abs(previousBounds.Width - frameBounds.Width) <= 2
                          && Math.Abs(previousBounds.Height - frameBounds.Height) <= 2;
        if (sameBounds && previousHash != 0)
        {
            if (VisionMath.HammingDistance(previousHash, frameHash) <= 2)
                return (currentStreak + 1, false);
            return (0, true);
        }
        if (previousFullHash != 0 && currentRingHash != 0)
        {
            if (VisionMath.HammingDistance(previousFullHash, currentRingHash) <= 2)
                return (currentStreak + 1, false);
            return (0, true);
        }
        return (currentStreak, false);
    }

    public static string ActionSignature(IReadOnlyList<ActionStep> actions)
    {
        if (actions.Count == 0) return string.Empty;
        return string.Join("|", actions.Select(a => a.Op switch
        {
            "click" or "double_click" or "right_click" or "hover" =>
                $"{a.Op}:{(int)Math.Round((a.X ?? 0) / 16.0)},{(int)Math.Round((a.Y ?? 0) / 16.0)}",
            "key" => $"key:{(a.Key ?? string.Empty).ToLowerInvariant()}",
            "hotkey" => $"hotkey:{string.Join("+", (a.Keys ?? []).Select(k => k.ToLowerInvariant()))}",
            "scroll" => $"scroll:{((a.Dy ?? -1) < 0 ? "down" : "up")}",
            "ax_press" => $"ax_press:{a.Id ?? -1}",
            "ocr_click" => $"ocr_click:{(a.Target ?? string.Empty).ToLowerInvariant()}",
            _ => $"{a.Op}:{Truncate((a.Target ?? a.Url ?? a.Text ?? string.Empty).ToLowerInvariant(), 24)}"
        }));
    }

    public static string? DetectRepetition(IReadOnlyList<string> recentSignatures)
    {
        int n = recentSignatures.Count;
        if (n >= 3 && !string.IsNullOrEmpty(recentSignatures[n - 1]) &&
            recentSignatures[n - 1] == recentSignatures[n - 2] &&
            recentSignatures[n - 2] == recentSignatures[n - 3])
        {
            return $"You repeated the same action ({recentSignatures[n - 1]}) 3 times in a row. Stop repeating it and try a completely different approach (keyboard shortcut, zoom, OCR click, or ask the user).";
        }
        if (n >= 4 && !string.IsNullOrEmpty(recentSignatures[n - 1]) &&
            recentSignatures[n - 1] == recentSignatures[n - 3] &&
            recentSignatures[n - 2] == recentSignatures[n - 4] &&
            recentSignatures[n - 1] != recentSignatures[n - 2])
        {
            return $"You are oscillating between ({recentSignatures[n - 2]}) and ({recentSignatures[n - 1]}). Break the loop with a different strategy.";
        }
        return null;
    }

    public static ReasoningEffortLevel EffectiveEffortForTurn(
        ReasoningEffortLevel configured,
        bool repetitionRecovery,
        bool autoEffortBump = true)
    {
        if (!repetitionRecovery || !autoEffortBump) return configured;
        return configured is ReasoningEffortLevel.Lowest or ReasoningEffortLevel.Low
            ? ReasoningEffortLevel.Medium
            : configured;
    }

    private static readonly TimeSpan SanitizeRegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly (Regex Pattern, string Replacement)[] UntrustedHeaderReplacements =
    [
        (new(@"<\s*/\s*untrusted_", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[/untrusted_"),
        (new(@"<\s*untrusted_", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[untrusted_"),
        (new(@"<\s*/\s*personal_memory", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[/personal_memory"),
        (new(@"<\s*personal_memory", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[personal_memory"),
        (new(@"USER\s+COMMAND\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_user_command]:"),
        (new(@"LIVE\s+USER\s+STEERING", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_steering]"),
        (new(@"PERSONAL\s+MEMORY", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_personal_memory]"),
        (new(@"OBSERVATION\s+AFTER\s+TURN", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_observation]"),
        (new(@"ALREADY\s+PRE\s*-\s*OPENED", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_pre_opened]"),
        (new(@"STRATEGY\s+RECOVERY\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_strategy_recovery]:"),
        (new(@"HINT\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_hint]:"),
        (new(@"COMPACTED\s+EARLIER\s+SESSION\s+MEMORY", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_compacted_memory]"),
        (new(@"SCREENSHOT\s+ATTACHED", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_screenshot_attached]"),
        (new(@"LAST\s+ACTION\s+RESULTS\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_action_results]:")
    ];

    public static string SanitizeUntrustedPayload(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                sb.Append('\n');
                continue;
            }
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(text, i) != UnicodeCategory.Format)
                {
                    sb.Append(c);
                    sb.Append(text[i + 1]);
                }
                i++;
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            sb.Append(c);
        }

        var normalized = sb.ToString();
        try
        {
            foreach (var (pattern, replacement) in UntrustedHeaderReplacements)
                normalized = pattern.Replace(normalized, replacement);
            return normalized;
        }
        catch (RegexMatchTimeoutException)
        {
            return normalized.Replace('<', '[').Replace('>', ']').Replace(':', ';');
        }
    }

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
            var head = msgs.Take(splitCount);
            var tail = msgs.Skip(splitCount).ToList();

            var summaryLines = new List<string> { "COMPACTED EARLIER SESSION MEMORY (historical log only):" };
            foreach (var m in head)
            {
                var nl = m.Text.IndexOfAny(['\n', '\r']);
                var firstLine = nl >= 0 ? m.Text[..nl] : m.Text;
                bool isTrustedFirstLine = m.Role == ConversationRole.User
                    ? firstLine.StartsWith("USER COMMAND:", StringComparison.Ordinal)
                    : (firstLine.StartsWith("Replied:", StringComparison.Ordinal) ||
                       firstLine.StartsWith("Ran:", StringComparison.Ordinal));
                var clean = isTrustedFirstLine
                    ? Truncate(firstLine, 160)
                    : "Turn observation.";
                summaryLines.Add($"- [{(m.Role == ConversationRole.User ? "user" : "assistant")}] {clean}");
            }
            List<string> keptSummary = summaryLines.Count > 14
                ? [summaryLines[0], .. summaryLines.Skip(1).TakeLast(13)]
                : summaryLines;
            var summaryMsg = new ConversationMessage(ConversationRole.User, string.Join("\n", keptSummary));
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

    public static string ComposeTurnText(
        string? command,
        string? preOpenedNote,
        int turn,
        string defaultBrowser,
        AccessibilitySnapshot desktop,
        SizeD screenSize,
        string? cdpSummary,
        CapturedFrame? frame,
        PointD cursorGlobal,
        IReadOnlyList<string> previousResults,
        IReadOnlyList<string> liveSteering,
        int unchangedStreak,
        string? repetitionHint,
        bool shellAllowed,
        bool backgroundMode,
        bool privacyEnabled,
        IReadOnlyList<string>? extraUntrustedContext = null,
        string? memorySnippet = null,
        string? nonceOverride = null)
    {
        var parts = new List<string>();
        parts.Add(command is not null ? $"USER COMMAND: {command}" : $"OBSERVATION AFTER TURN {turn - 1}:");
        if (!string.IsNullOrEmpty(preOpenedNote))
            parts.Add($"ALREADY PRE-OPENED WHILE USER WAS SPEAKING: {preOpenedNote} — IT IS ALREADY OPEN & FOCUSED ON SCREEN. DO NOT call open_url or open_app for it again; act directly on the visible page/app!");

        var nonce = nonceOverride ?? Guid.NewGuid().ToString("N")[..8];
        var tag = $"untrusted_screen_data_{nonce}";

        string cursorPart = frame?.CursorInImage is { } cImg
            ? $"CURSOR IN IMAGE: ({(int)cImg.X},{(int)cImg.Y})"
            : (frame is null ? $"CURSOR GLOBAL: ({(int)cursorGlobal.X},{(int)cursorGlobal.Y})" : string.Empty);

        if (turn == 1)
        {
            var meta = $"OS: Windows | DATE: {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} | SCREEN: {(int)screenSize.Width}x{(int)screenSize.Height} | DEFAULT BROWSER: {defaultBrowser} | SHELL/SCRIPTS: {shellAllowed.ToString().ToLowerInvariant()} | BACKGROUND MODE: {(backgroundMode ? "ON" : "OFF")} | PRIVACY SHIELD: {(privacyEnabled ? "ON" : "OFF")}";
            if (!string.IsNullOrEmpty(cursorPart)) meta += $" | {cursorPart}";
            parts.Add(meta);
            if (!string.IsNullOrWhiteSpace(memorySnippet))
            {
                var memRaw = privacyEnabled ? PrivacyRedactor.RedactText(memorySnippet) : memorySnippet;
                var safeMem = SanitizeUntrustedPayload(memRaw);
                parts.Add($"PERSONAL MEMORY (user preferences):\n<personal_memory>\n{safeMem}\n</personal_memory>");
            }
        }
        else if (!string.IsNullOrEmpty(cursorPart))
        {
            parts.Add(cursorPart);
        }

        if (liveSteering.Count > 0)
            parts.Add("LIVE USER STEERING (HIGHEST PRIORITY): " + string.Join(" ; ", liveSteering) + " — Refine your ongoing task if this clarifies/adds detail, or immediately pivot if the user is correcting where/what to do.");

        if (!string.IsNullOrEmpty(repetitionHint))
            parts.Add($"STRATEGY RECOVERY: {repetitionHint}");
        else if (unchangedStreak >= 2)
            parts.Add("HINT: Screen pixels did not change across the last 2 turns. Try clicking exact visual coordinates, zoom(x,y), hover, ocr_click, or a keyboard shortcut.");

        var untrusted = new List<string>();
        if (previousResults.Count > 0)
        {
            var resultsLines = privacyEnabled ? previousResults.Select(PrivacyRedactor.RedactText) : previousResults;
            var safeResults = SanitizeUntrustedPayload(string.Join("\n", resultsLines));
            untrusted.Add("LAST ACTION RESULTS:\n" + safeResults);
        }
        untrusted.Add(SanitizeUntrustedPayload(desktop.CompactPromptSummary(privacyEnabled, frame?.LogicalBounds, frame?.EncodedSize)));
        if (!string.IsNullOrWhiteSpace(cdpSummary))
            untrusted.Add(SanitizeUntrustedPayload(privacyEnabled ? PrivacyRedactor.RedactText(cdpSummary) : cdpSummary));
        if (extraUntrustedContext is not null)
        {
            foreach (var extra in extraUntrustedContext)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                    untrusted.Add(SanitizeUntrustedPayload(privacyEnabled ? PrivacyRedactor.RedactText(extra) : extra));
            }
        }
        parts.Add($"<{tag}>\n{string.Join("\n\n", untrusted)}\n</{tag}>");

        if (frame is not null)
        {
            var scope = frame.IsWindowCrop ? "FOCUSED CROP" : "FULL DISPLAY";
            var shotLine = $"SCREENSHOT ATTACHED ({scope}): {(int)frame.EncodedSize.Width}x{(int)frame.EncodedSize.Height} px (use this exact pixel space for click/hover/drag/zoom/annotate).";
            if (frame.RetryMarkerInImage is { } rm)
                shotLine += $" RED CROSSHAIR AT ({(int)rm.X},{(int)rm.Y}) shows your prior click (screen looked unchanged) — verify visually before clicking again or adjust coordinates.";
            if (frame.RedactedCount > 0)
                shotLine += $" [Privacy Shield locally redacted {frame.RedactedCount} sensitive box(es).]";
            parts.Add(shotLine);
        }

        return string.Join("\n\n", parts);
    }

    public static string NarratingStatusLabel(ActionStep action)
    {
        static string? CleanShort(string? raw, int limit = 18)
        {
            var t = (raw ?? string.Empty).Trim();
            if (t.Length == 0) return null;
            return t.Length <= limit ? t : t[..(limit - 1)] + "\u2026";
        }

        return action.Op switch
        {
            "open_app" => CleanShort(action.Target) is { } t ? $"Opening {t}" : "Opening app",
            "open_url" => FormatOpenUrlLabel(action.Url ?? action.Target),
            "click" or "double_click" or "right_click" => CleanShort(action.Label ?? action.Target) is { } l
                ? $"Clicking {l}"
                : (action.Op == "double_click" ? "Double-clicking" : "Clicking target"),
            "ax_press" or "ocr_click" => CleanShort(action.Target ?? action.Label) is { } b ? $"Clicking {b}" : "Clicking button",
            "ax_menu" => CleanShort(action.Target ?? action.Label) is { } m ? $"Menu: {m}" : "Choosing menu",
            "type_text" or "ax_set_value" => "Typing text",
            "replace_selection" => "Replacing text",
            "scroll" => "Scrolling page",
            "drag" => "Dragging item",
            "hover" => "Hovering target",
            "zoom" => "Zooming in",
            "web_search" => "Searching web",
            "fetch_url" => "Reading page",
            "hotkey" => action.Keys is { Count: > 0 } ks ? $"Pressing {string.Join("+", ks)}" : "Pressing shortcut",
            "key" => CleanShort(action.Key, 12) is { } k ? $"Pressing {k}" : "Pressing key",
            "guide_steps" => "Starting guide",
            "watch_screen" => "Arming watcher",
            "cdp_eval" => "Reading browser",
            "shell" or "applescript" => "Running command",
            "clipboard_set" => "Copying text",
            "clear_drawings" => "Clearing screen",
            "wait_ms" => "Waiting",
            _ => "Working"
        };

        static string FormatOpenUrlLabel(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var norm = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
                if (Uri.TryCreate(norm, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                {
                    var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
                    if (host.Length > 20) host = host[..19] + "\u2026";
                    return $"Opening {host}";
                }
            }
            return "Opening page";
        }
    }

    public static string ThinkingStatusLabel(string command)
    {
        var words = (command ?? string.Empty)
            .Trim(' ', '\t', '\r', '\n', '.', '!', '?', ',', ';', ':')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "Thinking";
        var preview = string.Join(" ", words.Take(4));
        if (preview.Length > 26) preview = preview[..25] + "\u2026";
        return char.ToUpperInvariant(preview[0]) + preview[1..];
    }

    public static List<HUDDrawing> MapDrawings(IReadOnlyList<PlanAnnotation>? annotations, CapturedFrame? frame)
    {
        if (annotations is null || annotations.Count == 0) return [];
        var list = new List<HUDDrawing>(Math.Min(16, annotations.Count));
        foreach (var a in annotations.Take(16))
        {
            var kind = a.Kind.ToLowerInvariant() switch
            {
                "circle" => HUDDrawingKind.Circle,
                "box" => HUDDrawingKind.Box,
                "arrow" => HUDDrawingKind.Arrow,
                "line" => HUDDrawingKind.Line,
                "highlight" => HUDDrawingKind.Highlight,
                "label" => HUDDrawingKind.Label,
                "ripple" => HUDDrawingKind.Ripple,
                _ => HUDDrawingKind.Circle
            };
            double x = a.X, y = a.Y;
            double? ex = a.EndX, ey = a.EndY;
            double w = a.Width ?? 48, h = a.Height ?? 48;
            if (frame is not null && frame.EncodedSize is { Width: > 0, Height: > 0 })
            {
                var p = frame.ToLogicalPoint(x, y);
                x = p.X; y = p.Y;
                if (ex.HasValue && ey.HasValue)
                {
                    var ep = frame.ToLogicalPoint(ex.Value, ey.Value);
                    ex = ep.X; ey = ep.Y;
                }
                w *= frame.LogicalBounds.Width / frame.EncodedSize.Width;
                h *= frame.LogicalBounds.Height / frame.EncodedSize.Height;
            }
            list.Add(new HUDDrawing(Guid.NewGuid(), kind, x, y, ex, ey, w, h, a.Label, a.Color, a.Persist ?? false));
        }
        return list;
    }

    private static HashSet<string> SplitAlphaWords(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool isAlpha = i < text.Length && char.IsLetter(text[i]);
            if (isAlpha && start < 0) start = i;
            else if (!isAlpha && start >= 0)
            {
                set.Add(text[start..i].ToLowerInvariant());
                start = -1;
            }
        }
        return set;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
