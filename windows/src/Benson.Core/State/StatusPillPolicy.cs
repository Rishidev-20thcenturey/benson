using System.Text.Json.Serialization;
using Benson.Core.Audio;
using Benson.Core.Brain;
using Benson.Core.Models;

namespace Benson.Core.State;

/// <summary>
/// Where the floating status pill sits along the top edge of the active monitor.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StatusPillPlacement
{
    TopLeft,
    TopCenter,
    TopRight
}

/// <summary>
/// Active visual mode of Benson's unified morphing top bar.
/// </summary>
public enum UnifiedBarDisplayMode
{
    Hidden,
    Ready,
    ReadyOpenMic,
    Typing,
    TypingSteering,
    UndoChip,
    Working
}

/// <summary>
/// Pure status pill display, priority, target-sanitization, and multi-monitor placement policy:
/// - Strict fixed vocabulary so spoken transcripts or arbitrary screen text never flash in the pill
/// - Error and user-takeover Pause states ALWAYS take priority over the Undo chip and open-mic indicator
/// - Open-mic indicator appears only when sleeping, awake for follow-ups, listening enabled, not locked,
///   and no higher-priority pill content is active
/// </summary>
public static class StatusPillPolicy
{
    /// <summary>
    /// Fixed, transcription-free set of action labels permitted in the floating status pill during <see cref="JarvisPhase.Acting"/>.
    /// </summary>
    public static readonly HashSet<string> AllowedActingLabels = new(StringComparer.Ordinal)
    {
        "Opening", "Clicking", "Typing", "Scrolling", "Searching", "Reading", "Waiting", "Working", "Noted",
        PausePolicy.PausedStatusLabel
    };

    private static readonly Dictionary<string, string> KnownPillTargetLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        // Sites
        ["x"] = "X",
        ["twitter"] = "X",
        ["x.com"] = "X",
        ["youtube"] = "YouTube",
        ["gmail"] = "Gmail",
        ["github"] = "GitHub",
        ["reddit"] = "Reddit",
        ["linkedin"] = "LinkedIn",
        ["chatgpt"] = "ChatGPT",
        ["claude"] = "Claude",
        ["google"] = "Google",
        ["calendar"] = "Google Calendar",
        ["google calendar"] = "Google Calendar",
        ["crazygames"] = "CrazyGames",
        ["crazy games"] = "CrazyGames",
        ["twitch"] = "Twitch",
        ["netflix"] = "Netflix",
        ["amazon"] = "Amazon",
        ["instagram"] = "Instagram",
        ["wikipedia"] = "Wikipedia",
        ["linear"] = "Linear",
        ["vercel"] = "Vercel",
        ["stripe"] = "Stripe",
        ["google docs"] = "Google Docs",
        ["google drive"] = "Google Drive",
        ["google sheets"] = "Google Sheets",
        ["canva"] = "Canva",
        // Apps
        ["notepad"] = "Notepad",
        ["file explorer"] = "File Explorer",
        ["explorer"] = "File Explorer",
        ["windows explorer"] = "File Explorer",
        ["edge"] = "Microsoft Edge",
        ["microsoft edge"] = "Microsoft Edge",
        ["msedge"] = "Microsoft Edge",
        ["windows terminal"] = "Windows Terminal",
        ["terminal"] = "Windows Terminal",
        ["powershell"] = "PowerShell",
        ["windows powershell"] = "PowerShell",
        ["chrome"] = "Google Chrome",
        ["google chrome"] = "Google Chrome",
        ["brave"] = "Brave Browser",
        ["brave browser"] = "Brave Browser",
        ["firefox"] = "Firefox",
        ["vscode"] = "Visual Studio Code",
        ["vs code"] = "Visual Studio Code",
        ["visual studio code"] = "Visual Studio Code",
        ["slack"] = "Slack",
        ["discord"] = "Discord",
        ["spotify"] = "Spotify",
        ["zoom"] = "Zoom",
        ["teams"] = "Microsoft Teams",
        ["microsoft teams"] = "Microsoft Teams",
        ["calculator"] = "Calculator",
        ["settings"] = "Settings",
        ["paint"] = "Paint",
        ["word"] = "Microsoft Word",
        ["microsoft word"] = "Microsoft Word",
        ["excel"] = "Microsoft Excel",
        ["microsoft excel"] = "Microsoft Excel",
        ["outlook"] = "Microsoft Outlook",
        ["microsoft outlook"] = "Microsoft Outlook",
        ["notion"] = "Notion",
        ["obsidian"] = "Obsidian",
        ["figma"] = "Figma",
        ["steam"] = "Steam",
        ["telegram"] = "Telegram",
        ["whatsapp"] = "WhatsApp",
        ["whats app"] = "WhatsApp",
        ["safari"] = "Safari",
        ["arc"] = "Arc",
        ["notes"] = "Notes",
        ["mail"] = "Mail",
        ["messages"] = "Messages",
        ["imessage"] = "Messages",
        ["finder"] = "Finder"
    };

    private static readonly Dictionary<string, string> KnownUrlToDisplayName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["https://x.com"] = "X",
        ["https://youtube.com"] = "YouTube",
        ["https://mail.google.com"] = "Gmail",
        ["https://github.com"] = "GitHub",
        ["https://reddit.com"] = "Reddit",
        ["https://linkedin.com"] = "LinkedIn",
        ["https://chatgpt.com"] = "ChatGPT",
        ["https://claude.ai"] = "Claude",
        ["https://google.com"] = "Google",
        ["https://calendar.google.com"] = "Google Calendar",
        ["https://www.crazygames.com"] = "CrazyGames",
        ["https://www.twitch.tv"] = "Twitch",
        ["https://www.netflix.com"] = "Netflix",
        ["https://www.amazon.com"] = "Amazon",
        ["https://www.instagram.com"] = "Instagram",
        ["https://en.wikipedia.org"] = "Wikipedia",
        ["https://linear.app"] = "Linear",
        ["https://vercel.com"] = "Vercel",
        ["https://dashboard.stripe.com"] = "Stripe",
        ["https://docs.google.com"] = "Google Docs",
        ["https://drive.google.com"] = "Google Drive",
        ["https://sheets.google.com"] = "Google Sheets",
        ["https://www.canva.com"] = "Canva"
    };

    private static readonly string[] CommandNavPrefixes =
    [
        "open up ", "open ", "go onto ", "go on ", "go to ", "head to ",
        "navigate to ", "take me to ", "switch to ", "pull up ", "bring up ",
        "launch ", "start ", "visit ", "get on "
    ];

    private static readonly char[] EdgeTrimChars = [' ', '\t', '\r', '\n', '.', '!', '?', ',', ';', ':'];

    public static StatusPillPlacement ParsePlacement(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "topleft" or "top_left" or "top-left" or "left" => StatusPillPlacement.TopLeft,
            "topright" or "top_right" or "top-right" or "right" => StatusPillPlacement.TopRight,
            _ => StatusPillPlacement.TopCenter
        };

    public static string ToWireValue(StatusPillPlacement placement) => placement switch
    {
        StatusPillPlacement.TopLeft => "topLeft",
        StatusPillPlacement.TopRight => "topRight",
        _ => "topCenter"
    };

    public static string DisplayName(StatusPillPlacement placement) => placement switch
    {
        StatusPillPlacement.TopLeft => "Top Left",
        StatusPillPlacement.TopRight => "Top Right",
        _ => "Top Center"
    };

    /// <summary>
    /// Resolves the floating status pill title strictly within the fixed vocabulary.
    /// </summary>
    public static string ResolvedStatusTitle(
        JarvisPhase phase,
        string? liveStatusText,
        bool isScreenRecording,
        int? recordingCountdown,
        bool isGuideActive,
        string? guideProgressLabel,
        string? liveStatusTarget = "",
        string? errorLabel = null,
        bool pausedByUserTakeover = false)
    {
        if (recordingCountdown is > 0)
            return $"Recording in {recordingCountdown.Value}\u2026";
        if (isScreenRecording && phase == JarvisPhase.Sleeping)
            return "Recording";

        // Paused by user takeover takes priority over idle/undo states.
        if (phase == JarvisPhase.Paused || (pausedByUserTakeover && phase is JarvisPhase.Sleeping or JarvisPhase.Acting))
            return PausePolicy.PausedStatusLabel;

        // A recent failure owns the pill until dismissed or new activity begins.
        if (errorLabel is not null && phase is JarvisPhase.Error or JarvisPhase.Sleeping)
        {
            var clean = errorLabel.Trim();
            if (clean.Length == 0) return "Error";
            return clean.Length <= 24 ? clean : clean[..24];
        }

        switch (phase)
        {
            case JarvisPhase.Listening:
                return "Listening";
            case JarvisPhase.Thinking:
                return "Thinking";
            case JarvisPhase.Acting:
            {
                var live = (liveStatusText ?? string.Empty).Trim();
                if (!AllowedActingLabels.Contains(live))
                    return "Working";
                if (live == "Opening" && SanitizedPillTarget(liveStatusTarget) is { } target)
                    return $"Opening {target}";
                return live;
            }
            case JarvisPhase.Confirming:
                return "Confirm action";
            case JarvisPhase.Error:
                return "Error";
            case JarvisPhase.Paused:
                return PausePolicy.PausedStatusLabel;
            case JarvisPhase.Sleeping:
                return isGuideActive ? $"Guide {guideProgressLabel}" : "Working";
            default:
                return "Working";
        }
    }

    /// <summary>
    /// Accepts only short, plain names (2-24 chars of letters, digits, space, period, hyphen) for the pill.
    /// </summary>
    public static string? SanitizedPillTarget(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length is < 2 or > 24)
            return null;

        foreach (char c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c is ' ' or '.' or '-'))
                return null;
        }
        return trimmed;
    }

    /// <summary>
    /// Resolves a known app or site name from a fixed allowlist table only, never echoing arbitrary transcript text.
    /// </summary>
    public static string? KnownTargetInCommand(string? command)
    {
        var low = (command ?? string.Empty).ToLowerInvariant().Trim(EdgeTrimChars);
        if (low.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low))
            return null;

        foreach (var polite in new[] { "please ", "can you ", "could you ", "would you " })
        {
            if (low.StartsWith(polite, StringComparison.Ordinal))
            {
                low = low[polite.Length..].TrimStart();
                break;
            }
        }

        static string? LabelForTarget(SpeculativeTarget? target)
        {
            if (target is null) return null;
            if (target.Kind == SpeculativeTargetKind.App)
                return SanitizedPillTarget(target.Value);
            if (KnownUrlToDisplayName.TryGetValue(target.Value, out var knownName))
                return SanitizedPillTarget(knownName);
            return null;
        }

        if (LabelForTarget(VoiceCommandParsers.ExtractSpeculativeTarget(low)) is { } lead)
            return lead;

        foreach (var prefix in CommandNavPrefixes)
        {
            if (!low.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var rest = low[prefix.Length..].Trim(EdgeTrimChars);
            foreach (var article in new[] { "the ", "my " })
            {
                if (rest.StartsWith(article, StringComparison.Ordinal))
                {
                    rest = rest[article.Length..].TrimStart();
                    break;
                }
            }

            var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length is >= 1 and <= 2 && KnownPillTargetLabels.TryGetValue(rest, out var known))
                return SanitizedPillTarget(HostLabel(known));

            // Multi-step command starting with "<prefix> <known target> and/then/to ..."
            if (words.Length >= 3)
            {
                var twoWord = $"{words[0]} {words[1]}";
                if (KnownPillTargetLabels.TryGetValue(twoWord, out var known2))
                    return SanitizedPillTarget(HostLabel(known2));
                if (KnownPillTargetLabels.TryGetValue(words[0], out var known1) &&
                    words[1] is "and" or "then" or "to" or "for")
                    return SanitizedPillTarget(HostLabel(known1));
            }
        }

        return null;
    }

    // The shared label table names the Windows terminal; on Linux the same words open the desktop's terminal.
    private static string HostLabel(string label) =>
        HostPlatform.IsLinux && string.Equals(label, "Windows Terminal", StringComparison.Ordinal)
            ? HostPlatform.TerminalAppName
            : label;

    /// <summary>
    /// True when the compact Undo chip should own the pill instead of the full orb/status bar.
    /// Error, user-takeover pause, active confirmation, recording, and guide ALWAYS take priority.
    /// </summary>
    public static bool ShowsUndoChipOnly(
        JarvisPhase phase,
        bool canUndoLastTask,
        bool hasPendingConfirmation,
        bool isScreenRecording,
        int? recordingCountdown,
        bool isGuideActive,
        string? errorPillLabel,
        bool pausedByUserTakeover) =>
        canUndoLastTask
        && phase == JarvisPhase.Sleeping
        && !hasPendingConfirmation
        && !isScreenRecording
        && (recordingCountdown ?? 0) == 0
        && !isGuideActive
        && string.IsNullOrWhiteSpace(errorPillLabel)
        && !pausedByUserTakeover;

    /// <summary>
    /// True when any higher-priority pill content (active phase, error, user pause, confirmation, undo,
    /// recording, or guide) must take the pill instead of the open-mic indicator.
    /// </summary>
    public static bool HasBlockingPillContent(
        JarvisPhase phase,
        bool hasPendingConfirmation,
        bool isScreenRecording,
        int? recordingCountdown,
        bool canUndoLastTask,
        string? errorPillLabel,
        bool pausedByUserTakeover,
        bool isGuideActive) =>
        phase is JarvisPhase.Listening
            or JarvisPhase.Thinking
            or JarvisPhase.Acting
            or JarvisPhase.Confirming
            or JarvisPhase.Error
            or JarvisPhase.Paused
        || hasPendingConfirmation
        || isScreenRecording
        || (recordingCountdown ?? 0) > 0
        || canUndoLastTask
        || !string.IsNullOrWhiteSpace(errorPillLabel)
        || pausedByUserTakeover
        || isGuideActive;

    /// <summary>
    /// True when the compact open-mic indicator should be shown (awake for follow-ups without wake word,
    /// sleeping, listening enabled, not locked, and no higher-priority pill content).
    /// </summary>
    public static bool ShowsOpenMicIndicator(
        JarvisPhase phase,
        bool isSessionAwake,
        bool isListeningEnabled,
        bool isPausedForLock,
        bool hasOtherPillContent) =>
        phase == JarvisPhase.Sleeping
        && isSessionAwake
        && isListeningEnabled
        && !isPausedForLock
        && !hasOtherPillContent;

    /// <summary>
    /// Resolves the single authoritative visual mode for the unified morphing top bar:
    /// 1. Pending confirmation (SafetyGate) always wins so approval UI is never occluded
    /// 2. Inline typing / mid-task steering when the user opened the text bar
    /// 3. Compact Undo chip (only when sleeping and no error/pause/confirm/recording/guide)
    /// 4. Working bar (active phases, error, pause, recording, or guide)
    /// 5. Ready bar with active open-mic indicator (always visible while awake for follow-ups)
    /// 6. Resting Ready bar when <paramref name="alwaysShowCommandBar"/> is true, else Hidden
    /// </summary>
    public static UnifiedBarDisplayMode ResolveUnifiedBarMode(
        JarvisPhase phase,
        bool isTypingMode,
        bool hasRunningTask,
        bool alwaysShowCommandBar,
        bool isSessionAwake,
        bool isListeningEnabled,
        bool isPausedForLock,
        bool hasPendingConfirmation,
        bool isScreenRecording,
        int? recordingCountdown,
        bool canUndoLastTask,
        string? errorPillLabel,
        bool pausedByUserTakeover,
        bool isGuideActive)
    {
        if (hasPendingConfirmation)
            return UnifiedBarDisplayMode.Working;

        if (isTypingMode)
            return hasRunningTask
                ? UnifiedBarDisplayMode.TypingSteering
                : UnifiedBarDisplayMode.Typing;

        if (ShowsUndoChipOnly(
                phase,
                canUndoLastTask,
                hasPendingConfirmation: false,
                isScreenRecording,
                recordingCountdown,
                isGuideActive,
                errorPillLabel,
                pausedByUserTakeover))
        {
            return UnifiedBarDisplayMode.UndoChip;
        }

        if (HasBlockingPillContent(
                phase,
                hasPendingConfirmation: false,
                isScreenRecording,
                recordingCountdown,
                canUndoLastTask,
                errorPillLabel,
                pausedByUserTakeover,
                isGuideActive))
        {
            return UnifiedBarDisplayMode.Working;
        }

        if (ShowsOpenMicIndicator(
                phase,
                isSessionAwake,
                isListeningEnabled,
                isPausedForLock,
                hasOtherPillContent: false))
        {
            return UnifiedBarDisplayMode.ReadyOpenMic;
        }

        return alwaysShowCommandBar
            ? UnifiedBarDisplayMode.Ready
            : UnifiedBarDisplayMode.Hidden;
    }

    /// <summary>
    /// Left edge of the pill window for a placement slot on the given monitor bounds.
    /// </summary>
    public static double PanelOriginX(
        StatusPillPlacement placement,
        RectD screenFrame,
        double panelWidth,
        double margin = 8.0) => placement switch
    {
        StatusPillPlacement.TopLeft => screenFrame.Left + margin,
        StatusPillPlacement.TopRight => screenFrame.Right - panelWidth - margin,
        _ => screenFrame.MidX - panelWidth * 0.5
    };

    /// <summary>
    /// Snaps a dragged pill center X coordinate to the left, center, or right third of the monitor.
    /// </summary>
    public static StatusPillPlacement PlacementForCenterX(double centerX, RectD screenFrame)
    {
        if (screenFrame.Width <= 0)
            return StatusPillPlacement.TopCenter;
        double fraction = (centerX - screenFrame.Left) / screenFrame.Width;
        if (fraction < 1.0 / 3.0) return StatusPillPlacement.TopLeft;
        if (fraction > 2.0 / 3.0) return StatusPillPlacement.TopRight;
        return StatusPillPlacement.TopCenter;
    }

    /// <summary>
    /// Selects the display currently in use (the one containing the pointer, falling back to primary).
    /// </summary>
    public static RectD? ScreenFrameInUse(PointD mouseLocation, IReadOnlyList<RectD> screenFrames)
    {
        if (screenFrames is null || screenFrames.Count == 0)
            return null;

        foreach (var frame in screenFrames)
        {
            if (frame.Contains(mouseLocation))
                return frame;
        }
        return screenFrames[0];
    }
}
