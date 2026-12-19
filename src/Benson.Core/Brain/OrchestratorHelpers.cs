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

    public static readonly HashSet<string> InfoGatheringOps = new(StringComparer.Ordinal)
    {
        "web_search", "fetch_url", "read_text", "find_files", "read_file",
        "screen_history", "cdp_eval", "shell", "applescript", "mcp_call"
    };

    public static readonly HashSet<string> ObserveRequiredOps = new(StringComparer.Ordinal)
    {
        "web_search", "fetch_url", "cdp_eval", "shell", "applescript", "zoom",
        "screen_history", "read_text", "find_files", "read_file"
    };

    public static readonly HashSet<string> UntrustedContentApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "brave browser", "chrome", "google chrome", "safari", "arc", "firefox",
        "msedge", "edge", "microsoft edge", "orion", "vivaldi", "opera",
        "mail", "outlook", "olk", "thunderbird", "slack", "discord", "whatsapp", "telegram",
        "messages", "ms-teams", "teams", "preview", "notion"
    };

    public static readonly HashSet<string> BrowserAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "brave browser", "chrome", "google chrome", "safari", "arc", "firefox", "mozilla firefox",
        "msedge", "edge", "microsoft edge", "orion", "vivaldi", "opera", "opera gx"
    };

    public static readonly HashSet<string> HighDetailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "visual studio code", "code", "vs code", "cursor", "devenv", "visual studio", "rider", "xcode",
        "figma", "photoshop", "adobe photoshop", "numbers", "excel", "microsoft excel",
        "terminal", "windowsterminal", "windows terminal", "wt", "powershell", "pwsh", "cmd", "command prompt",
        "iterm", "iterm2", "warp", "ghostty", "wezterm", "linear", "notion", "obsidian",
        "calendar", "google calendar", "hxcalendarappimm", "mail", "outlook", "olk",
        "excalidraw", "miro", "canva"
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

    private static readonly string[] ExplicitPointerCues =
    [
        " under my cursor", " under the cursor", " under my mouse", " under the mouse",
        " where my cursor", " where my mouse", " at my cursor", " at the cursor",
        " pointing at", " hovering"
    ];

    private static readonly string[] WholeViewCues =
    [
        "this page", "this screen", "this window", "this tab", "this site", "this website",
        "this app", "this view", "this feed", "this email", "this document", "this doc",
        "this pdf", "this file", "this article", "this thread", "this chat", "this post",
        "this tweet", "this video", "this table", "this list", "this sheet", "this chart",
        "this graph", "this image", "this photo", "this screenshot", "this dashboard",
        "this whole", "all of this", "the page", "the screen", "the window", "the whole",
        "entire ", "going on here", "on here", "in here"
    ];

    private static readonly string[] DeicticCursorCues =
    [
        " right here", " click here", " tap here", " type here", " paste here",
        " scroll here", " zoom here", " zoom in here",
        " click this", " tap this", " press this", " double click this", " right click this",
        " what is this", " what's this", " whats this", " who is this", " who's this", " whos this",
        " circle this", " highlight this",
        " this button", " this link", " this icon", " this one",
        " that button", " that link", " that icon"
    ];

    public static bool LooksLikeCursorThisCommand(string text)
    {
        var normalized = (text ?? string.Empty).Replace('\u2019', '\'').ToLowerInvariant();
        var low = " " + normalized + " ";
        if (ExplicitPointerCues.Any(c => low.Contains(c, StringComparison.Ordinal))) return true;
        if (WholeViewCues.Any(c => low.Contains(c, StringComparison.Ordinal))) return false;
        return DeicticCursorCues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool ShouldStartWithVision(string command)
    {
        if (ScreenshotPolicy.CommandWantsVision(command))
            return true;
        var low = (command ?? string.Empty).Replace('\u2019', '\'').ToLowerInvariant();
        string[] cues =
        [
            "look", "see", "screen", "screenshot", "picture", "image", "photo", "video", "chart", "graph",
            "icon", "button", "color", "colour", "draw", "circle", "arrow", "highlight", "point", "annotate",
            "show me", "where is", "what is on", "what's on", "what's going on", "whats going on",
            "describe", "explain this", "this page", "this screen", "this window", "this tab",
            "read", "guide", "walk me through",
            "click", "watch", "play", "like", "subscribe", "reply", "comment", "post", "tweet", "send"
        ];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool CommandExplicitlyRequestedWatcher(string command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant();
        string[] cues =
        [
            "watch the screen", "watch my screen", "watch this screen",
            "watch for ", "watch this for", "watch it ", "watch over",
            "watch until", "tell me when", "let me know when", "notify me",
            "alert me", "ping me", "wait until", "when it finishes", "when it's done",
            "when this finishes", "when the build", "when the download", "when the export"
        ];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static bool LooksLikeAnnotateCommand(string command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant();
        string[] cues =
        [
            "annotate", "draw", "circle", "highlight", "box", "arrow",
            "underline", "point to", "point out", "mark ", "label "
        ];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    /// <summary>
    /// Selects adaptive screenshot <c>maxWidth</c>: <c>1024</c> for routine turns,
    /// keeping <c>1280</c> for annotations, tiny-text cues, retries/recovery, Retina/window crops,
    /// and dense IDE/terminal/design apps.
    /// </summary>
    public static int RecommendedScreenshotMaxWidth(
        string command,
        string frontmostAppName,
        bool isRetryOrRecovery,
        bool hasRetinaCrop,
        bool isWindowCrop,
        bool highResEnabled = false,
        string? modelId = null,
        SizeD? displayLogicalSize = null)
    {
        if (highResEnabled && !hasRetinaCrop && ScreenshotPolicy.SupportsHighResTier(modelId) &&
            displayLogicalSize is { Width: > 0, Height: > 0 } ds)
        {
            return ScreenshotPolicy.HighResMaxWidth(ds);
        }
        if (isRetryOrRecovery || hasRetinaCrop || isWindowCrop)
            return 1280;
        if (LooksLikeAnnotateCommand(command))
            return 1280;
        var low = (command ?? string.Empty).ToLowerInvariant();
        string[] detailCues =
        [
            "tiny", "small text", "fine print", "exact pixel", "read every", "zoom",
            "calendar", "date", "schedule", "spreadsheet", "table", "grid", "picker", "dropdown", "canvas"
        ];
        if (detailCues.Any(c => low.Contains(c, StringComparison.Ordinal)))
            return 1280;
        if (!string.IsNullOrWhiteSpace(frontmostAppName))
        {
            var normApp = PrivacyAppPolicy.NormalizeProcessName(frontmostAppName);
            if (HighDetailApps.Contains(frontmostAppName.Trim()) || HighDetailApps.Contains(normApp))
                return 1280;
        }
        return 1024;
    }

    private static readonly string[] TrivialActionAckPrefixes =
    [
        "done", "ok", "okay", "sure", "got it", "here you go",
        "opening ", "opened ", "clicking ", "clicked ", "scrolling ", "scrolled ",
        "typing ", "typed ", "closing ", "closed ", "switching ", "switched ",
        "navigating ", "navigated ", "searching ", "i've ", "i have ", "i just ",
        "i'll ", "i will ", "let me ", "you're on ", "you are on ", "you're now ",
        "you are now ", "now on ", "it's open", "that's open", "that is open"
    ];

    public static bool IsTrivialActionAcknowledgement(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return true;
        if (trimmed.Length >= 60) return false;
        var low = trimmed.ToLowerInvariant();
        return TrivialActionAckPrefixes.Any(p => low.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>
    /// Strict anti-flicker gate for live streamed <c>say</c> deltas: waits for &gt;= 28 chars
    /// (or &gt;= 12 chars containing <c>?</c>) and suppresses short action acknowledgement prefixes.
    /// </summary>
    public static bool ShouldPublishStreamingSay(string accumulated)
    {
        var trimmed = (accumulated ?? string.Empty).Trim();
        if (trimmed.Length < 28)
            return trimmed.Length >= 12 && trimmed.Contains('?');
        if (trimmed.Length >= 60 || trimmed.Contains('?'))
            return true;
        return !IsTrivialActionAcknowledgement(trimmed);
    }

    private sealed class OcrColumnCluster
    {
        public double MinX;
        public double MaxX;
        public readonly List<RectD> Rects = [];
        public double OverlapArea;
    }

    /// <summary>
    /// Geometry-first OCR box snapper for <see cref="HUDDrawingKind.Box"/> and <see cref="HUDDrawingKind.Highlight"/>:
    /// splits columns across gutters &gt; 90, requires &gt;= 22% line-area coverage, and applies strict resize/shift guards.
    /// </summary>
    public static RectD SnapAnnotationRect(RectD proposed, IReadOnlyList<OcrHit> ocrLines, HUDDrawingKind kind)
    {
        if (kind is not (HUDDrawingKind.Box or HUDDrawingKind.Highlight))
            return proposed;
        if (proposed.Width < 20 || proposed.Height < 12 || ocrLines is null || ocrLines.Count == 0)
            return proposed;

        double yMin = proposed.Top - 12;
        double yMax = proposed.Bottom + 12;
        var candidates = new List<OcrHit>();
        foreach (var hit in ocrLines)
        {
            var r = hit.Frame;
            if (r.Width < 6 || r.Height < 6) continue;
            if (r.MidY < yMin || r.MidY > yMax) continue;
            double overlapX = Math.Min(r.Right, proposed.Right) - Math.Max(r.Left, proposed.Left);
            if (overlapX <= 0) continue;
            if (overlapX >= r.Width * 0.35 || overlapX >= proposed.Width * 0.35)
                candidates.Add(hit);
        }
        if (candidates.Count == 0)
            return proposed;

        candidates.Sort(static (a, b) => a.Frame.Left.CompareTo(b.Frame.Left));
        var clusters = new List<OcrColumnCluster>();
        foreach (var hit in candidates)
        {
            var r = hit.Frame;
            var inter = r.Intersect(proposed);
            double area = inter.IsEmpty ? 0 : inter.Area;
            if (clusters.Count > 0 && r.Left <= clusters[^1].MaxX + 90.0)
            {
                var last = clusters[^1];
                last.MaxX = Math.Max(last.MaxX, r.Right);
                last.Rects.Add(r);
                last.OverlapArea += area;
            }
            else
            {
                var c = new OcrColumnCluster { MinX = r.Left, MaxX = r.Right, OverlapArea = area };
                c.Rects.Add(r);
                clusters.Add(c);
            }
        }

        OcrColumnCluster? best = null;
        foreach (var c in clusters)
        {
            if (best is null || c.OverlapArea > best.OverlapArea)
                best = c;
        }
        if (best is null || best.Rects.Count == 0)
            return proposed;

        double uMinX = best.Rects[0].Left;
        double uMinY = best.Rects[0].Top;
        double uMaxX = best.Rects[0].Right;
        double uMaxY = best.Rects[0].Bottom;
        double lineAreaSum = 0;
        foreach (var r in best.Rects)
        {
            uMinX = Math.Min(uMinX, r.Left);
            uMinY = Math.Min(uMinY, r.Top);
            uMaxX = Math.Max(uMaxX, r.Right);
            uMaxY = Math.Max(uMaxY, r.Bottom);
            lineAreaSum += r.Area;
        }
        var union = new RectD(uMinX, uMinY, uMaxX - uMinX, uMaxY - uMinY);

        double proposedArea = proposed.Area;
        if (proposedArea <= 0 || (lineAreaSum / proposedArea) < 0.22)
            return proposed;
        if (kind == HUDDrawingKind.Box && (union.Height / proposed.Height) < 0.35)
            return proposed;

        double padX = kind == HUDDrawingKind.Box ? -10 : -5;
        double padY = kind == HUDDrawingKind.Box ? -6 : -3;
        var snapped = union.InsetBy(padX, padY);
        if (snapped.Width < 16 || snapped.Height < 12)
            return proposed;

        double wRatio = snapped.Width / proposed.Width;
        double hRatio = snapped.Height / proposed.Height;
        double areaRatio = snapped.Area / proposedArea;
        if (wRatio is < 0.50 or > 1.40 || hRatio is < 0.45 or > 1.45 || areaRatio is < 0.38 or > 1.60)
            return proposed;

        double maxShiftX = Math.Max(80.0, proposed.Width * 0.22);
        double maxShiftY = Math.Max(40.0, proposed.Height * 0.25);
        if (Math.Abs(snapped.MidX - proposed.MidX) > maxShiftX || Math.Abs(snapped.MidY - proposed.MidY) > maxShiftY)
            return proposed;

        return snapped;
    }

    public static List<HUDDrawing> SnapDrawingsToOcr(
        IReadOnlyList<HUDDrawing> drawings,
        CapturedFrame? frame,
        IReadOnlyList<OcrLine>? ocrLines,
        bool privacyEnabled)
    {
        if (drawings.Count == 0 || frame is null || frame.LogicalBounds.IsEmpty || ocrLines is null || ocrLines.Count == 0)
            return [.. drawings];
        if (!drawings.Any(d => d.Kind is HUDDrawingKind.Box or HUDDrawingKind.Highlight))
            return [.. drawings];

        var bounds = frame.LogicalBounds;
        var hits = new List<OcrHit>(ocrLines.Count);
        foreach (var line in ocrLines)
        {
            var text = (line.Text ?? string.Empty).Trim();
            if (text.Length == 0) continue;
            if (privacyEnabled && PrivacyRedactor.ContainsSecret(text)) continue;
            var bb = line.NormalizedBounds;
            var rect = new RectD(
                bounds.X + bb.X * bounds.Width,
                bounds.Y + bb.Y * bounds.Height,
                bb.Width * bounds.Width,
                bb.Height * bounds.Height);
            if (rect.Width < 6 || rect.Height < 6) continue;
            hits.Add(new OcrHit(text, rect.Center, rect, line.Confidence));
        }
        if (hits.Count == 0)
            return [.. drawings];

        var clipBounds = bounds.Width > 24 && bounds.Height > 24 ? bounds.InsetBy(8, 8) : bounds;
        var result = new List<HUDDrawing>(drawings.Count);
        foreach (var item in drawings)
        {
            if (item.Kind is not (HUDDrawingKind.Box or HUDDrawingKind.Highlight))
            {
                result.Add(item);
                continue;
            }
            var proposed = new RectD(item.X, item.Y, item.Width, item.Height);
            var snappedRaw = SnapAnnotationRect(proposed, hits, item.Kind);
            if (snappedRaw == proposed)
            {
                result.Add(item);
                continue;
            }
            var snapped = clipBounds.IsEmpty ? snappedRaw : snappedRaw.Intersect(clipBounds);
            if (snapped.IsEmpty || snapped.Width < 16 || snapped.Height < 12)
            {
                result.Add(item);
                continue;
            }
            result.Add(item with
            {
                X = snapped.X,
                Y = snapped.Y,
                EndX = item.EndX.HasValue ? snapped.Right : null,
                EndY = item.EndY.HasValue ? snapped.Bottom : null,
                Width = snapped.Width,
                Height = snapped.Height
            });
        }
        return result;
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

    public static bool LooksLikeClarificationOrWait(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Contains('?')) return true;
        var low = text.ToLowerInvariant();
        string[] cues = ["waiting", "let me know", "tell me", "what date", "missing", "invalid", "step limit"];
        return cues.Any(c => low.Contains(c, StringComparison.Ordinal));
    }

    public static RectD? ResolveReplyAvoidRect(RectD? focusedLive, PointD? lastPoint, double screenW, double screenH)
    {
        double sw = Math.Max(1.0, screenW);
        double sh = Math.Max(1.0, screenH);
        if (focusedLive is { } f && !f.IsEmpty && f.Width >= 16.0 && f.Height >= 12.0 &&
            !(f.Width > sw * 0.72 && f.Height > sh * 0.72))
        {
            return f;
        }
        if (lastPoint is { } pt && double.IsFinite(pt.X) && double.IsFinite(pt.Y))
        {
            return new RectD(pt.X - 100.0, pt.Y - 60.0, 200.0, 120.0);
        }
        return null;
    }

    /// <summary>
    /// Picks a work-area-local top-left position for an unanchored reply card: keeps top-center when clear,
    /// otherwise shifts beside or away from <paramref name="avoidRectLocal"/> (focused input, modal, or last target).
    /// </summary>
    public static (double Left, double Top) UnanchoredReplyTopLeft(
        RectD? avoidRectLocal,
        double cardW,
        double cardH,
        double waLeft,
        double waTop,
        double waWidth,
        double waHeight,
        double pillSafeTop)
    {
        const double sidePad = 16.0;
        double minX = waLeft + sidePad;
        double maxX = Math.Max(minX, waLeft + waWidth - sidePad - cardW);
        double maxY = Math.Max(waTop + 16.0, waTop + waHeight - 16.0 - cardH);
        double topCenterLeft = Math.Clamp(waLeft + (waWidth - cardW) * 0.5, minX, maxX);
        double topCenterTop = Math.Clamp(pillSafeTop, waTop + 16.0, maxY);

        if (avoidRectLocal is not { } raw || raw.IsEmpty || raw.Width <= 0 || raw.Height <= 0)
            return (topCenterLeft, topCenterTop);

        if (raw.Width > waWidth * 0.72 && raw.Height > waHeight * 0.72)
            return (topCenterLeft, topCenterTop);

        var avoid = new RectD(raw.X - 48.0, raw.Y - 96.0, raw.Width + 96.0, raw.Height + 144.0);

        double OverlapArea(double left, double top)
        {
            var inter = new RectD(left, top, cardW, cardH).Intersect(avoid);
            return inter.IsEmpty ? 0.0 : inter.Width * inter.Height;
        }

        if (OverlapArea(topCenterLeft, topCenterTop) <= 0.5)
            return (topCenterLeft, topCenterTop);

        double cornerMinY = Math.Min(Math.Max(waTop + 72.0, pillSafeTop), maxY);
        double midTop = Math.Clamp(raw.MidY - cardH * 0.5, cornerMinY, maxY);
        (double Left, double Top)[] candidates =
        [
            (maxX, midTop),
            (minX, midTop),
            (maxX, cornerMinY),
            (minX, cornerMinY),
            (maxX, maxY),
            (minX, maxY),
            (topCenterLeft, maxY),
            (topCenterLeft, topCenterTop)
        ];

        var best = (topCenterLeft, topCenterTop);
        double bestArea = double.PositiveInfinity;
        foreach (var cand in candidates)
        {
            double area = OverlapArea(cand.Left, cand.Top);
            if (area <= 0.5) return cand;
            if (area < bestArea)
            {
                bestArea = area;
                best = cand;
            }
        }
        return best;
    }

    public static bool CommandAsksForAnswer(string? command)
    {
        var low = (command ?? string.Empty).Replace('\u2019', '\'').Trim().ToLowerInvariant();
        if (low.Length == 0) return false;
        var padded = " " + low + " ";
        string[] infoPhrases =
        [
            " what ", " what's ", " whats ", " who ", " who's ", " whos ",
            " when ", " when's ", " where ", " where's ", " why ", " how ",
            " which ", " tell me", " explain", " summarize", " summarise",
            " read ", " check if", " check whether", " check my", " check the",
            " is there", " are there", " do you know", " do you see",
            " can you see", " can you tell", " can you read", " can you hear",
            " find out", " list ", " count ", " translate", " define ", " compare ",
            " recommend"
        ];
        return infoPhrases.Any(p => padded.Contains(p, StringComparison.Ordinal));
    }

    public static bool ShouldDisplayReply(
        string text,
        bool actionsRan,
        bool hasDrawings,
        bool taskChangedSomething = false,
        bool taskRanInfoTool = false,
        string? userCommand = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (hasDrawings) return true;
        if (LooksLikeClarificationOrWait(text)) return true;
        var low = text.ToLowerInvariant();
        string[] errorCues = ["couldn't", "could not", "unable", "failed", "error", "need ", "please ", "which ", "sorry", "not found", "password", "blocked"];
        if (errorCues.Any(c => low.Contains(c, StringComparison.Ordinal))) return true;
        if (actionsRan)
            return CommandAsksForAnswer(userCommand) && !IsTrivialActionAcknowledgement(text);
        if (taskChangedSomething && !taskRanInfoTool && !CommandAsksForAnswer(userCommand)) return false;
        return true;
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
        int maxTurns,
        bool roiUnchanged = false,
        bool canRetryUnchangedClick = true)
    {
        if (turn >= maxTurns) return false;
        bool ranOutput = actions.Any(a => ObserveRequiredOps.Contains(a.Op));
        bool retryMissedFinalClick = roiUnchanged
            && canRetryUnchangedClick
            && actions.Any(a => a.Op is "click" or "double_click" or "press")
            && !actions.Any(a => a.Op is "type_text" or "ax_set_value" or "replace_selection" or "key" or "hotkey" or "open_app" or "open_url" or "scroll");
        return ranHover
               || anyActionFailed
               || ranOutput
               || retryMissedFinalClick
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
            "click" or "double_click" or "right_click" or "hover" when a.Id is { } aid && !(a.X.HasValue && a.Y.HasValue) =>
                $"{a.Op}:id={aid}",
            "click" or "double_click" or "right_click" or "hover" =>
                $"{a.Op}:{(int)Math.Round((a.X ?? 0) / 16.0)},{(int)Math.Round((a.Y ?? 0) / 16.0)}",
            "press" => $"press:{(a.Target ?? a.Label ?? string.Empty).ToLowerInvariant()}|{(a.Role ?? string.Empty).ToLowerInvariant()}|{(a.Near ?? string.Empty).ToLowerInvariant()}",
            "key" => $"key:{(a.Key ?? string.Empty).ToLowerInvariant()}",
            "hotkey" => $"hotkey:{string.Join("+", (a.Keys ?? []).Select(k => k.ToLowerInvariant()))}",
            "scroll" => $"scroll:{((a.Dy ?? -1) < 0 ? "down" : "up")}",
            "ax_press" => $"ax_press:{a.Id ?? -1}",
            "ocr_click" => $"ocr_click:{(a.Target ?? string.Empty).ToLowerInvariant()}",
            "wait_for" => $"wait_for:{Truncate((a.Target ?? a.Condition ?? a.Expect ?? string.Empty).ToLowerInvariant(), 24)}",
            "read_text" => $"read_text:{(a.Target ?? a.Kind ?? "window").ToLowerInvariant()}",
            "find_files" => $"find_files:{Truncate((a.Query ?? a.Target ?? string.Empty).ToLowerInvariant(), 24)}",
            "read_file" => $"read_file:{Truncate((a.Path ?? a.Target ?? string.Empty).ToLowerInvariant(), 32)}",
            "schedule" => $"schedule:{a.DelaySeconds?.ToString(CultureInfo.InvariantCulture) ?? a.At ?? ""}",
            "cancel_scheduled" => $"cancel_scheduled:{Truncate((a.Target ?? a.Label ?? string.Empty).ToLowerInvariant(), 24)}",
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
        bool autoEffortBump = true,
        int unchangedStreak = 0,
        int recoveryCount = 0)
    {
        if (!autoEffortBump || (!repetitionRecovery && unchangedStreak < 2)) return configured;
        if (recoveryCount >= 2 || unchangedStreak >= 3)
        {
            return configured is ReasoningEffortLevel.Lowest or ReasoningEffortLevel.Low or ReasoningEffortLevel.Medium
                ? ReasoningEffortLevel.High
                : configured;
        }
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
        (new(@"USER\s+GOAL\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_user_goal]:"),
        (new(@"COMPLETION\s+CHECK", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, SanitizeRegexTimeout), "[quoted_completion_check]"),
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
        int maxMessagesBeforeCompact = 24) =>
        ActionJournal.PruneAndCompact(messages, maxScreenshots, maxMessagesBeforeCompact);

    public static (double X, double Y) ScaleModelToImage(double x, double y, double imageWidth, double imageHeight, ModelCoordinateSpace space) => space switch
    {
        ModelCoordinateSpace.Normalized1000 => ((x / 1000.0) * imageWidth, (y / 1000.0) * imageHeight),
        ModelCoordinateSpace.Normalized1 => (x * imageWidth, y * imageHeight),
        _ => (x, y)
    };

    public static (double X, double Y) ScaleImageToModel(double x, double y, double imageWidth, double imageHeight, ModelCoordinateSpace space)
    {
        if (imageWidth <= 0 || imageHeight <= 0) return (x, y);
        return space switch
        {
            ModelCoordinateSpace.Normalized1000 => ((x / imageWidth) * 1000.0, (y / imageHeight) * 1000.0),
            ModelCoordinateSpace.Normalized1 => (x / imageWidth, y / imageHeight),
            _ => (x, y)
        };
    }

    public static PointD ToLogicalPoint(CapturedFrame? frame, double x, double y, ModelCoordinateSpace space)
    {
        if (frame is null) return new PointD(x, y);
        if (frame.EncodedSize.Width <= 0 || frame.EncodedSize.Height <= 0) return frame.ToLogicalPoint(x, y);
        var (ix, iy) = ScaleModelToImage(x, y, frame.EncodedSize.Width, frame.EncodedSize.Height, space);
        return frame.ToLogicalPoint(ix, iy);
    }

    public static (double Sx, double Sy) ModelScaleFactors(CapturedFrame? frame, ModelCoordinateSpace space)
    {
        if (frame is null) return (1.0, 1.0);
        return space switch
        {
            ModelCoordinateSpace.Normalized1000 => (frame.LogicalBounds.Width / 1000.0, frame.LogicalBounds.Height / 1000.0),
            ModelCoordinateSpace.Normalized1 => (frame.LogicalBounds.Width, frame.LogicalBounds.Height),
            _ => frame.EncodedSize is { Width: > 0, Height: > 0 }
                ? (frame.LogicalBounds.Width / frame.EncodedSize.Width, frame.LogicalBounds.Height / frame.EncodedSize.Height)
                : (1.0, 1.0)
        };
    }

    public static SizeD? PromptCoordinateSize(CapturedFrame? frame, ModelCoordinateSpace space)
    {
        if (frame is null) return null;
        return space == ModelCoordinateSpace.Normalized1000 ? new SizeD(1000, 1000) : frame.EncodedSize;
    }

    public static string FormatModelPoint(PointD pt, ModelCoordinateSpace space) =>
        space == ModelCoordinateSpace.Normalized1
            ? string.Create(CultureInfo.InvariantCulture, $"({pt.X:F3},{pt.Y:F3})")
            : $"({(int)Math.Round(pt.X)},{(int)Math.Round(pt.Y)})";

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
        string? nonceOverride = null,
        ModelCoordinateSpace coordinateSpace = ModelCoordinateSpace.Pixels,
        string? pinnedGoal = null,
        string? extraTrustedNote = null,
        string? ocrTargetsBlock = null,
        ScreenFilmstrip? filmstrip = null,
        string? imageGenerationModel = null)
    {
        var parts = new List<string>();
        if (command is not null)
        {
            parts.Add($"USER COMMAND: {command}");
        }
        else
        {
            var obsHeader = $"OBSERVATION AFTER TURN {turn - 1}:";
            if (ActionJournal.PinnedGoalLine(pinnedGoal) is { } goalLine)
                obsHeader = $"{obsHeader}\n{goalLine}";
            parts.Add(obsHeader);
        }
        if (!string.IsNullOrEmpty(preOpenedNote))
            parts.Add($"ALREADY PRE-OPENED WHILE USER WAS SPEAKING: {preOpenedNote}. IT IS ALREADY OPEN & FOCUSED ON SCREEN. DO NOT call open_url or open_app for it again; act directly on the visible page/app!");

        var nonce = nonceOverride ?? Guid.NewGuid().ToString("N")[..8];
        var tag = $"untrusted_screen_data_{nonce}";

        string cursorPart;
        if (frame?.CursorInImage is { } cImg)
        {
            var (mx, my) = ScaleImageToModel(cImg.X, cImg.Y, frame.EncodedSize.Width, frame.EncodedSize.Height, coordinateSpace);
            cursorPart = $"CURSOR IN IMAGE: {FormatModelPoint(new PointD(mx, my), coordinateSpace)}";
        }
        else
        {
            cursorPart = frame is null ? $"CURSOR GLOBAL: ({(int)cursorGlobal.X},{(int)cursorGlobal.Y})" : string.Empty;
        }

        if (turn == 1)
        {
            var meta = $"OS: Windows | DATE: {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} | SCREEN: {(int)screenSize.Width}x{(int)screenSize.Height} | DEFAULT BROWSER: {defaultBrowser} | SHELL/SCRIPTS: {shellAllowed.ToString().ToLowerInvariant()} | BACKGROUND MODE: {(backgroundMode ? "ON" : "OFF")} | PRIVACY SHIELD: {(privacyEnabled ? "ON" : "OFF")}";
            if (!string.IsNullOrEmpty(cursorPart)) meta += $" | {cursorPart}";
            if (!string.IsNullOrWhiteSpace(imageGenerationModel))
                meta += " | IMAGE GENERATION: ON (call generate_image {text, aspect_ratio?} to create and show an image on screen)";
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
            parts.Add("LIVE USER STEERING (HIGHEST PRIORITY): " + string.Join(" ; ", liveSteering) + ". Refine your ongoing task if this clarifies/adds detail, or immediately pivot if the user is correcting where/what to do.");

        if (!string.IsNullOrWhiteSpace(extraTrustedNote))
            parts.Add(extraTrustedNote.Trim());

        if (!string.IsNullOrEmpty(repetitionHint))
            parts.Add($"STRATEGY RECOVERY: {repetitionHint}");
        else if (unchangedStreak >= 2)
            parts.Add("HINT: Screen pixels did not change across the last 2 turns. Try clicking exact visual coordinates, press(target), zoom(x,y), hover, ocr_click, or a keyboard shortcut.");

        var untrusted = new List<string>();
        if (previousResults.Count > 0)
        {
            var resultsLines = privacyEnabled ? previousResults.Select(PrivacyRedactor.RedactText) : previousResults;
            var safeResults = SanitizeUntrustedPayload(string.Join("\n", resultsLines));
            untrusted.Add("LAST ACTION RESULTS:\n" + safeResults);
        }
        untrusted.Add(SanitizeUntrustedPayload(desktop.CompactPromptSummary(privacyEnabled, frame?.LogicalBounds, PromptCoordinateSize(frame, coordinateSpace))));
        if (!string.IsNullOrWhiteSpace(ocrTargetsBlock))
            untrusted.Add(SanitizeUntrustedPayload(privacyEnabled ? PrivacyRedactor.RedactText(ocrTargetsBlock) : ocrTargetsBlock));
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
            var spaceNote = coordinateSpace switch
            {
                ModelCoordinateSpace.Normalized1000 => "IMPORTANT: output normalized 0-1000 coordinates (0=left/top, 1000=right/bottom, x/y order) for click/hover/drag/zoom/annotate.",
                ModelCoordinateSpace.Normalized1 => "IMPORTANT: output normalized 0.0-1.0 coordinates (0=left/top, 1=right/bottom, x/y order) for click/hover/drag/zoom/annotate (AX node coords remain in px; prefer ax_press by id).",
                _ => "(use this exact pixel space for click/hover/drag/zoom/annotate)."
            };
            var shotLine = $"SCREENSHOT ATTACHED ({scope}): {(int)frame.EncodedSize.Width}x{(int)frame.EncodedSize.Height} px {spaceNote}";
            if (frame.RetryMarkerInImage is { } rm)
            {
                var (rmx, rmy) = ScaleImageToModel(rm.X, rm.Y, frame.EncodedSize.Width, frame.EncodedSize.Height, coordinateSpace);
                shotLine += $" RED CROSSHAIR AT {FormatModelPoint(new PointD(rmx, rmy), coordinateSpace)} shows your prior click (screen looked unchanged): verify visually before clicking again or adjust coordinates.";
            }
            if (frame.RedactedCount > 0)
                shotLine += $" [Privacy Shield locally redacted {frame.RedactedCount} sensitive box(es).]";
            parts.Add(shotLine);
        }
        if (filmstrip is not null)
        {
            parts.Add(ScreenHistoryPolicy.TurnPromptNote(filmstrip));
        }

        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// Fixed, transcription-free set of 1-word action labels permitted in the floating status pill during <see cref="JarvisPhase.Acting"/>.
    /// </summary>
    public static readonly HashSet<string> AllowedActingStatusLabels = new(StringComparer.Ordinal)
    {
        "Opening", "Clicking", "Typing", "Scrolling", "Searching", "Reading", "Waiting", "Working", "Noted"
    };

    /// <summary>
    /// Resolves the floating status pill title to a strict fixed-word vocabulary so spoken user transcripts
    /// or arbitrary target strings never flash inside the pill.
    /// </summary>
    public static string ResolveStatusTitle(
        JarvisPhase phase,
        string? liveStatusText,
        bool isScreenRecording,
        int? recordingCountdown,
        bool isGuideActive,
        string? guideProgressLabel = null,
        string? errorPillLabel = null)
    {
        if (recordingCountdown is > 0)
            return $"Recording in {recordingCountdown.Value}\u2026";
        if (isScreenRecording && phase == JarvisPhase.Sleeping)
            return "Recording";
        return phase switch
        {
            JarvisPhase.Listening => "Listening",
            JarvisPhase.Thinking => "Thinking",
            JarvisPhase.Acting => (liveStatusText ?? string.Empty).Trim() is { Length: > 0 } live && AllowedActingStatusLabels.Contains(live)
                ? live
                : "Working",
            JarvisPhase.Confirming => "Confirm action",
            JarvisPhase.Paused => PausePolicy.PausedStatusLabel,
            JarvisPhase.Error => !string.IsNullOrWhiteSpace(errorPillLabel) ? errorPillLabel.Trim() : "Error",
            JarvisPhase.Sleeping => isGuideActive ? $"Guide {guideProgressLabel}" : "Working",
            _ => "Working"
        };
    }

    /// <summary>
    /// Deterministic 1-word status pill label describing the active action (no user text or target details).
    /// </summary>
    public static string NarratingStatusLabel(ActionStep action) => action.Op switch
    {
        "open_app" or "open_url" => "Opening",
        "click" or "double_click" or "right_click" or "ax_press" or "ocr_click" or "press" or "ax_menu" => "Clicking",
        "type_text" or "ax_set_value" or "replace_selection" or "key" or "hotkey" => "Typing",
        "scroll" => "Scrolling",
        "web_search" => "Searching",
        "fetch_url" or "cdp_eval" or "zoom" or "screen_history" or "read_text" or "find_files" or "read_file" => "Reading",
        "wait_ms" or "wait_for" => "Waiting",
        _ => "Working"
    };

    /// <summary>
    /// Fixed thinking label (never echoes spoken user transcription into the status pill).
    /// </summary>
    public static string ThinkingStatusLabel(string command) => "Thinking";

    public static List<HUDDrawing> MapDrawings(IReadOnlyList<PlanAnnotation>? annotations, CapturedFrame? frame, ModelCoordinateSpace coordinateSpace = ModelCoordinateSpace.Pixels)
    {
        if (annotations is null || annotations.Count == 0) return [];
        var list = new List<HUDDrawing>(Math.Min(16, annotations.Count));
        bool hasBounds = frame is not null && !frame.LogicalBounds.IsEmpty;
        var bounds = hasBounds ? frame!.LogicalBounds : RectD.Empty;
        double sx = frame is not null && frame.EncodedSize.Width > 0 ? frame.LogicalBounds.Width / frame.EncodedSize.Width : 1.0;
        double sy = frame is not null && frame.EncodedSize.Height > 0 ? frame.LogicalBounds.Height / frame.EncodedSize.Height : 1.0;
        var (msx, msy) = ModelScaleFactors(frame, coordinateSpace);

        foreach (var a in annotations.Take(16))
        {
            if (!double.IsFinite(a.X) || !double.IsFinite(a.Y)) continue;
            var kind = (a.Kind ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "circle" => HUDDrawingKind.Circle,
                "box" => HUDDrawingKind.Box,
                "arrow" => HUDDrawingKind.Arrow,
                "line" or "underline" => HUDDrawingKind.Line,
                "highlight" => HUDDrawingKind.Highlight,
                "label" => HUDDrawingKind.Label,
                "ripple" => HUDDrawingKind.Ripple,
                _ => HUDDrawingKind.Circle
            };

            PointD pt = frame is not null && frame.EncodedSize is { Width: > 0, Height: > 0 }
                ? ToLogicalPoint(frame, a.X, a.Y, coordinateSpace)
                : new PointD(a.X, a.Y);
            if (!double.IsFinite(pt.X) || !double.IsFinite(pt.Y)) continue;

            PointD? endPt = null;
            if (a.EndX is { } rawEx && a.EndY is { } rawEy && double.IsFinite(rawEx) && double.IsFinite(rawEy))
            {
                var mapped = frame is not null && frame.EncodedSize is { Width: > 0, Height: > 0 }
                    ? ToLogicalPoint(frame, rawEx, rawEy, coordinateSpace)
                    : new PointD(rawEx, rawEy);
                if (double.IsFinite(mapped.X) && double.IsFinite(mapped.Y))
                    endPt = mapped;
            }

            double originX = pt.X;
            double originY = pt.Y;
            double rawW = a.Width is { } aw ? aw * msx : 48 * sx;
            double rawH = a.Height is { } ah ? ah * msy : 48 * sy;

            // Accept two-corner (x, y) top-left + (end_x, end_y) bottom-right for box/highlight.
            if (kind is HUDDrawingKind.Box or HUDDrawingKind.Highlight && endPt is { } ep)
            {
                double minX = Math.Min(pt.X, ep.X);
                double minY = Math.Min(pt.Y, ep.Y);
                double spanW = Math.Abs(ep.X - pt.X);
                double spanH = Math.Abs(ep.Y - pt.Y);
                if (spanW >= 8 && spanH >= 8)
                {
                    originX = minX;
                    originY = minY;
                    rawW = spanW;
                    rawH = spanH;
                }
            }

            double clampedW = double.IsFinite(rawW) ? Math.Clamp(rawW, 12, 1200) : 48;
            double clampedH = double.IsFinite(rawH) ? Math.Clamp(rawH, 12, 900) : 48;

            if (hasBounds)
            {
                if (kind is HUDDrawingKind.Box or HUDDrawingKind.Highlight)
                {
                    clampedW = Math.Min(clampedW, Math.Max(12, bounds.Width));
                    clampedH = Math.Min(clampedH, Math.Max(12, bounds.Height));
                    originX = Math.Clamp(originX, bounds.Left, Math.Max(bounds.Left, bounds.Right - clampedW));
                    originY = Math.Clamp(originY, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - clampedH));
                    if (endPt is not null)
                        endPt = new PointD(originX + clampedW, originY + clampedH);
                }
                else
                {
                    originX = Math.Clamp(originX, bounds.Left, bounds.Right);
                    originY = Math.Clamp(originY, bounds.Top, bounds.Bottom);
                    if (endPt is { } e2)
                        endPt = new PointD(Math.Clamp(e2.X, bounds.Left, bounds.Right), Math.Clamp(e2.Y, bounds.Top, bounds.Bottom));
                }
            }

            string? safeLabel = a.Label is not null ? TrimDrawingLabel(PrivacyRedactor.RedactText(a.Label)) : null;
            list.Add(new HUDDrawing(
                Guid.NewGuid(),
                kind,
                originX,
                originY,
                endPt?.X,
                endPt?.Y,
                clampedW,
                clampedH,
                safeLabel,
                a.Color,
                a.Persist ?? false));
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

    /// <summary>
    /// Trims a HUD drawing label cleanly at a word boundary so prices/words are not chopped in half.
    /// </summary>
    public static string TrimDrawingLabel(string raw, int maxLength = 120)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (maxLength < 4 || trimmed.Length <= maxLength) return trimmed;
        int cutoff = maxLength - 1;
        string slice = trimmed[..cutoff];
        if (!char.IsWhiteSpace(trimmed[cutoff]))
        {
            int spaceIdx = -1;
            for (int i = slice.Length - 1; i >= 0; i--)
            {
                if (char.IsWhiteSpace(slice[i])) { spaceIdx = i; break; }
            }
            if (spaceIdx >= maxLength / 2)
                slice = slice[..spaceIdx];
        }
        return slice.TrimEnd(' ', '\t', '\r', '\n', ',', ';', ':', '-') + "\u2026";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
