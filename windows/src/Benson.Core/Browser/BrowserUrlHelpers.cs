using System.Text.Json;
using System.Text.RegularExpressions;
using Benson.Core.Models;

namespace Benson.Core.Browser;

/// <summary>
/// URL matching, CDP tab/WebSocket validation, JSON-RPC response extraction,
/// spoken brand-host extraction, and canonical application name helpers.
/// </summary>
public static class BrowserUrlHelpers
{
    private static readonly Dictionary<string, string> SpokenBrandHostMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["youtube"] = "youtube.com",
        ["google"] = "google.com",
        ["gmail"] = "mail.google.com",
        ["github"] = "github.com",
        ["reddit"] = "reddit.com",
        ["twitter"] = "x.com",
        ["linkedin"] = "linkedin.com",
        ["wikipedia"] = "wikipedia.org",
        ["chatgpt"] = "chatgpt.com",
        ["claude"] = "claude.ai",
        ["openai"] = "openai.com",
        ["twitch"] = "twitch.tv",
        ["netflix"] = "netflix.com",
        ["amazon"] = "amazon.com",
        ["instagram"] = "instagram.com",
        ["spotify"] = "spotify.com",
        ["crazygames"] = "crazygames.com",
        ["canva"] = "canva.com",
        ["figma"] = "figma.com",
        ["notion"] = "notion.so",
        ["linear"] = "linear.app",
        ["vercel"] = "vercel.com",
        ["stripe"] = "stripe.com"
    };

    public static IReadOnlyDictionary<string, string> SpokenBrandHosts => SpokenBrandHostMap;

    private static readonly string[] BlankTabPrefixes =
    [
        "chrome://newtab",
        "brave://newtab",
        "edge://newtab",
        "about:blank",
        "about:newtab",
        "favorites://",
        "arc://newtab"
    ];

    private static readonly string[] SearchTabMarkers =
    [
        "google.com/search",
        "bing.com/search",
        "duckduckgo.com/?q=",
        "search.brave.com/search"
    ];

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex ExplicitUrlRegex = new(
        @"https?://[^\s<>()\[\]""']+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex BareDomainRegex = new(
        @"(?<![@\w/])(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+(?:com|org|net|io|ai|dev|app|co|gg|tv|gov|edu|so|me|uk|de|jp|fr|ca|au|xyz|info|biz|tech|cloud|news|sh|rs|to|ly|page|site|online|store|live|fm)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static int ClampedPort(int port) => Math.Clamp(port, 1024, 65535);

    private static string NormalizeHost(string host)
    {
        var low = host.Trim().ToLowerInvariant();
        if (low.StartsWith("www.", StringComparison.Ordinal))
        {
            var rest = low[4..];
            if (rest.Contains('.')) return rest;
        }
        else if (low.StartsWith("m.", StringComparison.Ordinal))
        {
            var rest = low[2..];
            if (rest.Contains('.')) return rest;
        }
        return low;
    }

    /// <summary>
    /// Exact normalized hostname match (strips optional leading <c>www.</c> or <c>m.</c> when another dot remains).
    /// Prevents <c>google.com</c> from matching <c>mail.google.com</c>/<c>docs.google.com</c> and <c>x.com</c> from matching <c>netflix.com</c>.
    /// </summary>
    public static bool TabUrlMatchesHost(string tabUrl, string targetUrlOrHost)
    {
        if (string.IsNullOrWhiteSpace(tabUrl) || string.IsNullOrWhiteSpace(targetUrlOrHost))
            return false;

        var cleanTarget = targetUrlOrHost.Trim();
        var normalizedTarget = cleanTarget.Contains("://", StringComparison.Ordinal)
            ? cleanTarget
            : $"https://{cleanTarget}";
        if (!Uri.TryCreate(normalizedTarget, UriKind.Absolute, out var targetUri) ||
            string.IsNullOrEmpty(targetUri.Host))
        {
            return false;
        }
        var normTarget = NormalizeHost(targetUri.Host);
        if (normTarget.Length == 0) return false;

        if (!Uri.TryCreate(tabUrl.Trim(), UriKind.Absolute, out var tabUri) ||
            string.IsNullOrEmpty(tabUri.Host))
        {
            return false;
        }
        var normHost = NormalizeHost(tabUri.Host);
        return normHost == normTarget;
    }

    /// <summary>
    /// True for blank New Tab pages and search-results tabs that can be navigated in place.
    /// </summary>
    public static bool IsDisposableBrowserTabUrl(string? url)
    {
        var low = (url ?? string.Empty).Trim().ToLowerInvariant();
        if (low.Length == 0) return true;
        foreach (var prefix in BlankTabPrefixes)
        {
            if (low.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        foreach (var marker in SearchTabMarkers)
        {
            if (low.Contains(marker, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool IsRootNavigation(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        var normalized = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : $"https://{trimmed}";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host)) return false;
        return (uri.AbsolutePath is "" or "/") &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment);
    }

    public static bool IsValidCdpTabId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128) return false;
        foreach (char c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        }
        return true;
    }

    public static bool IsValidLocalCdpWebSocketUrl(string? wsUrl, int expectedPort)
    {
        if (!TryParseLocalCdpWebSocketUrl(wsUrl, out int port)) return false;
        return port == ClampedPort(expectedPort);
    }

    private static bool TryParseLocalCdpWebSocketUrl(string? wsUrl, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(wsUrl)) return false;
        var trimmed = wsUrl.Trim();
        if (trimmed.Contains('?') || trimmed.Contains('#')) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;

        var host = uri.DnsSafeHost.Trim('[', ']').ToLowerInvariant();
        if (host != "127.0.0.1") return false;

        int schemeSep = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0) return false;
        int authStart = schemeSep + 3;
        int authEnd = trimmed.IndexOf('/', authStart);
        if (authEnd < 0) return false;
        var authority = trimmed[authStart..authEnd];
        if (!authority.StartsWith("127.0.0.1:", StringComparison.Ordinal)) return false;

        if (uri.Port < 1024 || uri.Port > 65535) return false;

        const string pagePrefix = "/devtools/page/";
        var rawPath = trimmed[authEnd..];
        if (!rawPath.StartsWith(pagePrefix, StringComparison.Ordinal)) return false;
        var tabId = rawPath[pagePrefix.Length..];
        if (!IsValidCdpTabId(tabId)) return false;

        port = uri.Port;
        return true;
    }

    /// <summary>
    /// Strips credentials, query strings, and fragments from a tab URL and caps its length to 70 chars.
    /// </summary>
    public static string SanitizedTabUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var cutIdx = url.IndexOfAny(['?', '#']);
            var clean = cutIdx >= 0 ? url[..cutIdx] : url;
            int schemeSep = clean.IndexOf("://", StringComparison.Ordinal);
            if (schemeSep >= 0)
            {
                int authStart = schemeSep + 3;
                int authEnd = clean.IndexOfAny(['/', '\\'], authStart);
                int searchLen = (authEnd >= 0 ? authEnd : clean.Length) - authStart;
                if (searchLen > 0)
                {
                    int atIdx = clean.LastIndexOf('@', authStart + searchLen - 1, searchLen);
                    if (atIdx >= authStart)
                    {
                        clean = clean[..authStart] + clean[(atIdx + 1)..];
                    }
                }
            }
            else
            {
                int firstSlash = clean.IndexOfAny(['/', '\\']);
                int searchLen = firstSlash >= 0 ? firstSlash : clean.Length;
                if (searchLen > 0)
                {
                    int atIdx = clean.LastIndexOf('@', searchLen - 1, searchLen);
                    if (atIdx >= 0)
                    {
                        clean = clean[(atIdx + 1)..];
                    }
                }
            }
            return clean.Length <= 60 ? clean : clean[..60];
        }

        string sanitized;
        if (uri.Scheme is "http" or "https" or "ws" or "wss" && !string.IsNullOrEmpty(uri.Host))
        {
            sanitized = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
            if (uri.AbsolutePath == "/")
            {
                int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
                if (schemeEnd >= 0)
                {
                    int afterScheme = schemeEnd + 3;
                    int nextSlash = url.IndexOf('/', afterScheme);
                    int nextQueryOrFrag = url.IndexOfAny(['?', '#'], afterScheme);
                    bool hadExplicitSlash = nextSlash >= 0 && (nextQueryOrFrag < 0 || nextSlash < nextQueryOrFrag);
                    if (!hadExplicitSlash && sanitized.EndsWith('/'))
                    {
                        sanitized = sanitized[..^1];
                    }
                }
            }
        }
        else
        {
            var ub = new UriBuilder(uri)
            {
                Query = string.Empty,
                Fragment = string.Empty,
                UserName = string.Empty,
                Password = string.Empty
            };
            sanitized = ub.Uri.GetLeftPart(UriPartial.Path);
        }

        return sanitized.Length <= 70 ? sanitized : sanitized[..70];
    }

    public static CdpTabInfo? SelectBestCdpTab(IReadOnlyList<CdpTabInfo> tabs, string? preferredTitle = null) =>
        SelectBestCdpTabCore(tabs, expectedPort: null, preferredTitle);

    public static CdpTabInfo? SelectBestCdpTab(IReadOnlyList<CdpTabInfo> tabs, int expectedPort, string? preferredTitle = null) =>
        SelectBestCdpTabCore(tabs, expectedPort: ClampedPort(expectedPort), preferredTitle);

    private static CdpTabInfo? SelectBestCdpTabCore(IReadOnlyList<CdpTabInfo> tabs, int? expectedPort, string? preferredTitle)
    {
        if (tabs is null || tabs.Count == 0) return null;

        var validPages = new List<CdpTabInfo>(tabs.Count);
        foreach (var tab in tabs)
        {
            if (tab is null || !string.Equals(tab.Type, "page", StringComparison.Ordinal)) continue;
            if (!TryParseLocalCdpWebSocketUrl(tab.WebSocketDebuggerUrl, out int port)) continue;
            if (expectedPort.HasValue && port != expectedPort.Value) continue;
            var urlLow = (tab.Url ?? string.Empty).Trim().ToLowerInvariant();
            if (urlLow.StartsWith("chrome-extension://", StringComparison.Ordinal) ||
                urlLow.StartsWith("edge-extension://", StringComparison.Ordinal) ||
                urlLow.StartsWith("devtools://", StringComparison.Ordinal))
                continue;
            validPages.Add(tab);
        }
        if (validPages.Count == 0) return null;

        var pref = (preferredTitle ?? string.Empty).Trim().ToLowerInvariant();
        if (pref.Length > 0)
        {
            foreach (var tab in validPages)
            {
                if (!string.IsNullOrEmpty(tab.Title) && tab.Title.ToLowerInvariant() == pref)
                    return tab;
            }
            foreach (var tab in validPages)
            {
                var t = (tab.Title ?? string.Empty).Trim().ToLowerInvariant();
                if (t.Length > 0 && (pref.Contains(t, StringComparison.Ordinal) || t.Contains(pref, StringComparison.Ordinal)))
                    return tab;
            }
        }

        foreach (var tab in validPages)
        {
            var low = (tab.Url ?? string.Empty).Trim().ToLowerInvariant();
            if (low.StartsWith("https://", StringComparison.Ordinal) || low.StartsWith("http://", StringComparison.Ordinal))
                return tab;
        }

        return null;
    }

    public static (bool Matched, bool Ok, string ValueOrError) ExtractCdpResponse(string json, int expectedId, int maxOutputChars = 3000)
    {
        if (string.IsNullOrWhiteSpace(json)) return (false, false, string.Empty);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, false, string.Empty);
            if (!root.TryGetProperty("id", out var idProp) ||
                idProp.ValueKind != JsonValueKind.Number ||
                !idProp.TryGetInt32(out int msgId) ||
                msgId != expectedId)
            {
                return (false, false, string.Empty);
            }

            if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
            {
                var msg = errProp.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String
                    ? (mp.GetString() ?? string.Empty)
                    : Truncate(json, 500);
                return (true, false, $"CDP error: {msg}");
            }

            if (root.TryGetProperty("result", out var resProp) &&
                resProp.ValueKind == JsonValueKind.Object &&
                resProp.TryGetProperty("exceptionDetails", out var excProp) &&
                excProp.ValueKind == JsonValueKind.Object)
            {
                var excText = excProp.TryGetProperty("text", out var tp) && tp.ValueKind == JsonValueKind.String
                    ? (tp.GetString() ?? string.Empty)
                    : Truncate(json, 500);
                return (true, false, $"JS exception: {excText}");
            }

            return (true, true, Truncate(json, Math.Max(256, maxOutputChars)));
        }
        catch (JsonException)
        {
            return (false, false, string.Empty);
        }
    }

    private static readonly string[] MergedNavVerbPrefixes = ["open", "visit", "goto"];

    private static readonly HashSet<string> OpenPrefixRealBrands = new(StringComparer.OrdinalIgnoreCase)
    {
        "ai", "router", "source", "streetmap", "collective", "vpn", "ssl", "jdk", "sea", "table", "office"
    };

    public static HashSet<string> ExtractHosts(string text)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return hosts;

        foreach (Match m in ExplicitUrlRegex.Matches(text))
        {
            var raw = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']');
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            {
                hosts.Add(uri.Host.ToLowerInvariant());
            }
        }

        foreach (Match m in BareDomainRegex.Matches(text))
        {
            hosts.Add(m.Value.ToLowerInvariant());
        }

        // Handle STT merging a navigation verb onto a domain ("Openchess.com" -> "chess.com").
        foreach (var host in new List<string>(hosts))
        {
            var lowHost = host.ToLowerInvariant();
            int dotIdx = lowHost.IndexOf('.');
            if (dotIdx <= 0) continue;
            var firstLabel = lowHost[..dotIdx];
            var rest = lowHost[dotIdx..];
            foreach (var verb in MergedNavVerbPrefixes)
            {
                if (!firstLabel.StartsWith(verb, StringComparison.Ordinal)) continue;
                var stripped = firstLabel[verb.Length..];
                if (stripped.Length == 0) continue;
                if (verb == "open" && OpenPrefixRealBrands.Contains(stripped)) continue;
                hosts.Add(stripped + rest);
            }
        }

        var lower = text.ToLowerInvariant();
        int i = 0;
        while (i < lower.Length)
        {
            while (i < lower.Length && !char.IsLetterOrDigit(lower[i])) i++;
            if (i >= lower.Length) break;
            int start = i;
            while (i < lower.Length && char.IsLetterOrDigit(lower[i])) i++;
            var word = lower.Substring(start, i - start);
            if (SpokenBrandHostMap.TryGetValue(word, out var host))
            {
                hosts.Add(host);
            }
            else if (word.StartsWith("open", StringComparison.Ordinal) &&
                     SpokenBrandHostMap.TryGetValue(word["open".Length..], out var openHost))
            {
                hosts.Add(openHost);
            }
            else if (word.StartsWith("goto", StringComparison.Ordinal) &&
                     SpokenBrandHostMap.TryGetValue(word["goto".Length..], out var gotoHost))
            {
                hosts.Add(gotoHost);
            }
        }

        if (lower.Contains(" x ", StringComparison.Ordinal) ||
            lower.EndsWith(" x", StringComparison.Ordinal) ||
            lower.Contains("x.com", StringComparison.Ordinal))
        {
            hosts.Add("x.com");
        }

        return hosts;
    }

    public static string CanonicalAppName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? string.Empty;
        return raw.Trim().ToLowerInvariant() switch
        {
            "brave" or "brave browser" => "Brave Browser",
            "chrome" or "google chrome" => "Google Chrome",
            "edge" or "microsoft edge" or "msedge" => "Microsoft Edge",
            "firefox" or "mozilla firefox" => "Firefox",
            "vscode" or "vs code" or "code" or "visual studio code" => "Visual Studio Code",
            "explorer" or "file explorer" or "windows explorer" => "File Explorer",
            "notepad" => "Notepad",
            "terminal" or "windows terminal" or "wt" => "Windows Terminal",
            "powershell" or "pwsh" or "windows powershell" => "PowerShell",
            "cmd" or "command prompt" => "Command Prompt",
            "word" or "microsoft word" or "winword" => "Microsoft Word",
            "excel" or "microsoft excel" => "Microsoft Excel",
            "powerpoint" or "microsoft powerpoint" => "Microsoft PowerPoint",
            "outlook" or "microsoft outlook" => "Microsoft Outlook",
            "teams" or "microsoft teams" => "Microsoft Teams",
            "whatsapp" or "whats app" => "WhatsApp",
            "slack" => "Slack",
            "discord" => "Discord",
            "spotify" => "Spotify",
            "zoom" => "Zoom",
            "calculator" or "calc" => "Calculator",
            "settings" or "windows settings" => "Settings",
            "paint" or "mspaint" => "Paint",
            "notion" => "Notion",
            "obsidian" => "Obsidian",
            "figma" => "Figma",
            "steam" => "Steam",
            "telegram" => "Telegram",
            "iterm" => "iTerm",
            "notes" => "Notes",
            "mail" => "Mail",
            "messages" or "imessage" => "Messages",
            "finder" => "Finder",
            "safari" => "Safari",
            "arc" => "Arc",
            _ => raw
        };
    }

    /// <summary>
    /// Validates a Windows Store / MSIX Application User Model ID (e.g. <c>5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App</c>)
    /// using a strict character allowlist so it can be passed safely to <c>explorer.exe shell:AppsFolder\&lt;AUMID&gt;</c>.
    /// </summary>
    public static bool TryValidateStoreAppUserModelId(string? candidate, out string aumid)
    {
        aumid = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        string s = candidate.Trim();
        if (s.Length < 5 || s.Length > 180) return false;
        if (s.Contains("..", StringComparison.Ordinal)) return false;

        int bang = s.IndexOf('!');
        if (bang < 3 || bang >= s.Length - 1 || s.IndexOf('!', bang + 1) >= 0) return false;

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '!'))
                return false;
        }

        aumid = s;
        return true;
    }

    /// <summary>
    /// Selects the best matching Microsoft Store / MSIX app from enumerated <c>shell:AppsFolder</c> items.
    /// Prefers exact display-name match, then clean prefix match (e.g. "Outlook (new)"), then package-family fallback.
    /// </summary>
    public static (string DisplayName, string Aumid)? SelectBestStoreAppAumid(
        IEnumerable<(string Name, string Path)> entries,
        string raw,
        string canonical)
    {
        if (entries is null) return null;
        string normRaw = (raw ?? string.Empty).Trim().ToLowerInvariant();
        string normCan = (canonical ?? string.Empty).Trim().ToLowerInvariant();
        if (normRaw.Length == 0 && normCan.Length == 0) return null;

        string strippedCan = normCan.StartsWith("microsoft ", StringComparison.Ordinal)
            ? normCan["microsoft ".Length..].Trim()
            : normCan;
        string compactTarget = (strippedCan.Length > 0 ? strippedCan : normRaw)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        (string DisplayName, string Aumid)? prefixMatch = null;
        (string DisplayName, string Aumid)? packageMatch = null;

        foreach (var (name, path) in entries)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!TryValidateStoreAppUserModelId(path, out string aumid)) continue;

            string display = name.Trim();
            string normName = display.ToLowerInvariant();
            if (normName.Contains("uninstall", StringComparison.Ordinal)) continue;

            if (normName == normRaw || normName == normCan || (strippedCan.Length > 0 && normName == strippedCan))
                return (display, aumid);

            if (prefixMatch is null)
            {
                bool matchesPrefix =
                    (normCan.Length >= 3 && (normName.StartsWith(normCan + " ", StringComparison.Ordinal) || normName.StartsWith(normCan + "(", StringComparison.Ordinal))) ||
                    (strippedCan.Length >= 3 && (normName.StartsWith(strippedCan + " ", StringComparison.Ordinal) || normName.StartsWith(strippedCan + "(", StringComparison.Ordinal))) ||
                    (normRaw.Length >= 3 && (normName.StartsWith(normRaw + " ", StringComparison.Ordinal) || normName.StartsWith(normRaw + "(", StringComparison.Ordinal)));
                if (matchesPrefix)
                    prefixMatch = (display, aumid);
            }

            if (packageMatch is null && compactTarget.Length >= 5)
            {
                int bang = aumid.IndexOf('!');
                string pkg = bang > 0 ? aumid[..bang].ToLowerInvariant() : aumid.ToLowerInvariant();
                if (pkg.Contains(compactTarget, StringComparison.Ordinal))
                    packageMatch = (display, aumid);
            }
        }

        return prefixMatch ?? packageMatch;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
