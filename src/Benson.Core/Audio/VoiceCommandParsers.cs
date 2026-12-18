using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Benson.Core.Models;
using Benson.Core.Networking;

namespace Benson.Core.Audio;

/// <summary>
/// Full parsed live-scroll step list used by streaming partial scroll handling.
/// </summary>
public sealed record LiveScrollParseResult(IReadOnlyList<LiveScrollCommand> Steps, bool IsPureScroll);

/// <summary>
/// Pure zero-LLM parsers for voice commands, sleep/stop/confirm intents, live scroll,
/// live dictation, smart dictation cleanup, speculative targets, and refinement gating.
/// </summary>
public static class VoiceCommandParsers
{
    private static readonly char[] EdgePunctChars = ['.', '!', '?', ',', ';', ':', ' ', '\t', '\r', '\n'];
    private static readonly char[] SentencePunctChars = [',', '.', '!', '?', ';', ':'];

    private static readonly HashSet<string> TrailingContinuationWordSet = new(StringComparer.Ordinal)
    {
        "about", "and", "or", "to", "for", "with", "the", "a", "an",
        "in", "on", "of", "that", "which", "saying", "where", "from", "into", "like", "my",
        "your", "our", "his", "her", "their", "this", "these", "those", "then", "but", "so", "if", "at", "by",
        "open", "go", "search", "find", "click", "type", "send", "play", "show", "tell", "check",
        "best", "top", "latest", "newest", "new", "first", "second", "last", "next", "most",
        "some", "any", "good", "great", "cheapest", "fastest", "nearest",
        "uh", "um", "umm", "er", "erm", "hmm"
    };

    public static IReadOnlySet<string> TrailingContinuationWords => TrailingContinuationWordSet;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "stop", "abort", "halt", "freeze"
    };

    private static readonly HashSet<string> ConfirmWords = new(StringComparer.Ordinal)
    {
        "confirm", "confirm action", "approve", "approved", "go ahead"
    };

    private static readonly HashSet<string> DenyWords = new(StringComparer.Ordinal)
    {
        "cancel", "no", "stop", "abort", "never mind", "deny"
    };

    private static readonly HashSet<string> BlockedStopPredecessors = new(StringComparer.Ordinal)
    {
        "don't", "dont", "not", "never", "without",
        "the", "a", "that", "this", "click", "press", "hit", "tap", "push"
    };

    private static readonly string[] UnambiguousSleepPhrases =
    [
        "stop listening", "pause listening", "quit listening", "turn off listening",
        "don't listen", "do not listen", "no more listening",
        "go to sleep", "go sleep", "sleep now", "sleep mode",
        "go dormant", "go on standby", "go standby", "mute yourself"
    ];

    private static readonly HashSet<string> ExactSleepSet = new(StringComparer.Ordinal)
    {
        "stop listening", "pause listening", "quit listening", "turn off listening",
        "don't listen", "do not listen", "no more listening",
        "sleep", "go to sleep", "go sleep", "sleep mode",
        "dormant", "go dormant", "standby", "go standby", "go on standby",
        "mute yourself", "be quiet"
    };

    private static readonly string[] LiveDictationBoxNounsSorted =
    [
        "address bar", "comment box", "message box", "search bar", "search box",
        "reply box", "chat box", "text box", "composer", "chatbox", "comment",
        "message", "subject", "textbox", "prompt", "search", "field", "input",
        "notes", "reply", "url bar", "chat", "note", "bar", "box"
    ];

    private static readonly HashSet<string> ScreenRecordStopPhrases = new(StringComparer.Ordinal)
    {
        "stop screen recording", "stop the screen recording", "stop recording",
        "stop recording my screen", "stop recording the screen",
        "end screen recording", "end the screen recording", "end recording",
        "finish screen recording", "save screen recording"
    };

    private static readonly Dictionary<string, int> NumberWords = new(StringComparer.Ordinal)
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
        ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10,
        ["fifteen"] = 15, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40,
        ["forty-five"] = 45, ["sixty"] = 60
    };

    private static readonly Regex CountdownDigitRegex = new(
        @"(?:in|with a|after|wait)\s+(\d{1,2})\s*(?:s|sec|secs|second|seconds)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CountdownWordRegex = new(
        @"(?:in|with a|after|wait)\s+([a-z\-]+)\s*(?:sec|secs|second|seconds)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CountdownSuffixDigitRegex = new(
        @"(\d{1,2})\s*(?:second|sec)\s+(?:wait|delay|countdown|timer)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CountdownSuffixWordRegex = new(
        @"([a-z\-]+)\s+(?:second|sec)\s+(?:wait|delay|countdown|timer)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SpeculativeMultiRegex = new(
        @"^(?:please\s+|can you\s+|could you\s+|would you\s+|i want you to\s+)?(?:open up|open|go onto|go on|go to|head to|navigate to|take me to|switch to|pull up|bring up|launch|start|visit|get on)\s+(?:the\s+|my\s+)?([a-z0-9 .]{1,24}?)\s+(?:and|then|to|so)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SpeculativeDirectRegex = new(
        @"^(?:please\s+|can you\s+|could you\s+|would you\s+|i want you to\s+)?(?:open up|open|go onto|go on|go to|head to|navigate to|take me to|switch to|pull up|bring up|launch|start|visit|get on)\s+(?:the\s+|my\s+)?([a-z0-9.\-]+(?:\s+[a-z0-9.\-]+)?)\s+\S+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ScratchThatRegex = new(
        @"\bscratch\s+that\b[,.!?]*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> KnownUrlMap = new(StringComparer.Ordinal)
    {
        ["x"] = "https://x.com",
        ["twitter"] = "https://x.com",
        ["x.com"] = "https://x.com",
        ["youtube"] = "https://youtube.com",
        ["gmail"] = "https://mail.google.com",
        ["github"] = "https://github.com",
        ["reddit"] = "https://reddit.com",
        ["linkedin"] = "https://linkedin.com",
        ["chatgpt"] = "https://chatgpt.com",
        ["claude"] = "https://claude.ai",
        ["google"] = "https://google.com",
        ["calendar"] = "https://calendar.google.com",
        ["google calendar"] = "https://calendar.google.com",
        ["crazygames"] = "https://www.crazygames.com",
        ["crazy games"] = "https://www.crazygames.com",
        ["twitch"] = "https://www.twitch.tv",
        ["netflix"] = "https://www.netflix.com",
        ["amazon"] = "https://www.amazon.com",
        ["instagram"] = "https://www.instagram.com",
        ["wikipedia"] = "https://en.wikipedia.org",
        ["linear"] = "https://linear.app",
        ["vercel"] = "https://vercel.com",
        ["stripe"] = "https://dashboard.stripe.com",
        ["google docs"] = "https://docs.google.com",
        ["google drive"] = "https://drive.google.com",
        ["google sheets"] = "https://sheets.google.com",
        ["canva"] = "https://www.canva.com"
    };

    private static readonly string[] SafeTlds =
    [
        ".com", ".ai", ".io", ".org", ".dev", ".app", ".gg", ".tv", ".co", ".net"
    ];

    private static readonly Dictionary<string, string> KnownAppMap = new(StringComparer.Ordinal)
    {
        // Windows-friendly apps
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
        // macOS parity
        ["safari"] = "Safari",
        ["arc"] = "Arc",
        ["notes"] = "Notes",
        ["mail"] = "Mail",
        ["messages"] = "Messages",
        ["imessage"] = "Messages",
        ["finder"] = "Finder"
    };

    private static readonly HashSet<string> TrivialLocalCommands = new(StringComparer.Ordinal)
    {
        "stop", "abort", "halt", "stop listening", "jarvis stop listening", "benson stop listening", "go to sleep", "sleep",
        "new session", "clear drawings", "clear screen", "copy", "copy that", "paste", "paste that",
        "undo", "undo that", "undo all of that", "rewind that", "undo what you just did", "undo everything",
        "redo", "redo that", "select all", "save", "save file",
        "new tab", "open new tab", "open a new tab", "open another tab",
        "new terminal tab", "open new terminal tab", "open a new terminal tab", "open another terminal tab",
        "open a new tab in terminal", "open a new terminal tab in the terminal",
        "new window", "open new window", "open a new window", "new terminal window", "open a new terminal window",
        "close tab", "close this tab", "next tab", "previous tab", "reopen tab", "reopen closed tab",
        "zoom in", "zoom out", "reset zoom", "refresh", "reload", "reload page", "go back", "go forward",
        "copy link", "copy url", "new incognito window", "new private window",
        "minimize window", "hide app", "hide window", "tile left", "tile right", "snap left", "snap right", "maximize window",
        "pause video", "resume video", "play video", "pause music", "resume music", "next track", "previous track",
        "skip forward", "rewind", "skip back", "go back 10 seconds", "skip 10 seconds",
        "full screen", "fullscreen", "go full screen", "exit full screen", "captions on", "captions off", "toggle captions",
        "scroll down", "scroll up", "page down", "page up", "volume up", "volume down", "mute", "mute audio", "unmute", "unmute audio",
        "brightness up", "brightness down", "toggle dark mode", "dark mode on", "dark mode off", "light mode", "take a screenshot",
        "voice off", "voice pico", "voice nano", "voice clear"
    };

    private static readonly string[] NavPrefixes =
    [
        "open up ", "open ", "go onto ", "go on ", "go to ", "head to ",
        "navigate to ", "take me to ", "switch to ", "pull up ", "bring up ",
        "launch ", "start ", "visit ", "show me ", "get on ",
        "close out of ", "close out ", "close ", "quit ", "exit ",
        "shut down ", "shut ", "kill ", "get rid of ", "leave "
    ];

    private static readonly string[] SkipCloudNavPrefixes =
    [
        "open up ", "open ", "go onto ", "go on ", "go to ", "head to ",
        "navigate to ", "take me to ", "switch to ", "pull up ", "bring up ",
        "launch ", "start ", "visit ", "close out of ", "close out ", "close ",
        "quit ", "exit ", "kill "
    ];

    private static readonly string[] MultiStepCues =
    [
        " and ", " then ", " to ", " say ", " message ", " post ", " send ",
        " search ", " write ", " reply ", " find ", " make ", " play ", " click ",
        " watch ", " check ", " type ", " scroll ", " close ", " create ", " switch ",
        " pause ", " press ", " hit ", " select ", " copy ", " paste ", " tab "
    ];

    private static readonly HashSet<string> StandaloneFillers = new(StringComparer.Ordinal)
    {
        "um", "umm", "ummm", "uh", "uhh", "uhhh", "er", "erm", "hmm", "hmmm", "ah"
    };

    private static readonly HashSet<string> MeridiemAndUnits = new(StringComparer.Ordinal)
    {
        "am", "pm", "a.m.", "p.m.", "o'clock", "oclock", "thirty", "fifteen", "forty", "fifty",
        "percent", "dollars", "bucks", "minutes", "mins", "hours", "hrs", "seconds", "days", "weeks", "months"
    };

    private static readonly HashSet<string> NumericLeadWords = new(StringComparer.Ordinal)
    {
        "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "next", "this", "last"
    };

    private static readonly Dictionary<string, string> ContractionFixes = new(StringComparer.Ordinal)
    {
        ["i"] = "I", ["i'm"] = "I'm", ["i'll"] = "I'll", ["i've"] = "I've", ["i'd"] = "I'd"
    };

    private static readonly HashSet<string> QuestionStarters = new(StringComparer.Ordinal)
    {
        "what", "where", "when", "who", "why", "how", "is", "are", "was", "were",
        "do", "does", "did", "can", "could", "would", "will", "should"
    };

    private static readonly HashSet<string> CancelWatcherPhrases = new(StringComparer.Ordinal)
    {
        "cancel watchers", "cancel watcher", "cancel all watchers",
        "stop watching", "stop watcher", "stop all watchers",
        "clear watchers", "cancel alert", "cancel screen watcher"
    };

    private static readonly HashSet<string> ForgetMemoryPhrases = new(StringComparer.Ordinal)
    {
        "forget my memory", "clear my memory", "wipe my memory",
        "erase my memory", "delete my memory", "reset my memory"
    };

    private static readonly string[] RememberPrefixes =
    [
        "remember that ", "remember i ", "remember my ", "remember to always ",
        "save to memory that ", "save to memory "
    ];

    private static readonly HashSet<string> EffortTopicCues = new(StringComparer.Ordinal)
    {
        "reasoning", "effort", "thinking", "intelligence", "brain"
    };

    private static readonly HashSet<string> SeekFillerWords = new(StringComparer.Ordinal)
    {
        "uh", "um", "umm", "er", "erm", "ah", "hmm", "so", "okay", "ok", "hey", "well"
    };

    private static readonly string[] SeekRejectCues =
    [
        " and ", " then ", "open ", "switch to ", "volume", "brightness", "zoom", "battery", "discount", "off "
    ];

    private static readonly string[] SeekIntentCues =
    [
        "go to ", "jump to ", "skip to ", "seek to ", "scrub to ",
        "take me to ", "move to ", "start from ", "restart ",
        "halfway", "half way", "middle of", "beginning of", "start of the video"
    ];

    private static readonly (string[] Patterns, int Digit)[] SeekExactTens =
    [
        (["10%", "10 percent", "ten percent"], 1),
        (["20%", "20 percent", "twenty percent"], 2),
        (["30%", "30 percent", "thirty percent"], 3),
        (["40%", "40 percent", "forty percent"], 4),
        (["60%", "60 percent", "sixty percent"], 6),
        (["70%", "70 percent", "seventy percent"], 7),
        (["80%", "80 percent", "eighty percent"], 8),
        (["90%", "90 percent", "ninety percent"], 9)
    ];

    private static readonly string[] SystemAudioCues =
    [
        "what did they just say", "what did he just say", "what did she just say",
        "what did they say", "what was just said", "what did that say",
        "last 90 seconds", "last 60 seconds", "last 30 seconds", "last 120 seconds",
        "last minute", "last 2 minutes", "last two minutes", "last 3 minutes", "last three minutes",
        "fact-check what", "fact check what", "clip that quote",
        "summarize the call", "summarize what they said", "transcribe what they said"
    ];

    static VoiceCommandParsers()
    {
        Array.Sort(LiveDictationBoxNounsSorted, (a, b) => b.Length.CompareTo(a.Length));
    }

    public static ScreenRecordingCommand? ParseScreenRecordingCommand(string raw)
    {
        var low = (raw ?? string.Empty).ToLowerInvariant().Trim(EdgePunctChars);
        if (low.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return null;

        if (ScreenRecordStopPhrases.Contains(low))
        {
            return new ScreenRecordingCommand(ScreenRecordingAction.Stop);
        }

        bool mentionsRecording =
            low.Contains("screen recording", StringComparison.Ordinal) ||
            low.Contains("record my screen", StringComparison.Ordinal) ||
            low.Contains("record the screen", StringComparison.Ordinal) ||
            low.Contains("recording my screen", StringComparison.Ordinal) ||
            low.Contains("recording the screen", StringComparison.Ordinal);
        if (!mentionsRecording) return null;

        bool hasStartIntent =
            low.Contains("start", StringComparison.Ordinal) ||
            low.Contains("begin", StringComparison.Ordinal) ||
            low.Contains("record my screen", StringComparison.Ordinal) ||
            low.Contains("record the screen", StringComparison.Ordinal);
        if (!hasStartIntent) return null;

        var m = CountdownDigitRegex.Match(low);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs) && secs >= 1)
        {
            return new ScreenRecordingCommand(ScreenRecordingAction.Start, Math.Min(60, secs));
        }

        m = CountdownWordRegex.Match(low);
        if (m.Success && NumberWords.TryGetValue(m.Groups[1].Value, out secs))
        {
            return new ScreenRecordingCommand(ScreenRecordingAction.Start, Math.Clamp(secs, 1, 60));
        }

        m = CountdownSuffixDigitRegex.Match(low);
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out secs) && secs >= 1)
        {
            return new ScreenRecordingCommand(ScreenRecordingAction.Start, Math.Min(60, secs));
        }

        m = CountdownSuffixWordRegex.Match(low);
        if (m.Success && NumberWords.TryGetValue(m.Groups[1].Value, out secs))
        {
            return new ScreenRecordingCommand(ScreenRecordingAction.Start, Math.Clamp(secs, 1, 60));
        }

        return new ScreenRecordingCommand(ScreenRecordingAction.Start, 0);
    }

    public static bool IsCancelWatchersCommand(string raw)
    {
        var low = (raw ?? string.Empty).ToLowerInvariant().Trim(EdgePunctChars);
        return CancelWatcherPhrases.Contains(low);
    }

    public static LocalWatchSpec? ParseWatchCommand(string raw)
    {
        var cleaned = (raw ?? string.Empty).Trim(EdgePunctChars);
        var low = cleaned.ToLowerInvariant();
        if (low.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return null;

        string[] alertPrefixes =
        [
            "tell me when ", "alert me when ", "notify me when ",
            "let me know when ", "ping me when ", "watch until "
        ];
        foreach (var prefix in alertPrefixes)
        {
            if (!low.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var cond = cleaned[prefix.Length..].Trim(EdgePunctChars);
            if (cond.Length == 0) continue;
            var condLow = cond.ToLowerInvariant();
            if (condLow.Contains("finish", StringComparison.Ordinal) ||
                condLow.Contains("done", StringComparison.Ordinal) ||
                condLow.Contains("complete", StringComparison.Ordinal) ||
                condLow.Contains("build", StringComparison.Ordinal) ||
                condLow.Contains("download", StringComparison.Ordinal) ||
                condLow.Contains("export", StringComparison.Ordinal))
            {
                return new LocalWatchSpec(cond, WatchTriggerKind.VisuallyFinished);
            }
            var quoted = ExtractQuotedOrKeyword(cond);
            if (quoted is not null)
            {
                return new LocalWatchSpec(cond, WatchTriggerKind.OcrKeyword, quoted);
            }
            return new LocalWatchSpec(cond, WatchTriggerKind.VisuallyFinished);
        }

        int whenIdx = low.IndexOf(" when ", StringComparison.Ordinal);
        if (whenIdx >= 0)
        {
            var actionPart = cleaned[..whenIdx].Trim(EdgePunctChars);
            var condPart = cleaned[(whenIdx + 6)..].Trim(EdgePunctChars);
            var actionLow = actionPart.ToLowerInvariant();
            if ((actionLow.StartsWith("click ", StringComparison.Ordinal) ||
                 actionLow.StartsWith("press ", StringComparison.Ordinal) ||
                 actionLow.StartsWith("open ", StringComparison.Ordinal)) &&
                condPart.Length > 0)
            {
                var targetWord = actionLow.StartsWith("click ", StringComparison.Ordinal)
                    ? actionPart[6..].Trim(EdgePunctChars)
                    : (ExtractQuotedOrKeyword(condPart) ?? condPart);
                if (targetWord.Length > 0 && targetWord.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3)
                {
                    return new LocalWatchSpec($"{actionPart} when {condPart}", WatchTriggerKind.OcrKeyword, targetWord, actionPart);
                }
            }
        }

        return null;
    }

    private static string? ExtractQuotedOrKeyword(string cond)
    {
        foreach (char quote in new[] { '"', '\'' })
        {
            var parts = cond.Split(quote);
            if (parts.Length >= 3)
            {
                var inner = parts[1].Trim();
                if (inner.Length > 0) return inner;
            }
        }
        var low = cond.ToLowerInvariant();
        foreach (var cue in new[] { "says ", "shows ", "appears " })
        {
            int idx = low.IndexOf(cue, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var tail = cond[(idx + cue.Length)..].Trim();
                if (tail.Length > 0 && tail.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 4)
                    return tail;
            }
        }
        return null;
    }

    public static MemoryVoiceCommand? ParseMemoryCommand(string raw)
    {
        var cleaned = (raw ?? string.Empty).Trim(EdgePunctChars);
        var low = cleaned.ToLowerInvariant();
        if (ForgetMemoryPhrases.Contains(low))
        {
            return new MemoryVoiceCommand(MemoryCommandKind.ForgetAll);
        }
        foreach (var prefix in RememberPrefixes)
        {
            if (!low.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var fact = prefix is "remember i " or "remember my "
                ? cleaned["remember ".Length..].Trim()
                : cleaned[prefix.Length..].Trim();
            if (fact.Length >= 3)
            {
                return new MemoryVoiceCommand(MemoryCommandKind.Remember, fact);
            }
        }
        return null;
    }

    public static EffortVoiceCommand? ParseEffortVoiceCommand(string raw)
    {
        var low = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (low.Length == 0) return null;
        var words = SplitLettersToSet(low);
        if (!words.Overlaps(EffortTopicCues)) return null;
        if (low.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 12) return null;

        if (low.Contains("extra high", StringComparison.Ordinal) || low.Contains("x high", StringComparison.Ordinal) ||
            words.Contains("xhigh") || words.Contains("max") || words.Contains("maximum") ||
            words.Contains("highest") || words.Contains("ultra"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Absolute, ReasoningEffortLevel.Max);
        }
        if (words.Contains("lowest") || words.Contains("minimum") || words.Contains("min") ||
            words.Contains("none") || words.Contains("off") || words.Contains("fastest"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Absolute, ReasoningEffortLevel.Lowest);
        }
        if (words.Contains("medium") || words.Contains("normal") || words.Contains("balanced") || words.Contains("mid"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Absolute, ReasoningEffortLevel.Medium);
        }
        if (words.Contains("high"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Absolute, ReasoningEffortLevel.High);
        }
        if (words.Contains("low"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Absolute, ReasoningEffortLevel.Low);
        }

        if (words.Contains("increase") || words.Contains("higher") || words.Contains("more") ||
            words.Contains("up") || words.Contains("bump") || words.Contains("boost"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Relative, Delta: 1);
        }
        if (words.Contains("decrease") || words.Contains("lower") || words.Contains("less") ||
            words.Contains("down") || words.Contains("reduce"))
        {
            return new EffortVoiceCommand(EffortCommandKind.Relative, Delta: -1);
        }

        return null;
    }

    public static int? ParseYouTubeSeekDigit(string raw)
    {
        var work = WakeWordMatcher.StripPoliteLead(raw ?? string.Empty).ToLowerInvariant().Trim(EdgePunctChars);
        if (work.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(work)) return null;

        var tokens = new List<string>(work.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        bool strippedFiller = false;
        while (tokens.Count > 0 && SeekFillerWords.Contains(tokens[0].Trim(EdgePunctChars)))
        {
            tokens.RemoveAt(0);
            strippedFiller = true;
        }
        if (strippedFiller && tokens.Count > 0 && tokens[0].Length == 1 && tokens[0] is not "a" and not "i")
        {
            tokens.RemoveAt(0);
        }

        work = WakeWordMatcher.StripPoliteLead(string.Join(' ', tokens)).ToLowerInvariant().Trim(EdgePunctChars);
        if (work.Length == 0 || work.Length > 80) return null;

        var padded = $" {work} ";
        foreach (var reject in SeekRejectCues)
        {
            if (padded.Contains(reject, StringComparison.Ordinal)) return null;
        }

        bool hasCue = false;
        foreach (var cue in SeekIntentCues)
        {
            if (work.Contains(cue, StringComparison.Ordinal))
            {
                hasCue = true;
                break;
            }
        }
        if (!hasCue) return null;

        if (work.Contains("halfway", StringComparison.Ordinal) || work.Contains("half way", StringComparison.Ordinal) ||
            work.Contains("middle of the video", StringComparison.Ordinal) || work.Contains("middle of this video", StringComparison.Ordinal) ||
            work.Contains("50%", StringComparison.Ordinal) || work.Contains("50 percent", StringComparison.Ordinal) ||
            work.Contains("fifty percent", StringComparison.Ordinal))
        {
            return 5;
        }
        if (work.Contains("restart the video", StringComparison.Ordinal) || work.Contains("restart video", StringComparison.Ordinal) ||
            work.Contains("restart this video", StringComparison.Ordinal) || work.Contains("start of the video", StringComparison.Ordinal) ||
            work.Contains("start of this video", StringComparison.Ordinal) || work.Contains("beginning of the video", StringComparison.Ordinal) ||
            work.Contains("beginning of this video", StringComparison.Ordinal) || padded.Contains(" 0%", StringComparison.Ordinal) ||
            padded.Contains(" 0 percent", StringComparison.Ordinal) || work.Contains("zero percent", StringComparison.Ordinal))
        {
            return 0;
        }
        if (work.Contains("three quarters", StringComparison.Ordinal) || work.Contains("three-quarters", StringComparison.Ordinal) ||
            work.Contains("75%", StringComparison.Ordinal) || work.Contains("75 percent", StringComparison.Ordinal))
        {
            return 7;
        }
        if ((work.Contains("quarter", StringComparison.Ordinal) || work.Contains("25%", StringComparison.Ordinal) || work.Contains("25 percent", StringComparison.Ordinal)) &&
            (work.Contains("video", StringComparison.Ordinal) || work.Contains("way through", StringComparison.Ordinal)))
        {
            return 2;
        }
        foreach (var (patterns, digit) in SeekExactTens)
        {
            foreach (var p in patterns)
            {
                if (padded.Contains(" " + p, StringComparison.Ordinal)) return digit;
            }
        }
        return null;
    }

    public static string? ParsePageFindQuery(string raw)
    {
        var cleaned = (raw ?? string.Empty).Trim(EdgePunctChars);
        var low = cleaned.ToLowerInvariant();
        foreach (var prefix in new[] { "find on page ", "find in page ", "search page for ", "search the page for ", "search on page for " })
        {
            if (low.StartsWith(prefix, StringComparison.Ordinal))
            {
                var q = cleaned[prefix.Length..].Trim(EdgePunctChars);
                return q.Length == 0 ? null : q;
            }
        }
        if (low.StartsWith("find ", StringComparison.Ordinal))
        {
            foreach (var suffix in new[] { " on this page", " on the page", " on page", " in this page", " in page" })
            {
                if (low.EndsWith(suffix, StringComparison.Ordinal))
                {
                    int bodyLen = cleaned.Length - 5 - suffix.Length;
                    if (bodyLen <= 0) return null;
                    var q = cleaned.Substring(5, bodyLen).Trim(EdgePunctChars);
                    return q.Length == 0 ? null : q;
                }
            }
        }
        return null;
    }

    public static LiveScrollCommand? ParseLiveScroll(string raw)
    {
        var parsed = ParseLiveScrollSteps(raw, lastDirection: null, inScrollFlow: false);
        if (parsed is null || parsed.Steps.Count == 0) return null;
        var last = parsed.Steps[^1];
        return new LiveScrollCommand(last.Direction, last.Magnitude, parsed.IsPureScroll);
    }

    public static LiveScrollParseResult? ParseLiveScrollSteps(string raw, ScrollDirection? lastDirection = null, bool inScrollFlow = false)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(trimmed)) return null;

        var rawTokens = trimmed.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var words = new List<string>(rawTokens.Length);
        foreach (var tok in rawTokens)
        {
            var cleaned = WakeWordMatcher.TrimWhitespaceAndPunctuation(tok, includeSymbols: true);
            if (cleaned.Length > 0) words.Add(cleaned);
        }
        if (words.Count == 0) return null;

        int? Match(int idx, params string[] phrase)
        {
            if (idx + phrase.Length > words.Count) return null;
            for (int k = 0; k < phrase.Length; k++)
            {
                if (!string.Equals(words[idx + k], phrase[k], StringComparison.Ordinal)) return null;
            }
            return idx + phrase.Length;
        }

        (ScrollMagnitude Mag, int NextIdx)? ConsumeModifier(int idx)
        {
            if (Match(idx, "all", "the", "way") is { } n) return (ScrollMagnitude.Extreme, n);
            if (Match(idx, "quite", "a", "lot") is { } n1) return (ScrollMagnitude.Large, n1);
            if (Match(idx, "a", "whole", "lot") is { } n2) return (ScrollMagnitude.Large, n2);
            if (Match(idx, "quite", "a", "bit") is { } n3) return (ScrollMagnitude.Large, n3);
            if (Match(idx, "a", "little", "bit") is { } n4) return (ScrollMagnitude.Small, n4);
            if (Match(idx, "a", "tiny", "bit") is { } n5) return (ScrollMagnitude.Small, n5);
            if (Match(idx, "a", "little") is { } n6) return (ScrollMagnitude.Small, n6);
            if (Match(idx, "little", "bit") is { } n7) return (ScrollMagnitude.Small, n7);
            if (Match(idx, "a", "bit") is { } n8) return (ScrollMagnitude.Small, n8);
            if (Match(idx, "a", "lot") is { } n9) return (ScrollMagnitude.Large, n9);
            if (Match(idx, "a", "bunch") is { } n10) return (ScrollMagnitude.Large, n10);
            if (Match(idx, "a", "ton") is { } n11) return (ScrollMagnitude.Large, n11);
            if (Match(idx, "so", "much") is { } n12) return (ScrollMagnitude.Large, n12);
            if (Match(idx, "really", "far") is { } n13) return (ScrollMagnitude.Large, n13);
            if (Match(idx, "way", "more") is not null) return (ScrollMagnitude.Large, idx + 1);
            if (idx >= words.Count) return null;
            return words[idx] switch
            {
                "slightly" or "little" or "bit" or "tiny" => (ScrollMagnitude.Small, idx + 1),
                "way" or "far" or "fast" or "much" or "lot" or "heaps" or "tons" => (ScrollMagnitude.Large, idx + 1),
                _ => null
            };
        }

        int i = 0;
        while (i < words.Count)
        {
            if (Match(i, "i", "would", "like", "you", "to") is { } n) { i = n; continue; }
            if (Match(i, "i", "want", "you", "to") is { } n1) { i = n1; continue; }
            if (Match(i, "i", "need", "you", "to") is { } n2) { i = n2; continue; }
            if (Match(i, "can", "you") is { } n3) { i = n3; continue; }
            if (Match(i, "could", "you") is { } n4) { i = n4; continue; }
            if (Match(i, "would", "you") is { } n5) { i = n5; continue; }
            if (Match(i, "will", "you") is { } n6) { i = n6; continue; }
            if (words[i] is "please" or "hey" or "okay" or "ok" or "alright" or "just") { i++; continue; }
            break;
        }

        var rawSteps = new List<(ScrollDirection Dir, ScrollMagnitude Mag)>();
        ScrollDirection? currentDir = inScrollFlow ? lastDirection : null;
        bool hasNonScrollRemainder = false;

        while (i < words.Count)
        {
            if (rawSteps.Count > 0 && words[i] is "and" or "then" or "please" or "now" or "just")
            {
                i++;
                continue;
            }

            if (Match(i, "page", "down") is { } pd)
            {
                currentDir = ScrollDirection.Down;
                rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Large));
                i = pd;
                continue;
            }
            if (Match(i, "page", "up") is { } pu)
            {
                currentDir = ScrollDirection.Up;
                rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Large));
                i = pu;
                continue;
            }

            int? keepScrollingEnd = Match(i, "keep", "scrolling");
            if (keepScrollingEnd is not null || words[i] is "scroll" or "scrolling")
            {
                int verbEnd = keepScrollingEnd ?? (i + 1);
                if ((Match(verbEnd, "to", "the", "top") ?? Match(verbEnd, "to", "top")) is { } tt)
                {
                    currentDir = ScrollDirection.Up;
                    rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Extreme));
                    i = tt;
                    continue;
                }
                if ((Match(verbEnd, "to", "the", "bottom") ?? Match(verbEnd, "to", "bottom")) is { } tb)
                {
                    currentDir = ScrollDirection.Down;
                    rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Extreme));
                    i = tb;
                    continue;
                }

                var preMod = ConsumeModifier(verbEnd);
                int dirPos = preMod?.NextIdx ?? verbEnd;
                (ScrollDirection Dir, int NextIdx)? parsedDir = null;
                if ((Match(dirPos, "back", "down") ?? Match(dirPos, "down")) is { } dn)
                    parsedDir = (ScrollDirection.Down, dn);
                else if ((Match(dirPos, "back", "up") ?? Match(dirPos, "up")) is { } un)
                    parsedDir = (ScrollDirection.Up, un);

                if (parsedDir is { } d)
                {
                    currentDir = d.Dir;
                    if (preMod is { } mod)
                    {
                        rawSteps.Add((d.Dir, mod.Mag));
                        i = d.NextIdx;
                        continue;
                    }
                    if ((Match(d.NextIdx, "to", "the", "bottom") ?? Match(d.NextIdx, "to", "bottom")) is { } b2)
                    {
                        rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Normal));
                        rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Extreme));
                        i = b2;
                        continue;
                    }
                    if ((Match(d.NextIdx, "to", "the", "top") ?? Match(d.NextIdx, "to", "top")) is { } t2)
                    {
                        rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Normal));
                        rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Extreme));
                        i = t2;
                        continue;
                    }
                    if (ConsumeModifier(d.NextIdx) is { } postMod)
                    {
                        bool followedByMore = postMod.NextIdx < words.Count &&
                            words[postMod.NextIdx] is "more" or "again" or "further";
                        if (followedByMore)
                        {
                            rawSteps.Add((d.Dir, ScrollMagnitude.Normal));
                            i = d.NextIdx;
                            continue;
                        }
                        switch (postMod.Mag)
                        {
                            case ScrollMagnitude.Small:
                                rawSteps.Add((d.Dir, ScrollMagnitude.Small));
                                break;
                            case ScrollMagnitude.Normal:
                                rawSteps.Add((d.Dir, ScrollMagnitude.Normal));
                                break;
                            case ScrollMagnitude.Large:
                                rawSteps.Add((d.Dir, ScrollMagnitude.Normal));
                                rawSteps.Add((d.Dir, ScrollMagnitude.Large));
                                break;
                            case ScrollMagnitude.Extreme:
                                rawSteps.Add((d.Dir, ScrollMagnitude.Normal));
                                rawSteps.Add((d.Dir, ScrollMagnitude.Extreme));
                                break;
                        }
                        i = postMod.NextIdx;
                        continue;
                    }
                    rawSteps.Add((d.Dir, ScrollMagnitude.Normal));
                    i = d.NextIdx;
                    continue;
                }

                if (keepScrollingEnd is not null && (currentDir ?? (inScrollFlow ? ScrollDirection.Down : null)) is { } kd)
                {
                    currentDir = kd;
                    rawSteps.Add((kd, ScrollMagnitude.Normal));
                    i = verbEnd;
                    continue;
                }

                hasNonScrollRemainder = true;
                break;
            }

            if (!(inScrollFlow || rawSteps.Count > 0) || currentDir is not { } activeDir)
            {
                hasNonScrollRemainder = true;
                break;
            }

            if ((Match(i, "to", "the", "top") ?? Match(i, "to", "top") ?? Match(i, "all", "the", "way", "up")) is { } ct)
            {
                currentDir = ScrollDirection.Up;
                rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Extreme));
                i = ct;
                continue;
            }
            if ((Match(i, "to", "the", "bottom") ?? Match(i, "to", "bottom") ?? Match(i, "all", "the", "way", "down")) is { } cb)
            {
                currentDir = ScrollDirection.Down;
                rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Extreme));
                i = cb;
                continue;
            }
            if ((Match(i, "keep", "going") ?? Match(i, "continue")) is { } kg)
            {
                rawSteps.Add((activeDir, ScrollMagnitude.Normal));
                i = kg;
                continue;
            }
            if (ConsumeModifier(i) is { } cMod)
            {
                if (cMod.NextIdx < words.Count)
                {
                    var nextWord = words[cMod.NextIdx];
                    if (nextWord is "more" or "again" or "further")
                    {
                        rawSteps.Add((activeDir, cMod.Mag));
                        i = cMod.NextIdx + 1;
                        continue;
                    }
                    if (nextWord == "down")
                    {
                        currentDir = ScrollDirection.Down;
                        rawSteps.Add((ScrollDirection.Down, cMod.Mag));
                        i = cMod.NextIdx + 1;
                        continue;
                    }
                    if (nextWord == "up")
                    {
                        currentDir = ScrollDirection.Up;
                        rawSteps.Add((ScrollDirection.Up, cMod.Mag));
                        i = cMod.NextIdx + 1;
                        continue;
                    }
                }
                if (rawSteps.Count > 0)
                {
                    if (cMod.Mag is ScrollMagnitude.Large or ScrollMagnitude.Extreme)
                    {
                        rawSteps.Add((activeDir, cMod.Mag));
                    }
                    i = cMod.NextIdx;
                    continue;
                }
                hasNonScrollRemainder = true;
                break;
            }
            if (words[i] is "more" or "again" or "further")
            {
                rawSteps.Add((activeDir, ScrollMagnitude.Normal));
                i++;
                continue;
            }
            if ((Match(i, "back", "up") ?? Match(i, "up")) is { } cu)
            {
                currentDir = ScrollDirection.Up;
                if (ConsumeModifier(cu) is { Mag: ScrollMagnitude.Small } pm &&
                    !(pm.NextIdx < words.Count && words[pm.NextIdx] is "more" or "again" or "further"))
                {
                    rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Small));
                    i = pm.NextIdx;
                }
                else
                {
                    rawSteps.Add((ScrollDirection.Up, ScrollMagnitude.Normal));
                    i = cu;
                }
                continue;
            }
            if ((Match(i, "back", "down") ?? Match(i, "down")) is { } cd)
            {
                currentDir = ScrollDirection.Down;
                if (ConsumeModifier(cd) is { Mag: ScrollMagnitude.Small } pm &&
                    !(pm.NextIdx < words.Count && words[pm.NextIdx] is "more" or "again" or "further"))
                {
                    rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Small));
                    i = pm.NextIdx;
                }
                else
                {
                    rawSteps.Add((ScrollDirection.Down, ScrollMagnitude.Normal));
                    i = cd;
                }
                continue;
            }

            hasNonScrollRemainder = true;
            break;
        }

        if (rawSteps.Count == 0) return null;
        bool isPure = !hasNonScrollRemainder;
        var steps = new List<LiveScrollCommand>(rawSteps.Count);
        foreach (var (dir, mag) in rawSteps)
        {
            steps.Add(new LiveScrollCommand(dir, mag, isPure));
        }
        return new LiveScrollParseResult(steps, isPure);
    }

    public static LiveDictationCommand? ParseLiveDictation(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length < 6) return null;
        var low = trimmed.ToLowerInvariant();
        if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return null;

        string[] chainingCues = [" and click ", " and press ", " and hit ", " and open ", " then click ", " then press "];
        foreach (var cue in chainingCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal)) return null;
        }

        var work = trimmed;
        foreach (var prefix in new[] { "please ", "can you " })
        {
            if (work.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                work = work[prefix.Length..];
                break;
            }
        }

        var workLow = work.ToLowerInvariant();
        string? targetedLead = null;
        if (workLow.StartsWith("type in ", StringComparison.Ordinal)) targetedLead = "type in ";
        else if (workLow.StartsWith("type into ", StringComparison.Ordinal)) targetedLead = "type into ";
        else if (workLow.StartsWith("write in ", StringComparison.Ordinal)) targetedLead = "write in ";
        else if (workLow.StartsWith("say in ", StringComparison.Ordinal)) targetedLead = "say in ";
        else if (workLow.StartsWith("dictate in ", StringComparison.Ordinal)) targetedLead = "dictate in ";

        if (targetedLead is not null)
        {
            var afterLead = work[targetedLead.Length..].Trim();
            if (afterLead.StartsWith("the ", StringComparison.OrdinalIgnoreCase))
            {
                afterLead = afterLead[4..];
            }
            var afterLow = afterLead.ToLowerInvariant();
            foreach (var noun in LiveDictationBoxNounsSorted)
            {
                if (afterLow.StartsWith(noun + " ", StringComparison.Ordinal))
                {
                    var body = afterLead[(noun.Length + 1)..].Trim();
                    if (body.Length > 0) return new LiveDictationCommand(noun, body);
                }
            }
            return null;
        }

        foreach (var lead in new[] { "type ", "dictate " })
        {
            if (workLow.StartsWith(lead, StringComparison.Ordinal))
            {
                var body = work[lead.Length..].Trim();
                if (body.Length > 0) return new LiveDictationCommand(null, body);
            }
        }

        return null;
    }

    public static (string[] NewWords, string[] NextCommitted) LiveDictationSuffixWords(
        IReadOnlyList<string> committed,
        IReadOnlyList<string> updated,
        int commitLimit)
    {
        int clampedLimit = Math.Min(Math.Max(0, commitLimit), updated.Count);
        var target = new string[clampedLimit];
        for (int i = 0; i < clampedLimit; i++) target[i] = updated[i];

        if (target.Length == 0) return ([], [.. committed]);
        if (committed.Count == 0) return (target, target);

        static string Norm(string w)
        {
            var sb = new StringBuilder(w.Length);
            foreach (char c in w.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c) || c == '\'') sb.Append(c);
            }
            return sb.ToString();
        }

        var normCommitted = new string[committed.Count];
        for (int i = 0; i < committed.Count; i++) normCommitted[i] = Norm(committed[i]);
        var normTarget = new string[target.Length];
        for (int i = 0; i < target.Length; i++) normTarget[i] = Norm(target[i]);

        int prefixLen = 0;
        int minLen = Math.Min(normCommitted.Length, normTarget.Length);
        while (prefixLen < minLen && string.Equals(normCommitted[prefixLen], normTarget[prefixLen], StringComparison.Ordinal))
        {
            prefixLen++;
        }
        if (prefixLen == normCommitted.Length)
        {
            return (target[prefixLen..], target);
        }

        int searchMin = Math.Max(0, normCommitted.Length - 4);
        if (normCommitted.Length >= 2 && normTarget.Length >= 2)
        {
            var a1 = normCommitted[^2];
            var a2 = normCommitted[^1];
            int? bestEnd = null;
            int bestDist = int.MaxValue;
            for (int i = searchMin; i < normTarget.Length - 1; i++)
            {
                if (normTarget[i] == a1 && normTarget[i + 1] == a2)
                {
                    int endIdx = i + 2;
                    int dist = Math.Abs(endIdx - normCommitted.Length);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestEnd = endIdx;
                    }
                }
            }
            if (bestEnd is { } be)
            {
                var newWords = target[be..];
                return (newWords, newWords.Length == 0 ? [.. committed] : target);
            }
        }

        var lastWord = normCommitted[^1];
        if (lastWord.Length > 0)
        {
            int singleSearchMin = Math.Max(0, normCommitted.Length - 3);
            int? bestEnd = null;
            int bestDist = int.MaxValue;
            for (int i = singleSearchMin; i < normTarget.Length; i++)
            {
                if (normTarget[i] == lastWord)
                {
                    int endIdx = i + 1;
                    int dist = Math.Abs(endIdx - normCommitted.Length);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestEnd = endIdx;
                    }
                }
            }
            if (bestEnd is { } be)
            {
                var newWords = target[be..];
                return (newWords, newWords.Length == 0 ? [.. committed] : target);
            }
        }

        if (target.Length <= committed.Count) return ([], [.. committed]);
        return (target[committed.Count..], target);
    }

    public static int? ParseSystemAudioEarRequest(string raw) =>
        ParseSystemAudioEarRequest(raw, defaultSeconds: 90);

    public static int? ParseSystemAudioEarRequest(string raw, int defaultSeconds)
    {
        var low = (raw ?? string.Empty).ToLowerInvariant();
        bool matched = false;
        foreach (var cue in SystemAudioCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal))
            {
                matched = true;
                break;
            }
        }
        if (!matched) return null;

        if (low.Contains("30 second", StringComparison.Ordinal)) return 30;
        if (low.Contains("60 second", StringComparison.Ordinal) || low.Contains("last minute", StringComparison.Ordinal) || low.Contains("1 minute", StringComparison.Ordinal)) return 60;
        if (low.Contains("90 second", StringComparison.Ordinal)) return 90;
        if (low.Contains("120 second", StringComparison.Ordinal) || low.Contains("2 minute", StringComparison.Ordinal) || low.Contains("two minute", StringComparison.Ordinal)) return 120;
        if (low.Contains("180 second", StringComparison.Ordinal) || low.Contains("3 minute", StringComparison.Ordinal) || low.Contains("three minute", StringComparison.Ordinal)) return 180;
        return Math.Clamp(defaultSeconds, 30, 180);
    }

    public static SpeculativeTarget? ResolveSiteOrAppTarget(string raw)
    {
        var rawTarget = (raw ?? string.Empty).ToLowerInvariant().Trim(EdgePunctChars);
        if (rawTarget.Length == 0) return null;

        if (KnownUrlMap.TryGetValue(rawTarget, out var url))
        {
            return new SpeculativeTarget(SpeculativeTargetKind.Url, url);
        }

        var compactDomain = rawTarget
            .Replace(" dot ", ".", StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        string? matchedTld = null;
        foreach (var tld in SafeTlds)
        {
            if (compactDomain.EndsWith(tld, StringComparison.Ordinal))
            {
                matchedTld = tld;
                break;
            }
        }
        if (matchedTld is not null &&
            compactDomain.Length > matchedTld.Length &&
            compactDomain[0] != '.' &&
            !compactDomain.Contains("..", StringComparison.Ordinal) &&
            AllDomainChars(compactDomain) &&
            Uri.TryCreate($"https://{compactDomain}", UriKind.Absolute, out var parsed) &&
            WebSearchEngine.IsSafePublicHttpUrl(parsed))
        {
            return new SpeculativeTarget(SpeculativeTargetKind.Url, $"https://{compactDomain}");
        }

        if (KnownAppMap.TryGetValue(rawTarget, out var appName))
        {
            return new SpeculativeTarget(SpeculativeTargetKind.App, appName);
        }

        return null;
    }

    private static bool AllDomainChars(string s)
    {
        foreach (char c in s)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) return false;
        }
        return true;
    }

    private static readonly HashSet<string> GoogleSubProducts = new(StringComparer.Ordinal)
    {
        "flights", "maps", "docs", "sheets", "slides", "drive", "calendar",
        "meet", "mail", "translate", "scholar", "news", "photos", "keep",
        "store", "tv", "music", "books", "pay", "cloud", "classroom", "finance"
    };

    /// <summary>
    /// Gates mid-speech speculative pre-opening so low-confidence Earlybird partial drafts
    /// do not jump focus away before the user finishes speaking. Returns true when Earlybird is inactive.
    /// </summary>
    public static bool IsEarlybirdConfidentForSpeculativePreOpen(EarlybirdUpdate? update)
    {
        if (update is null) return true;
        int count = update.Words.Count;
        if (count < 2) return false;
        return update.Words[count - 1].Confidence >= 0.80f && update.Words[count - 2].Confidence >= 0.80f;
    }

    public static SpeculativeTarget? ExtractSpeculativeTarget(string raw)
    {
        var low = (raw ?? string.Empty).ToLowerInvariant().Trim();
        if (low.Length < 6 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return null;

        var m = SpeculativeMultiRegex.Match(low);
        if (m.Success)
        {
            var resolved = ResolveSiteOrAppTarget(m.Groups[1].Value);
            if (resolved is not null) return resolved;
        }

        m = SpeculativeDirectRegex.Match(low);
        if (m.Success)
        {
            var candidate = m.Groups[1].Value;
            var resolved = ResolveSiteOrAppTarget(candidate);
            if (resolved is not null) return resolved;

            int spaceIdx = candidate.IndexOf(' ');
            if (spaceIdx >= 2)
            {
                var firstWord = candidate[..spaceIdx];
                var rest = candidate[(spaceIdx + 1)..].TrimStart();
                int nextSpace = rest.IndexOf(' ');
                var secondWord = nextSpace >= 0 ? rest[..nextSpace] : rest;
                if (!(firstWord == "google" && GoogleSubProducts.Contains(secondWord)))
                {
                    resolved = ResolveSiteOrAppTarget(firstWord);
                    if (resolved is not null) return resolved;
                }
            }
        }

        return null;
    }

    public static bool MatchesUnambiguousSleepPhrase(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var low = text.ToLowerInvariant();
        if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(low)) return false;
        foreach (var phrase in UnambiguousSleepPhrases)
        {
            if (low.Contains(phrase, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool IsDirectSleepCommand(string raw) =>
        IsDirectSleepCommand(raw, "benson", alsoCheckJarvis: true);

    public static bool IsDirectSleepCommand(string raw, string wakeWord) =>
        IsDirectSleepCommand(raw, wakeWord, alsoCheckJarvis: true);

    private static bool IsDirectSleepCommand(string raw, string wakeWord, bool alsoCheckJarvis)
    {
        var cleaned = WakeWordMatcher.TrimWhitespaceAndPunctuation(raw);
        if (cleaned.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(cleaned)) return false;

        var strippedLead = WakeWordMatcher.StripLeadingWakeWord(cleaned, wakeWord)
            ?? (alsoCheckJarvis && !string.Equals(wakeWord, "jarvis", StringComparison.OrdinalIgnoreCase)
                ? WakeWordMatcher.StripLeadingWakeWord(cleaned, "jarvis")
                : null)
            ?? cleaned;
        var low = WakeWordMatcher.TrimWhitespaceAndPunctuation(strippedLead).ToLowerInvariant();
        if (low.Length == 0) return false;

        foreach (var prefix in new[] { "okay ", "ok ", "alright ", "all right ", "hey ", "please " })
        {
            if (low.StartsWith(prefix, StringComparison.Ordinal))
            {
                low = WakeWordMatcher.TrimWhitespaceAndPunctuation(low[prefix.Length..]);
            }
        }

        var wakeLower = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        string[] suffixes = wakeLower.Length > 0
            ? [" please", " now", " for now", $" {wakeLower}", " jarvis", " benson"]
            : [" please", " now", " for now", " jarvis", " benson"];
        foreach (var suffix in suffixes)
        {
            if (low.EndsWith(suffix, StringComparison.Ordinal))
            {
                low = WakeWordMatcher.TrimWhitespaceAndPunctuation(low[..^suffix.Length]);
            }
        }

        int lastSpace = low.LastIndexOf(' ');
        if (lastSpace > 0)
        {
            var tailWord = low[(lastSpace + 1)..];
            if (WakeWordMatcher.MatchesWakeToken(tailWord, wakeWord ?? string.Empty) ||
                (alsoCheckJarvis && WakeWordMatcher.MatchesWakeToken(tailWord, "jarvis")))
            {
                low = WakeWordMatcher.TrimWhitespaceAndPunctuation(low[..lastSpace]);
            }
        }

        if (ExactSleepSet.Contains(low)) return true;

        var words = low.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 6 && MatchesUnambiguousSleepPhrase(low);
    }

    public static bool IsExplicitStopIntent(string raw) =>
        IsExplicitStopIntent(raw, "benson");

    public static bool IsExplicitStopIntent(string raw, string wakeWord)
    {
        var trimmed = WakeWordMatcher.TrimWhitespaceAndPunctuation(raw);
        if (trimmed.Length == 0 || WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(trimmed)) return false;

        var stripped = WakeWordMatcher.StripLeadingWakeWord(trimmed, wakeWord)
            ?? (!string.Equals(wakeWord, "jarvis", StringComparison.OrdinalIgnoreCase)
                ? WakeWordMatcher.StripLeadingWakeWord(trimmed, "jarvis")
                : null)
            ?? trimmed;

        var core = new List<string>();
        var low = stripped.ToLowerInvariant();
        int i = 0;
        while (i < low.Length)
        {
            while (i < low.Length && !(char.IsLetter(low[i]) || low[i] == '\'')) i++;
            if (i >= low.Length) break;
            int start = i;
            while (i < low.Length && (char.IsLetter(low[i]) || low[i] == '\'')) i++;
            core.Add(low.Substring(start, i - start));
        }
        if (core.Count == 0) return false;

        var wakeLow = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        while (core.Count > 1)
        {
            var last = core[^1];
            bool isFiller = last is "now" or "please" or "immediately" or "right" or "it" or "jarvis" or "benson" ||
                            (wakeLow.Length > 0 && last == wakeLow) ||
                            WakeWordMatcher.MatchesWakeToken(last, wakeWord ?? string.Empty) ||
                            WakeWordMatcher.MatchesWakeToken(last, "jarvis");
            if (!isFiller) break;
            core.RemoveAt(core.Count - 1);
        }

        if (!StopWords.Contains(core[^1])) return false;

        if (core.Count >= 2)
        {
            var prev = core[^2];
            if (BlockedStopPredecessors.Contains(prev)) return false;
            if (core.Count >= 3 && core[^3] == "do" && prev == "not") return false;
        }

        return true;
    }

    private static readonly HashSet<string> ConfirmNegationWords = new(StringComparer.Ordinal)
    {
        "no", "not", "don't", "dont", "never", "cancel", "stop", "abort", "deny"
    };

    public static bool IsConfirmWord(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.ToLowerInvariant().Replace('\u2019', '\'');
        var words = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && !(char.IsLetterOrDigit(text[i]) || text[i] == '\'')) i++;
            if (i >= text.Length) break;
            int start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '\'')) i++;
            var tok = text.Substring(start, i - start).Trim('\'');
            if (tok.Length > 0) words.Add(tok);
        }
        if (words.Count == 0 || words.Count > 4) return false;
        foreach (var w in words)
        {
            if (ConfirmNegationWords.Contains(w)) return false;
        }
        return MatchesAnyPhrase(raw, ConfirmWords);
    }

    public static bool IsDenyWord(string raw) => MatchesAnyPhrase(raw, DenyWords);

    private static bool MatchesAnyPhrase(string? raw, HashSet<string> phrases)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.ToLowerInvariant();
        var words = SplitLettersToSet(text);
        foreach (var phrase in phrases)
        {
            if (phrase.Contains(' '))
            {
                if (text.Contains(phrase, StringComparison.Ordinal)) return true;
            }
            else if (words.Contains(phrase))
            {
                return true;
            }
        }
        return false;
    }

    public static string CleanSmartDictation(string raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;

        text = ResolveScratchThat(text);
        if (text.Length == 0) return string.Empty;

        var rawTokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var resolved = new List<string>(rawTokens.Length);

        static string Norm(string token) =>
            WakeWordMatcher.TrimWhitespaceAndPunctuation(token, includeSymbols: true).ToLowerInvariant();

        void BacktrackForCorrection(string? nextToken)
        {
            if (resolved.Count == 0) return;
            var nextNorm = nextToken is not null ? Norm(nextToken) : string.Empty;
            if (nextNorm.Length > 0)
            {
                int lookback = Math.Min(3, resolved.Count);
                for (int offset = 1; offset <= lookback; offset++)
                {
                    int idx = resolved.Count - offset;
                    if (Norm(resolved[idx]) == nextNorm)
                    {
                        resolved.RemoveRange(idx, resolved.Count - idx);
                        return;
                    }
                }
            }
            if (resolved.Count >= 2)
            {
                var lastNorm = Norm(resolved[^1]);
                var prevNorm = Norm(resolved[^2]);
                bool prevLooksNumeric = (prevNorm.Length > 0 && char.IsDigit(prevNorm[0])) || NumericLeadWords.Contains(prevNorm);
                if (MeridiemAndUnits.Contains(lastNorm) && prevLooksNumeric)
                {
                    resolved.RemoveRange(resolved.Count - 2, 2);
                    return;
                }
            }
            resolved.RemoveAt(resolved.Count - 1);
        }

        int i = 0;
        while (i < rawTokens.Length)
        {
            var curNorm = Norm(rawTokens[i]);
            var nextNorm = i + 1 < rawTokens.Length ? Norm(rawTokens[i + 1]) : string.Empty;

            if (StandaloneFillers.Contains(curNorm))
            {
                i++;
                continue;
            }

            if (i + 2 < rawTokens.Length && resolved.Count > 0)
            {
                bool isTwoWordPivot =
                    (curNorm == "no" && nextNorm == "wait") ||
                    (curNorm == "wait" && nextNorm == "no") ||
                    (curNorm == "i" && nextNorm == "mean") ||
                    (curNorm == "or" && nextNorm == "rather");
                if (isTwoWordPivot)
                {
                    int look = i + 2;
                    while (look < rawTokens.Length && StandaloneFillers.Contains(Norm(rawTokens[look])))
                        look++;
                    BacktrackForCorrection(look < rawTokens.Length ? rawTokens[look] : null);
                    i = look;
                    continue;
                }
            }

            if (curNorm == "actually" && resolved.Count > 0 && i + 1 < rawTokens.Length)
            {
                int look = i + 1;
                while (look < rawTokens.Length && StandaloneFillers.Contains(Norm(rawTokens[look])))
                    look++;
                if (look < rawTokens.Length)
                {
                    BacktrackForCorrection(rawTokens[look]);
                    i = look;
                    continue;
                }
            }

            if (resolved.Count > 0 && curNorm.Length > 0 && Norm(resolved[^1]) == curNorm)
            {
                i++;
                continue;
            }

            var token = rawTokens[i];
            if (resolved.Count == 0)
            {
                token = token.Trim(',', ';', ':');
            }
            if (token.Length > 0)
            {
                resolved.Add(token);
            }
            i++;
        }

        if (resolved.Count == 0) return string.Empty;

        for (int t = 0; t < resolved.Count; t++)
        {
            var tok = resolved[t];
            var core = tok.ToLowerInvariant().Trim(SentencePunctChars);
            if (ContractionFixes.TryGetValue(core, out var fixedWord))
            {
                int leadCount = 0;
                while (leadCount < tok.Length && Array.IndexOf(SentencePunctChars, tok[leadCount]) >= 0) leadCount++;
                int trailCount = 0;
                while (trailCount < tok.Length - leadCount && Array.IndexOf(SentencePunctChars, tok[tok.Length - 1 - trailCount]) >= 0) trailCount++;
                resolved[t] = tok[..leadCount] + fixedWord + tok[(tok.Length - trailCount)..];
            }
        }

        var joined = string.Join(' ', resolved);
        foreach (var punct in new[] { ",", ".", "!", "?", ";", ":" })
        {
            joined = joined.Replace(" " + punct, punct, StringComparison.Ordinal);
        }
        joined = joined.Trim().Trim(',').Trim();
        if (joined.Length == 0) return string.Empty;

        var chars = joined.ToCharArray();
        bool capNext = true;
        for (int idx = 0; idx < chars.Length; idx++)
        {
            char ch = chars[idx];
            if (capNext && char.IsLetter(ch))
            {
                chars[idx] = char.ToUpperInvariant(ch);
                capNext = false;
            }
            else if (ch is '.' or '!' or '?')
            {
                capNext = true;
            }
            else if (!char.IsWhiteSpace(ch) && ch is not '"' and not '\'' and not '(')
            {
                capNext = false;
            }
        }

        var output = new string(chars).Trim();
        var wordList = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (wordList.Length >= 4 && output.Length > 0 && output[^1] is not ('.' or '!' or '?' or ';' or ':'))
        {
            var sbFirst = new StringBuilder();
            foreach (char c in wordList[0].ToLowerInvariant())
            {
                if (char.IsLetter(c)) sbFirst.Append(c);
            }
            output += QuestionStarters.Contains(sbFirst.ToString()) ? "?" : ".";
        }
        return output;
    }

    private static string ResolveScratchThat(string input)
    {
        var current = input;
        while (true)
        {
            var match = ScratchThatRegex.Match(current);
            if (!match.Success) break;
            var before = current[..match.Index].Trim();
            var after = current[(match.Index + match.Length)..].Trim(' ', '\t', '\r', '\n', ',', ';');
            int lastTerm = before.LastIndexOfAny(['.', '!', '?']);
            var preservedPrefix = lastTerm >= 0 ? before[..(lastTerm + 1)].Trim() : string.Empty;
            if (preservedPrefix.Length == 0) current = after;
            else if (after.Length == 0) current = preservedPrefix;
            else current = preservedPrefix + " " + after;
        }
        return current.Trim();
    }

    public static string SelectBestRefinedTranscript(string primary, string refined) =>
        SelectBestRefinedTranscriptDetailed(primary, refined).Text;

    internal static (string Text, bool UsedRefined) SelectBestRefinedTranscriptDetailed(string primary, string refined)
    {
        var trimmedRefined = (refined ?? string.Empty).Trim();
        var trimmedPrimary = (primary ?? string.Empty).Trim();
        if (trimmedRefined.Length == 0) return (trimmedPrimary, false);
        if (trimmedPrimary.Length == 0) return (trimmedRefined, true);

        int primaryWords = trimmedPrimary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        int refinedWords = trimmedRefined.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (primaryWords >= 5 && refinedWords < primaryWords * 0.65)
        {
            return (trimmedPrimary, false);
        }
        return (trimmedRefined, true);
    }

    public static bool ShouldSkipCloudRefine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (IsDirectSleepCommand(text)) return true;
        if (ParseScreenRecordingCommand(text) is not null) return true;
        if (IsCancelWatchersCommand(text)) return true;
        if (ParseMemoryCommand(text) is not null) return true;
        if (ParseLiveScroll(text)?.IsPureScroll == true) return true;

        var low = text.ToLowerInvariant().Trim(EdgePunctChars);
        if (TrivialLocalCommands.Contains(low)) return true;

        foreach (var prefix in SkipCloudNavPrefixes)
        {
            if (!low.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var target = low[prefix.Length..].Trim(EdgePunctChars);
            foreach (var article in new[] { "the ", "my " })
            {
                if (target.StartsWith(article, StringComparison.Ordinal))
                    target = target[article.Length..].Trim(EdgePunctChars);
            }
            foreach (var suffix in new[] { " app", " tab", " website", " site" })
            {
                if (target.EndsWith(suffix, StringComparison.Ordinal))
                    target = target[..^suffix.Length].Trim(EdgePunctChars);
            }
            if (target.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2 &&
                ResolveSiteOrAppTarget(target) is not null)
            {
                return true;
            }
        }
        return false;
    }

    public static bool ShouldUseSpeculativeDraft(string text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;
        if (HasTrailingContinuationWord(trimmed)) return false;
        int wordCount = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount < 4) return false;
        if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(trimmed)) return false;
        if (IsDirectSleepCommand(trimmed)) return false;
        if (ParseLiveScroll(trimmed)?.IsPureScroll == true) return false;
        if (ParseLiveDictation(trimmed) is not null) return false;
        return true;
    }

    public static bool LooksLikeMultiStepGoal(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var low = $" {text.ToLowerInvariant()} ";
        foreach (var cue in MultiStepCues)
        {
            if (low.Contains(cue, StringComparison.Ordinal)) return true;
        }
        var clauses = text.Split([',', '.', ';']);
        int longClauses = 0;
        foreach (var clause in clauses)
        {
            if (clause.Trim().Length >= 3)
            {
                longClauses++;
                if (longClauses >= 2) return true;
            }
        }
        return false;
    }

    public static bool IsSingleStepCommand(string text)
    {
        var trimmed = WakeWordMatcher.StripPoliteLead(text ?? string.Empty).Trim(EdgePunctChars);
        if (trimmed.Length == 0) return false;
        var low = trimmed.ToLowerInvariant();
        var padded = $" {low} ";

        if (padded.Contains(" and ", StringComparison.Ordinal) ||
            padded.Contains(" then ", StringComparison.Ordinal))
        {
            return false;
        }

        int longClauses = 0;
        foreach (var clause in trimmed.Split([',', '.', ';']))
        {
            if (clause.Trim().Length >= 3 && ++longClauses >= 2) return false;
        }

        if (TrivialLocalCommands.Contains(low)) return true;

        foreach (var prefix in NavPrefixes)
        {
            if (low.StartsWith(prefix, StringComparison.Ordinal))
            {
                var tail = trimmed[prefix.Length..].Trim(EdgePunctChars);
                return tail.Length > 0 &&
                       !LooksLikeMultiStepGoal(tail) &&
                       tail.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 4;
            }
        }

        if (low.StartsWith("click ", StringComparison.Ordinal))
        {
            var tail = trimmed[6..].Trim(EdgePunctChars);
            return tail.Length > 0 && !LooksLikeMultiStepGoal(tail);
        }

        return !LooksLikeMultiStepGoal(trimmed) || ShouldSkipCloudRefine(trimmed);
    }

    public static bool HasTrailingContinuationWord(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var low = text.ToLowerInvariant();
        int end = low.Length - 1;
        while (end >= 0 && !char.IsLetter(low[end])) end--;
        if (end < 0) return false;
        int start = end;
        while (start >= 0 && char.IsLetter(low[start])) start--;
        var lastWord = low.Substring(start + 1, end - start);
        return TrailingContinuationWordSet.Contains(lastWord);
    }

    public static int RecommendedSilenceMs(string partialCommand)
    {
        if (HasTrailingContinuationWord(partialCommand)) return 2500;
        int wordCount = (partialCommand ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return wordCount <= 3 ? 1100 : 850;
    }

    private static HashSet<string> SplitLettersToSet(string lower)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (i < lower.Length)
        {
            while (i < lower.Length && !char.IsLetter(lower[i])) i++;
            if (i >= lower.Length) break;
            int start = i;
            while (i < lower.Length && char.IsLetter(lower[i])) i++;
            set.Add(lower.Substring(start, i - start));
        }
        return set;
    }
}
