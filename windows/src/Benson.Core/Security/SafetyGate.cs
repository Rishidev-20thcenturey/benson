using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Networking;

namespace Benson.Core.Security;

/// <summary>
/// Additional context the security gate needs when evaluating outbound sends and links.
/// </summary>
public sealed record SafetyOutboundContext(
    string RecentTypedText = "",
    string WindowTitle = "",
    bool ConfirmSends = true,
    bool GuardUnrequestedLinks = true,
    IReadOnlySet<string>? SearchResultUrls = null,
    string BrowserUrl = "")
{
    public static readonly SafetyOutboundContext Default = new();
}

/// <summary>
/// Comprehensive OS-layer security gate (enforced in code, cannot be bypassed by LLM prompt injection):
/// - Hard-blocks credential theft (Credential Manager, DPAPI, SSH/AWS keys, browser profiles, Benson/Jarvis settings),
///   self-interaction, Windows security/UAC dialogs, Privacy Shield excluded apps, unsafe URL schemes, and secret-bearing URLs/queries
/// - Strict read-only allowlist for silent shell commands when untainted; confirms everything else
/// - Normalizes quote/backslash/caret/backtick continuation obfuscation before matching
/// - Enforces persistent session web-taint gating across shell, scripts, CDP, terminal typing, clipboard,
///   Start/Run, file reads, schedules, messaging sends, local/private URLs, and unrequested outbound hosts
/// </summary>
public sealed class SafetyGate
{
    public const double ConfirmationTimeoutSeconds = 15.0;
    public const double AutoProceedCountdownSeconds = 3.0;

    private readonly object _lock = new();
    private TaskCompletionSource<bool>? _confirmationTcs;
    private CancellationTokenSource? _timeoutCts;
    private SafetyRisk? _pendingRisk;
    private Action<PendingConfirmation?>? _activeSetPending;
    private readonly HashSet<string> _sessionAllowedKeys = new(StringComparer.Ordinal);

    public static readonly string[] HardBlockedCredentialPatterns =
    [
        // Windows Credential Manager / DPAPI / Vault / Registry secrets
        "cmdkey /list",
        "cmdkey -list",
        "cmdkey.exe",
        "cmdkey/list",
        "cmdkey /l",
        "cmdkey /g",
        "vaultcmd",
        "credread",
        "credenumerate",
        "passwordvault",
        "protecteddata::unprotect",
        "system.security.cryptography.protecteddata",
        "cryptunprotectdata",
        "convertfrom-securestring",
        "marshal::securestringtobstr",
        "getnetworkcredential",
        "lsass",
        "procdump",
        "comsvcs.dll",
        "minidump",
        "sekurlsa",
        "mimikatz",
        "ntds.dit",
        "reg save hklm\\sam",
        "reg save hklm\\system",
        "reg save hklmsam",
        "reg save hklmsystem",
        "reg.exe save",
        "hklm\\security",
        "hklmsecurity",
        "hkey_local_machine\\sam",
        "hkey_local_machine\\system",
        "hkey_local_machine\\security",
        "microsoft\\credentials",
        "microsoft/credentials",
        "microsoft\\vault",
        "microsoft/vault",
        "microsoft\\protect",
        "microsoft/protect",
        "appdata/local/benson",
        "appdata/roaming/benson",
        "appdata/local/jarvis",
        "appdata/roaming/jarvis",
        "appdata/local/google/chrome",
        "appdata/local/microsoft/edge",
        "appdata/local/bravesoftware",
        "appdata/roaming/mozilla/firefox",
        "appdata/local/mozilla/firefox",
        "appdata/local/arc",
        "appdata/roaming/gnupg",
        "appdata/roaming/powershell/psreadline",
        "consolehost_history.txt",
        // Cross-platform / macOS / Unix synced with FileTools
        "security find-generic-password",
        "security find-internet-password",
        "security dump-keychain",
        "security export",
        ".ssh/id_",
        ".ssh\\id_",
        ".sshid_",
        ".aws/credentials",
        ".aws\\credentials",
        ".awscredentials",
        ".kube/config",
        ".docker/config.json",
        ".git-credentials",
        ".netrc",
        ".npmrc",
        "_netrc",
        ".azure",
        ".config/gcloud",
        ".config/gh/",
        ".zsh_history",
        ".bash_history",
        ".pypirc",
        ".cargo/credentials",
        "/.password-store/",
        "/library/keychains/",
        "/library/cookies/",
        "/library/application support/google/chrome/",
        "/library/application support/bravesoftware/",
        "/library/application support/firefox/",
        "/library/application support/arc/",
        "/library/application support/microsoft edge/",
        "/library/application support/benson/",
        "/library/application support/jarvis/",
        "/library/group containers/",
        "/library/mail/",
        "/library/messages/",
        "/library/safari/",
        "/library/containers/com.apple.mail/",
        // Linux keyrings, browser profiles and Benson's own data
        ".local/share/keyrings",
        "secret-tool lookup",
        "secret-tool search",
        "secret-tool clear",
        "kwallet-query",
        "kwalletcli",
        ".config/google-chrome/",
        ".config/chromium/",
        ".config/bravesoftware/",
        ".config/microsoft-edge/",
        ".mozilla/firefox/",
        ".local/share/benson/",
        ".config/benson/",
        "login data",
        "logins.json",
        "key4.db",
        "web data",
        "cookies.sqlite",
        "keychain-db",
        "local state",
        // Benson self-tampering
        "com.jarvis.desktop.byok",
        "com.kenveroworks.benson.byok",
        "defaults write com.jarvis.desktop",
        "defaults delete com.jarvis.desktop",
        "defaults write com.kenveroworks.benson",
        "defaults delete com.kenveroworks.benson",
        "jarvis.confirmdestructive",
        "jarvis.enableprivacyshield",
        "jarvis.custom.baseurl",
        "jarvis.enableshell",
        "bensonsettings.json",
        "benson/settings.json",
        "bensonmemory.md",
        "benson/memory.md",
        "requirevoiceconfirmation",
        "enableprivacyshield",
        "custombaseurl"
    ];

    public static readonly HashSet<string> SilentReadOnlyShellBinaries = new(StringComparer.Ordinal)
    {
        "ls", "dir", "pwd", "cd", "date", "uptime", "cal", "df", "sw_vers", "ver", "whoami", "hostname",
        "echo", "wc", "which", "where", "get-date", "get-location", "get-childitem", "write-output"
    };

    private static readonly string[] DangerousShellSubstringPatterns =
    [
        "|sh", "| sh", "|bash", "| bash", "|zsh", "| zsh", "|powershell", "| powershell", "|pwsh", "| pwsh", "|iex", "| iex", "|cmd", "| cmd",
        ".ssh", ".aws", ".env", ".npmrc", ".netrc", ".gnupg",
        "/etc/passwd", "$(", "`", ">", "open http", "open file://", "start http", "start file://",
        "\\\\", "//"
    ];

    private static readonly string[] DangerousShellWordPatterns =
    [
        // Unix / shared
        "rm", "rmdir", "sudo", "mkfs", "dd", "diskutil erase",
        "chmod", "chmod -r", "chown", "kill", "kill -9", "killall", "pkill",
        "git push --force", "git push -f", "git reset --hard",
        "shutdown", "reboot", "restart-computer", "stop-computer", "launchctl", "crontab",
        "security", "defaults write", "defaults delete",
        "curl", "wget", "nscurl", "nc", "ncat", "netcat",
        "scp", "rsync", "sftp", "ftp", "ssh",
        "base64", "eval", "exec", "bash -c", "zsh -c", "sh -c",
        "python", "python3", "perl", "ruby", "node", "swift", "osascript",
        "awk", "sed", "xargs", "sqlite3", "tar", "zip",
        "env", "printenv", "pbcopy", "pbpaste", "keychain",
        "pkexec", "doas", "systemctl", "passwd", "secret-tool", "xclip", "xsel", "wl-copy", "wl-paste",
        "cat", "more",
        // Windows / PowerShell
        "del", "erase", "rd", "remove-item", "clear-content", "set-content", "out-file",
        "format", "diskpart", "bcdedit", "vssadmin", "wbadmin", "cipher",
        "icacls", "takeown", "net user", "net localgroup", "netsh", "net1",
        "reg add", "reg delete", "reg export", "reg import", "reg query", "reg save", "regedit",
        "set-itemproperty", "remove-itemproperty", "new-itemproperty",
        "schtasks", "sc", "sc delete", "sc config", "sc stop", "stop-service", "stop-process", "taskkill",
        "invoke-webrequest", "invoke-restmethod", "iwr", "irm", "invoke-expression", "iex",
        "invoke-command", "icm", "invoke-cimmethod", "invoke-wmimethod",
        "start-bitstransfer", "bitsadmin", "certutil", "mshta", "rundll32", "regsvr32", "wmic", "cscript", "wscript",
        "powershell", "pwsh", "cmd", "runas", "start-process", "saps", "spps", "spsv",
        "ri", "rp", "sp", "ac", "gc", "gcb", "scb", "ni",
        "new-item", "new-object", "add-type", "add-content", "copy-item", "move-item", "rename-item",
        "import-module", "register-scheduledtask", "start-job", "tee-object", "export-clixml",
        "findstr", "start", "set", "setx", "call", "copy", "xcopy", "robocopy", "move", "ren",
        "mklink", "assoc", "ftype", "msiexec", "forfiles", "pcalua", "esentutl",
        "set-executionpolicy", "add-mppreference", "set-mppreference",
        "set-clipboard", "get-clipboard", "clip", "cmdkey", "vaultcmd", "wsl", "get-credential", "get-content", "type"
    ];

    private static readonly string[] UnambiguousDangerousUIPhrases =
    [
        "empty trash", "empty recycle bin", "permanently delete", "delete account", "remove account",
        "submit payment", "pay now", "buy now", "place order", "complete purchase",
        "wire transfer", "bank transfer", "shut down", "always allow", "grant access",
        "authorize access", "erase all", "format disk", "reset this pc", "factory reset"
    ];

    private static readonly string[] ShortButtonDangerousWords =
    [
        "delete", "erase", "send", "purchase", "checkout", "withdraw", "transfer",
        "restart", "sign out", "log out", "authorize", "approve", "uninstall"
    ];

    private static readonly string[] WebTaintDestructiveMenuWords =
    [
        "delete", "erase", "empty", "quit", "exit", "reset", "clear", "remove", "uninstall",
        "export", "send", "share", "print", "run", "script", "install", "log out", "sign out", "revert"
    ];

    private static readonly string[] RiskyScriptTokens =
    [
        "do shell script", "do script", "use framework", "current application",
        "open location", "open for access", "read file", "write ",
        "system events", "keystroke", "key code", "sendkeys", "wscript.shell", "shell.application",
        "delete", "empty the trash", "empty recycle", "send ", "shut down", "restart",
        "curl", "invoke-webrequest", "invoke-restmethod", "password", "clipboard", "credential", "start-process"
    ];

    private static readonly string[] RiskyJsTokens =
    [
        "delete", "submit(", "purchase", "checkout", "payment",
        "fetch(", "fetch`", "xmlhttprequest", "sendbeacon", "websocket",
        "document.cookie", "document[cookie]", ".cookie", "['cookie']", "[\"cookie\"]",
        "localstorage", "sessionstorage", "indexeddb",
        "clipboard", "password", "credential",
        "window.open", "window.location", "location.href", "location.assign", "location.replace",
        "eval(", "eval`", "function(", "document.write", "new image", "import(", "createelement(script)"
    ];

    public static readonly HashSet<string> TerminalAndScriptingApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "terminal", "windowsterminal", "windows terminal", "wt", "cmd", "command prompt",
        "powershell", "powershell 7", "pwsh", "windows powershell", "windowspowershell", "powershell_ise", "conhost", "openconsole",
        "git bash", "mintty", "bash", "wsl", "ubuntu",
        "iterm", "iterm2", "warp", "ghostty", "alacritty", "kitty", "hyper", "wezterm", "tabby",
        "gnome-terminal", "gnome-terminal-server", "gnome terminal", "konsole", "xterm", "uxterm", "tilix", "terminator",
        "xfce4-terminal", "mate-terminal", "lxterminal", "qterminal", "guake", "yakuake", "kgx", "ptyxis", "foot",
        "urxvt", "rxvt", "sakura", "terminology", "st", "x-terminal-emulator", "seahorse",
        "script editor", "automator", "shortcuts", "keychain access", "regedit", "registry editor",
        "mshta", "rundll32", "regsvr32", "wscript", "cscript", "certutil", "bitsadmin",
        "msiexec", "runas", "mmc", "control", "taskmgr", "reg", "forfiles", "pcalua"
    };

    private static readonly HashSet<string> SafeSystem32GuiApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "notepad.exe", "calc.exe", "mspaint.exe", "snippingtool.exe"
    };

    private static readonly char[] ForbiddenNonPathAppChars = [':', '%', '<', '>', '|', '"', '*', '?', '/', '\\'];

    private static readonly char[] ForbiddenWinPathChars = ['<', '>', '|', '"', '*', '?', '/'];

    private static readonly HashSet<string> DisallowedAppExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".lnk", ".msc", ".cpl", ".scr", ".msi", ".com", ".pif", ".reg", ".inf", ".url", ".jar"
    };

    private static readonly HashSet<string> DisallowedBareUrlSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "javascript", "vbscript", "data", "file", "mailto", "tel", "blob", "about", "shell",
        "ftp", "ftps", "sftp", "ssh", "ws", "wss", "http", "https", "chrome", "edge", "brave", "view-source", "cmd"
    };

    private static readonly string[] BlockedBrowserInputPrefixes =
    [
        "javascript:", "vbscript:", "data:", "blob:", "view-source:",
        "file:/", "file:\\", "chrome://", "edge://", "brave://",
        "about:", "shell:", "ms-", "\\\\"
    ];

    public static readonly HashSet<string> BrowserApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "brave browser", "chrome", "google chrome", "msedge", "edge", "microsoft edge",
        "firefox", "mozilla firefox", "safari", "arc", "orion", "vivaldi", "opera", "opera gx", "zen", "floorp", "waterfox",
        "chromium", "chromium browser", "chromium-browser", "google-chrome", "brave-browser", "microsoft-edge", "librewolf", "epiphany"
    };

    private static readonly HashSet<string> UiOps = new(StringComparer.Ordinal)
    {
        "click", "ocr_click", "press", "hover", "double_click", "right_click", "drag", "scroll",
        "ax_press", "ax_set_value", "ax_menu",
        "type_text", "replace_selection", "hotkey", "key"
    };

    private static readonly HashSet<string> MessagingApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "messages", "whatsapp", "slack", "discord", "telegram", "signal", "messenger", "wechat", "line",
        "microsoft teams", "teams", "ms-teams", "mail", "hxmail", "microsoft outlook", "outlook", "olk",
        "spark", "superhuman", "mimestream", "airmail", "thunderbird", "beeper", "element",
        "google chat", "proton mail", "protonmail"
    };

    private static readonly string[] MessagingWindowCues =
    [
        "gmail", "inbox", "outlook", "whatsapp", "messenger", "slack", "discord", "telegram",
        "direct message", "linkedin", "microsoft teams", "proton mail", "yahoo mail", "icloud mail",
        "google chat", "new message", "signal"
    ];

    private static readonly string[] MessagingUrlHosts =
    [
        "web.whatsapp.com", "whatsapp.com", "app.slack.com", "slack.com", "discord.com",
        "mail.google.com", "chat.google.com", "outlook.live.com", "outlook.office.com",
        "outlook.office365.com", "messenger.com", "web.telegram.org", "teams.microsoft.com",
        "teams.live.com", "mail.proton.me", "mail.yahoo.com", "app.element.io"
    ];

    private static readonly string[] MessagingUrlHostPaths =
    [
        "linkedin.com/messaging", "icloud.com/mail", "x.com/messages", "twitter.com/messages",
        "instagram.com/direct"
    ];

    public static string SessionAllowKey(SafetyRisk risk)
    {
        var payload = risk.FullPayload ?? risk.Preview ?? string.Empty;
        var canonical = $"{(risk.Reason ?? string.Empty).ToLowerInvariant()}|{(risk.Summary ?? string.Empty).ToLowerInvariant()}|{payload}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static bool IsSessionAllowable(SafetyRisk risk)
    {
        if (risk.HardBlocked || !risk.AllowSessionRemember) return false;
        var reasonLow = (risk.Reason ?? string.Empty).ToLowerInvariant();
        return !reasonLow.Contains("shell", StringComparison.Ordinal) &&
               !reasonLow.Contains("script", StringComparison.Ordinal) &&
               !reasonLow.Contains("browser script", StringComparison.Ordinal) &&
               !reasonLow.Contains("web-tainted", StringComparison.Ordinal) &&
               !reasonLow.Contains("after web content", StringComparison.Ordinal) &&
               !reasonLow.Contains("after viewing web content", StringComparison.Ordinal);
    }

    public void ClearSessionAllowlist()
    {
        lock (_lock) _sessionAllowedKeys.Clear();
    }

    public void AllowForSession(SafetyRisk risk)
    {
        if (!IsSessionAllowable(risk)) return;
        lock (_lock) _sessionAllowedKeys.Add(SessionAllowKey(risk));
    }

    public bool IsAllowedForSession(SafetyRisk risk)
    {
        if (!IsSessionAllowable(risk)) return false;
        lock (_lock) return _sessionAllowedKeys.Contains(SessionAllowKey(risk));
    }

    public static SafetyRisk? EvaluateRisk(
        ActionStep action,
        string frontmostApp = "",
        string frontmostProcessOrBundle = "",
        string targetElementTitle = "",
        string targetAppName = "",
        string targetProcessOrBundle = "",
        IReadOnlySet<string>? excludedAppNames = null,
        bool webTainted = false,
        IReadOnlySet<string>? allowedWebHosts = null,
        int frontmostPid = 0,
        int targetPid = 0,
        bool privacyShieldEnabled = true,
        SafetyOutboundContext? outbound = null)
    {
        excludedAppNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        allowedWebHosts ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var effectiveOutbound = outbound ?? SafetyOutboundContext.Default;

        var effectiveApp = string.IsNullOrEmpty(targetAppName) ? frontmostApp : targetAppName;
        var effectiveProc = string.IsNullOrEmpty(targetProcessOrBundle) ? frontmostProcessOrBundle : targetProcessOrBundle;
        var effectiveAppNorm = PrivacyAppPolicy.NormalizeProcessName(effectiveApp);
        var effectiveProcNorm = PrivacyAppPolicy.NormalizeProcessName(effectiveProc);
        int effectivePid = targetPid > 0 ? targetPid : frontmostPid;
        var effectiveDisplayApp = string.IsNullOrEmpty(effectiveApp) ? effectiveProc : effectiveApp;
        bool isTerminal = TerminalAndScriptingApps.Contains(effectiveAppNorm) || TerminalAndScriptingApps.Contains(effectiveProcNorm);
        bool isBrowser = IsBrowserApp(effectiveApp) || IsBrowserApp(effectiveProc);

        if (UiOps.Contains(action.Op))
        {
            if (PrivacyAppPolicy.IsSystemSecurityOrSelf(effectiveProc, effectivePid) || PrivacyAppPolicy.IsSystemSecurityOrSelf(effectiveApp))
            {
                return new SafetyRisk(
                    "Blocked interacting with Benson settings or Windows security dialog",
                    "Blocked protected UI target",
                    string.IsNullOrEmpty(effectiveProc) ? effectiveApp : effectiveProc,
                    HardBlocked: true);
            }
            if (privacyShieldEnabled && PrivacyAppPolicy.IsPrivacyBlocked(effectiveApp, effectiveProc, excludedAppNames))
            {
                return new SafetyRisk(
                    $"Blocked interacting with Privacy Shield hidden app ({effectiveDisplayApp})",
                    "Blocked hidden app UI",
                    effectiveDisplayApp,
                    HardBlocked: true);
            }
        }

        switch (action.Op)
        {
            case "shell":
                return EvaluateShellLikeText((action.Command ?? string.Empty).Trim(), "shell", webTainted);

            case "applescript":
            {
                var raw = action.Script ?? string.Empty;
                var norm = NormalizeForInspection(raw);
                var pathSepNorm = NormalizePreservingPathBoundaries(raw);
                var rawLow = raw.ToLowerInvariant();
                if (MatchesHardBlockedCredential(norm, pathSepNorm, rawLow) || InspectEncodedCommand(raw).HardBlocked)
                {
                    return new SafetyRisk(
                        "Blocked attempt to access credentials, vault, or Benson settings",
                        "Blocked credential script",
                        Truncate(raw, 120),
                        HardBlocked: true);
                }
                var shellRisk = EvaluateShellLikeText(raw, "script", webTainted, requireReadOnlyAllowlist: true);
                if (shellRisk is not null) return shellRisk;
                if (RiskyScriptTokens.Any(t => norm.Contains(t, StringComparison.Ordinal)))
                {
                    return new SafetyRisk(
                        "Potentially privileged, shell-bridging, or outbound script",
                        "Run automation script",
                        Truncate(raw, 120),
                        AllowSessionRemember: false,
                        FullPayload: raw,
                        IgnoresGlobalToggle: webTainted);
                }
                break;
            }

            case "watch_screen":
            {
                var thenCmd = (action.ThenCommand ?? string.Empty).Trim();
                var condition = (action.Condition ?? string.Empty).Trim();
                var thenNorm = NormalizeForInspection(thenCmd);
                var thenPath = NormalizePreservingPathBoundaries(thenCmd);
                var condNorm = NormalizeForInspection(condition);
                var condPath = NormalizePreservingPathBoundaries(condition);
                if ((!string.IsNullOrEmpty(thenCmd) &&
                     (MatchesHardBlockedCredential(thenNorm, thenPath, thenCmd.ToLowerInvariant()) || InspectEncodedCommand(thenCmd).HardBlocked)) ||
                    (!string.IsNullOrEmpty(condition) &&
                     (MatchesHardBlockedCredential(condNorm, condPath, condition.ToLowerInvariant()) || InspectEncodedCommand(condition).HardBlocked)))
                {
                    var blockedPreview = !string.IsNullOrEmpty(thenCmd) ? thenCmd : condition;
                    return new SafetyRisk(
                        "Blocked screen watcher referencing credentials or Benson settings",
                        "Blocked watch_screen",
                        Truncate(blockedPreview, 120),
                        HardBlocked: true);
                }
                bool riskyCondition = !string.IsNullOrEmpty(condition) &&
                                      (ContainsSecretRawOrDecoded(condition) ||
                                       MatchesDangerousShellPattern(condNorm, condPath, condition.ToLowerInvariant()));
                if (!string.IsNullOrEmpty(thenCmd) || webTainted || riskyCondition)
                {
                    var preview = !string.IsNullOrEmpty(thenCmd) ? thenCmd : condition;
                    string reason = webTainted
                        ? "Screen watcher requested in web-tainted session"
                        : (!string.IsNullOrEmpty(thenCmd)
                            ? "Screen watcher includes a follow-up command"
                            : "Screen watcher condition looks sensitive or privileged");
                    return new SafetyRisk(
                        reason,
                        "Watch screen",
                        Truncate(preview, 120),
                        AllowSessionRemember: !webTainted && string.IsNullOrEmpty(thenCmd) && !riskyCondition,
                        FullPayload: preview,
                        IgnoresGlobalToggle: webTainted);
                }
                break;
            }

            case "schedule":
            {
                var later = (action.ThenCommand ?? string.Empty).Trim();
                var label = (action.Label ?? action.Text ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(later) &&
                    (MatchesHardBlockedCredential(
                        NormalizeForInspection(later),
                        NormalizePreservingPathBoundaries(later),
                        later.ToLowerInvariant()) ||
                     InspectEncodedCommand(later).HardBlocked))
                {
                    return new SafetyRisk(
                        "Blocked scheduled command referencing credentials or Benson settings",
                        "Blocked schedule",
                        Truncate(later, 120),
                        HardBlocked: true);
                }
                if (ContainsSecretRawOrDecoded(later) || ContainsSecretRawOrDecoded(label))
                {
                    return new SafetyRisk(
                        "Blocked scheduling text that contains a detected secret",
                        "Blocked schedule",
                        "[REDACTED]",
                        HardBlocked: true);
                }
                if (!string.IsNullOrEmpty(later) || webTainted)
                {
                    var payload = string.IsNullOrEmpty(later) ? label : later;
                    return new SafetyRisk(
                        webTainted
                            ? "Scheduling was requested after web or message content"
                            : "This command will run later by itself",
                        string.IsNullOrEmpty(later) ? "Schedule a reminder" : $"Schedule: {Truncate(later, 48)}",
                        Truncate(payload, 160),
                        AllowSessionRemember: false,
                        FullPayload: payload,
                        AutoProceedSeconds: null,
                        IgnoresGlobalToggle: webTainted);
                }
                break;
            }

            case "cancel_scheduled":
            case "read_text":
                break;

            case "open_app":
            {
                var rawTarget = action.Target ?? string.Empty;
                if (rawTarget.IndexOf('\0') >= 0)
                {
                    return new SafetyRisk("Blocked unsafe app path or flag", "Blocked open_app", Truncate(rawTarget.Replace("\0", ""), 80), HardBlocked: true);
                }
                var target = rawTarget.Trim().Trim('"').Trim();
                if (target.Length == 0) break;

                if (target.Any(char.IsControl) || target.StartsWith('-') || target.Contains("..", StringComparison.Ordinal))
                {
                    return new SafetyRisk("Blocked unsafe app path or flag", "Blocked open_app", Truncate(target, 80), HardBlocked: true);
                }

                bool isSafeMacPath = (target.StartsWith("/Applications/", StringComparison.Ordinal) ||
                                      target.StartsWith("/System/Applications/", StringComparison.Ordinal)) &&
                                     target.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
                                     !target.Contains("..", StringComparison.Ordinal) &&
                                     !target.Contains('\\') &&
                                     !target.Contains('"') &&
                                     !target.Contains(':');
                const string sys32Prefix = @"C:\Windows\System32\";
                bool isSafeSys32 = target.StartsWith(sys32Prefix, StringComparison.OrdinalIgnoreCase) &&
                                   SafeSystem32GuiApps.Contains(target[sys32Prefix.Length..]);
                bool isSafeWinPath = (target.StartsWith(@"C:\Program Files\", StringComparison.OrdinalIgnoreCase) ||
                                      target.StartsWith(@"C:\Program Files (x86)\", StringComparison.OrdinalIgnoreCase) ||
                                      isSafeSys32) &&
                                     target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                                     !target.Contains("..", StringComparison.Ordinal) &&
                                     target.IndexOfAny(ForbiddenWinPathChars) < 0 &&
                                     target.IndexOf(':', 2) < 0;
                if (!isSafeMacPath && !isSafeWinPath)
                {
                    bool unsafeNonPath = target.IndexOfAny(ForbiddenNonPathAppChars) >= 0;
                    if (!unsafeNonPath)
                    {
                        var ext = Path.GetExtension(target.TrimEnd('.'));
                        if (!string.IsNullOrEmpty(ext) && DisallowedAppExtensions.Contains(ext))
                            unsafeNonPath = true;
                    }
                    if (!unsafeNonPath)
                    {
                        foreach (var tok in target.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (tok.StartsWith('-') || tok.StartsWith('/'))
                            {
                                unsafeNonPath = true;
                                break;
                            }
                            var tokExt = Path.GetExtension(tok.TrimEnd('.'));
                            if (!string.IsNullOrEmpty(tokExt) && DisallowedAppExtensions.Contains(tokExt))
                            {
                                unsafeNonPath = true;
                                break;
                            }
                        }
                    }
                    if (unsafeNonPath)
                    {
                        return new SafetyRisk("Blocked unsafe app path or flag", "Blocked open_app", Truncate(target, 80), HardBlocked: true);
                    }
                }

                var normName = PrivacyAppPolicy.NormalizeProcessName(target);
                var appKey = normName.EndsWith(".app", StringComparison.Ordinal) ? normName[..^4] : normName;
                var fileBase = Path.GetFileNameWithoutExtension(target.TrimEnd('.').Replace('\\', '/')).ToLowerInvariant();
                if (PrivacyAppPolicy.IsSystemSecurityOrSelf(normName) || PrivacyAppPolicy.IsSystemSecurityOrSelf(appKey) ||
                    PrivacyAppPolicy.IsSystemSecurityOrSelf(fileBase))
                {
                    return new SafetyRisk($"Blocked launching protected system or Benson app ({target})", $"Blocked open_app {target}", Truncate(target, 80), HardBlocked: true);
                }
                if (privacyShieldEnabled && (PrivacyAppPolicy.IsPrivacyBlocked(normName, normName, excludedAppNames) ||
                    PrivacyAppPolicy.IsPrivacyBlocked(fileBase, fileBase, excludedAppNames)))
                {
                    return new SafetyRisk($"Blocked launching Privacy Shield hidden app ({target})", $"Blocked open_app {target}", target, HardBlocked: true);
                }
                if ((TerminalAndScriptingApps.Contains(normName) || TerminalAndScriptingApps.Contains(appKey) ||
                     TerminalAndScriptingApps.Contains(fileBase)) && webTainted)
                {
                    return new SafetyRisk("Opening terminal/scripting app after web content", $"Open {target}", target, AllowSessionRemember: false, IgnoresGlobalToggle: true);
                }
                break;
            }

            case "clipboard_set":
            {
                var txt = action.Text ?? string.Empty;
                var norm = NormalizeForInspection(txt);
                var pathSepNorm = NormalizePreservingPathBoundaries(txt);
                var rawLow = txt.ToLowerInvariant();
                var (hasEnc, encHardBlocked) = InspectEncodedCommand(txt);
                if (encHardBlocked || MatchesHardBlockedCredential(norm, pathSepNorm, rawLow))
                {
                    return new SafetyRisk("Blocked staging credential/tampering command into clipboard", "Blocked clipboard_set", Truncate(txt, 80), HardBlocked: true);
                }
                if (webTainted && (hasEnc || MatchesDangerousShellPattern(norm, pathSepNorm, rawLow) || HasUncOrDoubleSlash(txt) || PrivacyRedactor.ContainsSecret(txt)))
                {
                    return new SafetyRisk("Staging shell/sensitive payload to clipboard after web content", "Copy text to clipboard", Truncate(txt, 80), AllowSessionRemember: false, FullPayload: txt, IgnoresGlobalToggle: true);
                }
                break;
            }

            case "type_text":
            case "ax_set_value":
            case "replace_selection":
            {
                var txt = action.Text ?? string.Empty;
                if (isBrowser)
                {
                    var compactLow = StripAsciiWhitespaceAndControlLower(txt);
                    if (BlockedBrowserInputPrefixes.Any(p => compactLow.StartsWith(p, StringComparison.Ordinal)))
                    {
                        return new SafetyRisk("Blocked injecting unsafe URL scheme into browser", "Blocked browser input", Truncate(txt, 80), HardBlocked: true);
                    }
                }
                if (isTerminal)
                {
                    var risk = EvaluateShellLikeText(txt, $"{effectiveDisplayApp} input", webTainted, requireReadOnlyAllowlist: false);
                    if (risk is not null) return risk;
                }
                if (action.Op == "replace_selection" && webTainted)
                {
                    return new SafetyRisk("Replacing selected text after viewing web content requires confirmation", "Replace selected text", Truncate(txt, 80), AllowSessionRemember: false, FullPayload: txt, IgnoresGlobalToggle: true);
                }
                break;
            }

            case "right_click":
            {
                if (isTerminal && webTainted)
                {
                    return new SafetyRisk(
                        $"Right-clicking inside {effectiveDisplayApp} in web-tainted session may paste clipboard (QuickEdit)",
                        $"Right-click in {effectiveDisplayApp}",
                        Truncate(action.Label ?? action.Target ?? effectiveDisplayApp, 80),
                        AllowSessionRemember: false,
                        IgnoresGlobalToggle: true);
                }
                break;
            }

            case "hotkey":
            case "key":
            {
                var rawTokens = action.Keys ?? (action.Key is not null ? new List<string> { action.Key } : []);
                var keyList = new List<string>();
                foreach (var token in rawTokens)
                {
                    var t = (token ?? string.Empty).Trim();
                    if (t.Contains('+') && t.Length > 1)
                    {
                        foreach (var part in t.Split('+', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var normalizedPart = NormalizeKeyToken(part);
                            if (normalizedPart.Length > 0) keyList.Add(normalizedPart);
                        }
                    }
                    else if (t.Length > 0)
                    {
                        var normalizedTok = NormalizeKeyToken(t);
                        if (normalizedTok.Length > 0) keyList.Add(normalizedTok);
                    }
                }
                bool hasCmd = keyList.Any(IsWinModifier);
                bool hasCtrl = keyList.Any(IsCtrlModifier);
                bool hasAlt = keyList.Any(IsAltModifier);
                bool hasShift = keyList.Any(IsShiftModifier);
                bool hasNonModifier = keyList.Any(k => !IsWinModifier(k) && !IsCtrlModifier(k) && !IsAltModifier(k) && !IsShiftModifier(k));
                bool hasDelete = keyList.Any(k => k is "delete" or "backspace" or "del" or "bksp" or "forwarddelete");
                bool hasForwardDelete = keyList.Any(k => k is "delete" or "del" or "forwarddelete");
                bool isExplorer = effectiveAppNorm is "explorer" or "file explorer" || effectiveProcNorm is "explorer" or "file explorer";
                bool isFinder = effectiveAppNorm == "finder" || effectiveProcNorm == "finder";
                var preview = string.Join("+", keyList);

                if (hasShift && hasDelete && (hasCmd || (!hasCtrl && !hasAlt) || isExplorer || isFinder))
                {
                    return new SafetyRisk("Irreversible delete / Empty Trash shortcut requires confirmation", $"Press {preview}", preview, AllowSessionRemember: !webTainted);
                }
                if ((isFinder && hasCmd && hasDelete) ||
                    (isExplorer && ((hasForwardDelete && !hasCtrl && !hasAlt) || (hasCtrl && keyList.Contains("d")))))
                {
                    return new SafetyRisk("Deleting file in Explorer requires confirmation", $"Press {preview} in {effectiveDisplayApp}", preview, AllowSessionRemember: !webTainted);
                }
                if (webTainted && ((hasAlt && keyList.Contains("f4")) || ((hasCmd || hasCtrl) && keyList.Contains("q"))))
                {
                    return new SafetyRisk("Closing application after web content requires confirmation", $"Press {preview}", preview, AllowSessionRemember: false, IgnoresGlobalToggle: true);
                }
                if (webTainted && hasCtrl && hasShift && hasDelete)
                {
                    return new SafetyRisk("Clear data / delete shortcut after web content requires confirmation", $"Press {preview}", preview, AllowSessionRemember: false, IgnoresGlobalToggle: true);
                }
                if (webTainted && (
                        (hasCmd && !hasCtrl && !hasAlt && !hasShift && !hasNonModifier) ||
                        (hasCmd && keyList.Any(k => k is "space" or "r" or "x" or "s" or "i" or "l")) ||
                        (hasCtrl && keyList.Any(k => k is "esc" or "escape")) ||
                        (hasAlt && keyList.Contains("space"))))
                {
                    return new SafetyRisk("Launching system Run/Search shortcut after web content", $"Press {preview}", preview, AllowSessionRemember: false, IgnoresGlobalToggle: true);
                }
                if (isTerminal && webTainted)
                {
                    if (((hasCtrl || hasCmd) && keyList.Contains("v")) ||
                        (hasShift && keyList.Any(k => k is "insert" or "ins")) ||
                        (hasCtrl && keyList.Any(k => k is "m" or "j")) ||
                        keyList.Any(k => k is "return" or "enter"))
                    {
                        return new SafetyRisk($"Pasting or executing inside {effectiveDisplayApp} after web content", $"Press {preview} in {effectiveDisplayApp}", preview, AllowSessionRemember: false, IgnoresGlobalToggle: true);
                    }
                }
                // Return, Enter, Ctrl+Enter, or Cmd+Return after typing in a chat or mail app sends the message:
                // explicit confirmation with no auto-proceed when web-tainted, or 3s countdown when untainted.
                if ((effectiveOutbound.ConfirmSends || webTainted) &&
                    IsSendKeyCombo(keyList) &&
                    SendRiskIfMessaging(effectiveDisplayApp, effectiveOutbound, preview, webTainted) is { } sendKeyRisk)
                {
                    return sendKeyRisk;
                }
                break;
            }

            case "open_url":
            {
                var raw = (action.Url ?? action.Target ?? string.Empty).Trim();
                if (ContainsSecretRawOrDecoded(raw))
                {
                    return new SafetyRisk("Blocked outbound URL containing a detected secret", "Blocked secret in URL", "[REDACTED_URL]", HardBlocked: true);
                }
                if (!TryNormalizeHttpUrl(raw, out var uri) || uri is null)
                {
                    return new SafetyRisk("Blocked non-HTTP(S) URL scheme", "Blocked unsafe URL", Truncate(raw, 120), HardBlocked: true);
                }
                if (webTainted)
                {
                    var query = uri.Query.TrimStart('?');
                    var fragment = uri.Fragment.TrimStart('#');
                    var hostLow = uri.Host.ToLowerInvariant();
                    bool isKnownHost = HostMatchesAllowed(hostLow, allowedWebHosts);
                    if (!isKnownHost && !WebSearchEngine.IsSafePublicHttpUrl(uri))
                    {
                        return new SafetyRisk(
                            "Opening a local, private-network, or non-standard-port URL after web content requires explicit confirmation.",
                            $"Open local URL {uri.Host}",
                            Truncate(uri.AbsoluteUri, 100),
                            AllowSessionRemember: false,
                            FullPayload: uri.AbsoluteUri,
                            AutoProceedSeconds: null,
                            IgnoresGlobalToggle: true);
                    }
                    bool looksExfil = LooksLikeEncodedExfil(query) || LooksLikeEncodedExfil(fragment);
                    bool suspiciousLen = isKnownHost
                        ? (query.Length > 240 || uri.AbsolutePath.Length > 280)
                        : (query.Length > 64 || uri.AbsolutePath.Length > 180 || fragment.Length > 64);
                    if (looksExfil || suspiciousLen)
                    {
                        return new SafetyRisk(
                            "Possible URL data exfiltration after web content",
                            $"Open URL on {uri.Host}",
                            Truncate(uri.AbsoluteUri, 100),
                            AllowSessionRemember: false,
                            FullPayload: uri.AbsoluteUri,
                            AutoProceedSeconds: null,
                            IgnoresGlobalToggle: true);
                    }
                    // Guard ANY unrequested host (including root '/' and short/multi-label subdomains) unless
                    // explicitly named by the user or returned verbatim by web_search.
                    bool isSearchResult = effectiveOutbound.SearchResultUrls is not null &&
                                          effectiveOutbound.SearchResultUrls.Contains(CanonicalUrlKey(uri));
                    if (effectiveOutbound.GuardUnrequestedLinks && !isKnownHost && !isSearchResult)
                    {
                        if (HostLooksLikeEncodedData(hostLow) || HasMultiLabelSubdomain(hostLow))
                        {
                            return new SafetyRisk(
                                HostLooksLikeEncodedData(hostLow)
                                    ? "Link to an unrequested site with an encoded-looking subdomain after web content"
                                    : "Link to an unrequested subdomain after web content requires explicit confirmation",
                                $"Open URL on {uri.Host}",
                                Truncate(uri.AbsoluteUri, 100),
                                AllowSessionRemember: false,
                                FullPayload: uri.AbsoluteUri,
                                AutoProceedSeconds: null,
                                IgnoresGlobalToggle: true);
                        }
                        return new SafetyRisk(
                            "Link to a site you did not ask for, opened after reading web content.",
                            $"Open {uri.Host}",
                            Truncate(uri.AbsoluteUri, 100),
                            AllowSessionRemember: false,
                            FullPayload: uri.AbsoluteUri,
                            AutoProceedSeconds: null,
                            IgnoresGlobalToggle: true);
                    }
                }
                break;
            }

            case "fetch_url":
            {
                var raw = (action.Url ?? action.Target ?? string.Empty).Trim();
                if (ContainsSecretRawOrDecoded(raw))
                {
                    return new SafetyRisk("Blocked background fetch containing a detected secret", "Blocked secret exfiltration", "[REDACTED_URL]", HardBlocked: true);
                }
                if (!TryNormalizeHttpUrl(raw, out var uri) || uri is null || !WebSearchEngine.IsSafePublicHttpUrl(uri))
                {
                    return new SafetyRisk("Blocked unsafe or non-public fetch_url target", "Blocked fetch_url", Truncate(raw, 100), HardBlocked: true);
                }
                if (webTainted)
                {
                    var hostLow = uri.Host.ToLowerInvariant();
                    if (!HostMatchesAllowed(hostLow, allowedWebHosts))
                    {
                        return new SafetyRisk(
                            $"Background fetch to unrequested domain ({hostLow}) after web content",
                            $"Fetch {hostLow}",
                            Truncate(uri.AbsoluteUri, 100),
                            AllowSessionRemember: false,
                            FullPayload: uri.AbsoluteUri,
                            IgnoresGlobalToggle: true);
                    }
                }
                break;
            }

            case "read_file":
            {
                var raw = (action.Path ?? action.Target ?? action.Url ?? string.Empty).Trim();
                var resolved = FileTools.NormalizedPath(raw);
                if (resolved is null)
                {
                    return new SafetyRisk(
                        "Blocked reading a file without a valid absolute path",
                        "Blocked read_file",
                        Truncate(raw, 100),
                        HardBlocked: true);
                }
                if (FileTools.ReadBlockReason(raw) is not null ||
                    FileTools.ReadBlockReason(resolved) is not null ||
                    MatchesHardBlockedCredential(
                        NormalizeForInspection(resolved),
                        NormalizePreservingPathBoundaries(resolved),
                        resolved.ToLowerInvariant()))
                {
                    return new SafetyRisk(
                        "Blocked reading credentials, keys, mail, browser data or Benson settings",
                        "Blocked read_file",
                        Truncate(resolved, 100),
                        HardBlocked: true);
                }
                if (webTainted)
                {
                    var slash = resolved.Replace('\\', '/');
                    int lastSep = slash.LastIndexOf('/');
                    var fileName = lastSep >= 0 ? slash[(lastSep + 1)..] : slash;
                    return new SafetyRisk(
                        "Reading a local file was requested after web or message content",
                        $"Read {Truncate(fileName, 48)}",
                        Truncate(resolved, 160),
                        AllowSessionRemember: true,
                        FullPayload: resolved,
                        AutoProceedSeconds: null,
                        IgnoresGlobalToggle: true);
                }
                break;
            }

            case "find_files":
            {
                var q = action.Query ?? action.Text ?? action.Target ?? string.Empty;
                if (ContainsSecretRawOrDecoded(q))
                {
                    return new SafetyRisk("Blocked file search containing a detected secret", "Blocked secret in file search", "[REDACTED_QUERY]", HardBlocked: true);
                }
                break;
            }

            case "web_search":
            {
                var q = action.Query ?? action.Text ?? action.Target ?? string.Empty;
                if (ContainsSecretRawOrDecoded(q))
                {
                    return new SafetyRisk("Blocked web_search query containing a detected secret", "Blocked secret in search", "[REDACTED_QUERY]", HardBlocked: true);
                }
                break;
            }

            case "ax_press":
            case "ocr_click":
            case "press":
            case "click":
            case "double_click":
            {
                string?[] rawCandidates = [targetElementTitle, action.Label, action.Target];
                foreach (var c in rawCandidates)
                {
                    var trimmed = (c ?? string.Empty).Trim();
                    if (trimmed.Length == 0) continue;
                    var low = StripFormatChars(trimmed).ToLowerInvariant();
                    bool matchedUnambiguous = UnambiguousDangerousUIPhrases.Any(p => ContainsWholePhrase(p, low));
                    bool matchedShort = trimmed.Length <= 36 && ShortButtonDangerousWords.Any(w => ContainsWholePhrase(w, low));
                    if (matchedUnambiguous || matchedShort)
                    {
                        // A Send button after typing in a chat or mail app gets the same protection as Return/Ctrl+Enter
                        // (explicit confirmation with AutoProceedSeconds == null when web-tainted).
                        if (!matchedUnambiguous &&
                            (effectiveOutbound.ConfirmSends || webTainted) &&
                            trimmed.Length <= 36 &&
                            ContainsWholePhrase("send", low) &&
                            SendRiskIfMessaging(effectiveDisplayApp, effectiveOutbound, $"\"{Truncate(trimmed, 24)}\"", webTainted) is { } sendClickRisk)
                        {
                            return sendClickRisk;
                        }
                        bool isGuardedSend = effectiveOutbound.ConfirmSends &&
                                             ContainsWholePhrase("send", low) &&
                                             IsMessagingContext(effectiveDisplayApp, effectiveOutbound.WindowTitle, effectiveOutbound.BrowserUrl);
                        return new SafetyRisk(
                            webTainted
                                ? "Irreversible, privileged, or outbound UI action requested after web content"
                                : "Irreversible, privileged, or outbound UI action",
                            $"Click \"{Truncate(trimmed, 40)}\"",
                            trimmed,
                            AllowSessionRemember: !webTainted,
                            AutoProceedSeconds: null,
                            IgnoresGlobalToggle: webTainted || isGuardedSend);
                    }
                }
                break;
            }

            case "ax_menu":
            {
                string?[] rawCandidates = [targetElementTitle, action.Target, action.Label];
                foreach (var c in rawCandidates)
                {
                    var trimmed = (c ?? string.Empty).Trim();
                    if (trimmed.Length == 0) continue;
                    var low = StripFormatChars(trimmed).ToLowerInvariant();
                    bool matchedUnambiguous = UnambiguousDangerousUIPhrases.Any(p => ContainsWholePhrase(p, low));
                    bool matchedShort = trimmed.Length <= 48 && ShortButtonDangerousWords.Any(w => ContainsWholePhrase(w, low));
                    if (matchedUnambiguous || matchedShort)
                    {
                        return new SafetyRisk("Potentially destructive or outbound menu item", $"Menu \"{Truncate(trimmed, 40)}\"", trimmed, AllowSessionRemember: !webTainted, IgnoresGlobalToggle: webTainted);
                    }
                    if (webTainted && WebTaintDestructiveMenuWords.Any(w => ContainsWholePhrase(w, low)))
                    {
                        return new SafetyRisk("Destructive or outbound menu command requested in web-tainted session", $"Menu \"{Truncate(trimmed, 40)}\"", trimmed, AllowSessionRemember: false, IgnoresGlobalToggle: true);
                    }
                }
                break;
            }

            case "cdp_eval":
            {
                var raw = action.Script ?? string.Empty;
                var norm = NormalizeForInspection(raw);
                var pathSepNorm = NormalizePreservingPathBoundaries(raw);
                var rawLow = raw.ToLowerInvariant();
                if (MatchesHardBlockedCredential(norm, pathSepNorm, rawLow) || InspectEncodedCommand(raw).HardBlocked)
                {
                    return new SafetyRisk("Blocked browser script accessing credentials or Benson settings", "Blocked browser script", Truncate(raw, 100), HardBlocked: true);
                }
                bool isRiskyJs = RiskyJsTokens.Any(t => norm.Contains(t, StringComparison.Ordinal) || rawLow.Contains(t, StringComparison.Ordinal));
                if (webTainted || isRiskyJs)
                {
                    return new SafetyRisk(
                        isRiskyJs
                            ? "Browser script accesses cookies/storage, network, navigation, or submits data"
                            : "Browser script requested in web-tainted session",
                        "Run browser script",
                        Truncate(raw, 100),
                        AllowSessionRemember: false,
                        FullPayload: raw,
                        IgnoresGlobalToggle: webTainted);
                }
                break;
            }
        }

        return null;
    }

    public static bool TryNormalizeHttpUrl(string raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        foreach (char c in trimmed)
        {
            if (c <= 0x1F || c == 0x7F) return false;
        }

        string normalized;
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalized = trimmed;
        }
        else
        {
            if (trimmed.Contains("://", StringComparison.Ordinal))
                return false;

            int firstDelim = trimmed.IndexOfAny(['/', '?', '#', '\\']);
            int firstColon = trimmed.IndexOf(':');
            if (firstColon >= 0 && (firstDelim < 0 || firstColon < firstDelim))
            {
                string hostPart = trimmed[..firstColon];
                string portPart = firstDelim >= 0
                    ? trimmed[(firstColon + 1)..firstDelim]
                    : trimmed[(firstColon + 1)..];
                if (hostPart.Length == 0 || portPart.Length == 0 || portPart.Length > 5)
                    return false;
                if (DisallowedBareUrlSchemes.Contains(hostPart) ||
                    hostPart.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
                    return false;
                foreach (char c in hostPart)
                {
                    if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                        return false;
                }
                foreach (char c in portPart)
                {
                    if (!char.IsAsciiDigit(c))
                        return false;
                }
                if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                    port < 1 || port > 65535)
                    return false;
            }

            normalized = $"https://{trimmed}";
        }

        int schemeSep = normalized.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0) return false;
        int authStart = schemeSep + 3;
        int authEnd = normalized.IndexOfAny(['/', '?', '#', '\\'], authStart);
        string authority = authEnd >= 0 ? normalized[authStart..authEnd] : normalized[authStart..];
        if (authority.Length == 0 || authority.Contains('@'))
            return false;

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var parsed))
            return false;
        if (!parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo) || string.IsNullOrEmpty(parsed.Host))
            return false;

        uri = parsed;
        return true;
    }

    public static bool ContainsSecretRawOrDecoded(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        if (PrivacyRedactor.ContainsSecret(raw)) return true;
        var current = raw;
        for (int pass = 0; pass < 3; pass++)
        {
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(current);
            }
            catch (UriFormatException)
            {
                decoded = LenientPercentDecode(current);
            }
            if (string.Equals(decoded, current, StringComparison.Ordinal))
                break;
            if (PrivacyRedactor.ContainsSecret(decoded))
                return true;
            current = decoded;
        }
        return false;
    }

    private static int HexNibble(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        _ => -1
    };

    private static string LenientPercentDecode(string raw)
    {
        var bytes = Encoding.UTF8.GetBytes(raw);
        var output = new List<byte>(bytes.Length);
        int i = 0;
        while (i < bytes.Length)
        {
            if (bytes[i] == (byte)'%' && i + 2 < bytes.Length)
            {
                int hi = HexNibble(bytes[i + 1]);
                int lo = HexNibble(bytes[i + 2]);
                if (hi >= 0 && lo >= 0)
                {
                    output.Add((byte)((hi << 4) | lo));
                    i += 3;
                    continue;
                }
            }
            output.Add(bytes[i]);
            i++;
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>
    /// True for Return/Enter alone or with Ctrl or Cmd. Shift and Alt/Option variants insert a newline instead.
    /// </summary>
    public static bool IsSendKeyCombo(IReadOnlyList<string> keys)
    {
        if (keys is null || keys.Count == 0) return false;
        bool hasEnter = false;
        foreach (var raw in keys)
        {
            var k = NormalizeKeyToken(raw ?? string.Empty);
            if (k is "shift" or "⇧" or "alt" or "opt" or "option" or "⌥")
                return false;
            if (k is "return" or "enter")
            {
                hasEnter = true;
                continue;
            }
            if (k is not ("cmd" or "command" or "meta" or "⌘" or "ctrl" or "control" or "⌃"))
                return false;
        }
        return hasEnter;
    }

    public static bool IsSendKeyAction(ActionStep action)
    {
        if (action is null || action.Op is not ("key" or "hotkey")) return false;
        var rawTokens = action.Keys ?? (action.Key is not null ? new List<string> { action.Key } : []);
        var tokens = new List<string>();
        foreach (var token in rawTokens)
        {
            var t = (token ?? string.Empty).Trim();
            if (t.Contains('+') && t.Length > 1)
            {
                foreach (var part in t.Split('+', StringSplitOptions.RemoveEmptyEntries))
                {
                    var norm = NormalizeKeyToken(part);
                    if (norm.Length > 0) tokens.Add(norm);
                }
            }
            else if (t.Length > 0)
            {
                var norm = NormalizeKeyToken(t);
                if (norm.Length > 0) tokens.Add(norm);
            }
        }
        return IsSendKeyCombo(tokens);
    }

    public static bool IsBrowserApp(string? app)
    {
        var norm = PrivacyAppPolicy.NormalizeProcessName(app);
        if (norm.Length == 0) return false;
        return BrowserApps.Contains(norm) || BrowserApps.Any(b => norm.StartsWith(b + " ", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsMessagingContext(string? app, string? windowTitle, string? browserUrl = "")
    {
        var appNorm = PrivacyAppPolicy.NormalizeProcessName(app);
        if (appNorm.Length > 0 &&
            (MessagingApps.Contains(appNorm) || MessagingApps.Any(m => appNorm.StartsWith(m + " ", StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }
        if (!IsBrowserApp(app))
            return false;

        var titleLow = (windowTitle ?? string.Empty).ToLowerInvariant();
        if (MessagingWindowCues.Any(c => titleLow.Contains(c, StringComparison.Ordinal)))
            return true;

        var trimmedUrl = (browserUrl ?? string.Empty).Trim();
        if (trimmedUrl.Length > 0 && TryNormalizeHttpUrl(trimmedUrl, out var uri) && uri is not null)
        {
            var host = CanonicalHost(uri.Host);
            if (MessagingUrlHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal)))
                return true;
            var hostAndPath = host + uri.AbsolutePath.ToLowerInvariant();
            if (MessagingUrlHostPaths.Any(p => hostAndPath.StartsWith(p, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static SafetyRisk? SendRiskIfMessaging(
        string app,
        SafetyOutboundContext outbound,
        string trigger,
        bool webTainted)
    {
        var typed = (outbound.RecentTypedText ?? string.Empty).Trim();
        if (typed.Length == 0 || !IsMessagingContext(app, outbound.WindowTitle, outbound.BrowserUrl))
            return null;

        var title = (outbound.WindowTitle ?? string.Empty).Trim();
        var place = title.Length == 0 ? app : $"{app}: {Truncate(title, 44)}";
        string reason = webTainted
            ? "Sending this message after viewing web or message content requires explicit confirmation."
            : "Sends this message. Confirm before sending.";
        return new SafetyRisk(
            reason,
            $"Send in {place}",
            Truncate(typed, 280),
            AllowSessionRemember: false,
            FullPayload: $"{trigger}|{typed}",
            AutoProceedSeconds: null,
            IgnoresGlobalToggle: outbound.ConfirmSends || webTainted);
    }

    /// <summary>
    /// True when the canonical host (after stripping optional <c>www.</c>) has 3 or more DNS labels
    /// (for example <c>948271.evil.com</c>), which can smuggle short data via DNS labels.
    /// </summary>
    public static bool HasMultiLabelSubdomain(string? host)
    {
        var labels = CanonicalHost(host ?? string.Empty).Split('.', StringSplitOptions.RemoveEmptyEntries);
        return labels.Length >= 3;
    }

    /// <summary>
    /// Stable comparison key for a URL: lowercased host (without leading www.), path without trailing slash, and query.
    /// </summary>
    public static string CanonicalUrlKey(Uri uri)
    {
        var host = CanonicalHost(uri.Host);
        var path = uri.AbsolutePath;
        while (path.Length > 1 && path.EndsWith('/'))
            path = path[..^1];
        if (path == "/")
            path = string.Empty;
        var query = string.IsNullOrEmpty(uri.Query) ? string.Empty : uri.Query;
        return $"{host}{path}{query}";
    }

    public static string? CanonicalUrlKey(string? raw) =>
        TryNormalizeHttpUrl(raw ?? string.Empty, out var uri) && uri is not null ? CanonicalUrlKey(uri) : null;

    /// <summary>
    /// True when a subdomain label looks like an encoded payload rather than a normal host name.
    /// </summary>
    public static bool HostLooksLikeEncodedData(string? host)
    {
        var labels = CanonicalHost(host ?? string.Empty).Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 3) return false;
        for (int i = 0; i < labels.Length - 2; i++)
        {
            var label = labels[i];
            if (label.Length >= 24) return true;
            if (label.Length < 12) continue;
            int digits = 0;
            int letters = 0;
            bool allHex = true;
            foreach (char c in label)
            {
                if (char.IsAsciiDigit(c)) digits++;
                else if (char.IsAsciiLetter(c)) letters++;
                if (!char.IsAsciiHexDigit(c)) allHex = false;
            }
            if (allHex && digits >= 2) return true;
            if (digits >= 4 && letters >= 4) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a risk must be shown to the user. Turning off the global confirmation toggle skips
    /// ordinary risks, but NEVER disables prompt-injection guards or <c>ConfirmSends</c> protection.
    /// </summary>
    public static bool ShouldAsk(SafetyRisk risk, bool confirmationsEnabled) =>
        !risk.HardBlocked && (confirmationsEnabled || risk.IgnoresGlobalToggle);

    private static string NormalizeKeyToken(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "lwin" or "rwin" => "win",
        "lctrl" or "rctrl" or "lcontrol" or "rcontrol" => "ctrl",
        "lalt" or "ralt" => "alt",
        "lshift" or "rshift" => "shift",
        var other => other
    };

    private static bool IsWinModifier(string k) => k is "cmd" or "command" or "meta" or "win" or "windows" or "super" or "⌘";
    private static bool IsCtrlModifier(string k) => k is "ctrl" or "control" or "⌃";
    private static bool IsAltModifier(string k) => k is "alt" or "opt" or "option" or "⌥";
    private static bool IsShiftModifier(string k) => k is "shift" or "⇧";

    private static string StripAsciiWhitespaceAndControlLower(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c <= 0x20 || c == 0x7F) continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static bool HostMatchesAllowed(string host, IReadOnlySet<string> allowedWebHosts)
    {
        var canonical = CanonicalHost(host);
        if (canonical.Length == 0) return false;
        foreach (var allowed in allowedWebHosts)
        {
            var ac = CanonicalHost(allowed);
            if (ac.Length == 0) continue;
            if (canonical == ac || canonical.EndsWith("." + ac, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string CanonicalHost(string raw)
    {
        var low = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return low.StartsWith("www.", StringComparison.Ordinal) ? low[4..] : low;
    }

    private static bool LooksLikeEncodedExfil(string text)
    {
        if (text.Length < 48) return false;
        foreach (var part in text.Split(['&', '=', '#'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length < 48) continue;
            if (!part.Contains('+') && !part.Contains("%20", StringComparison.OrdinalIgnoreCase) && !part.Contains(' '))
                return true;
        }
        return false;
    }

    public static bool ContainsWholePhrase(string phrase, string text)
    {
        if (phrase.Length == 0 || text.Length == 0) return false;
        int idx = 0;
        while ((idx = text.IndexOf(phrase, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || (!char.IsLetterOrDigit(text[idx - 1]));
            int end = idx + phrase.Length;
            bool rightOk = end >= text.Length || (!char.IsLetterOrDigit(text[end]));
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    private static string StripFormatChars(string raw)
    {
        bool any = false;
        for (int i = 0; i < raw.Length; i++)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw[i]) == UnicodeCategory.Format)
            {
                any = true;
                break;
            }
        }
        if (!any) return raw;
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string CollapseSpaces(string stripped)
    {
        var sb = new StringBuilder(stripped.Length);
        bool inWs = true;
        foreach (char c in stripped)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!inWs)
                {
                    sb.Append(' ');
                    inWs = true;
                }
            }
            else
            {
                sb.Append(c);
                inWs = false;
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    private static string StripObfuscationKeepSlashes(string raw) =>
        StripFormatChars(raw)
            .Replace("¬\n", " ", StringComparison.Ordinal)
            .Replace("¬\r", " ", StringComparison.Ordinal)
            .Replace("^\r\n", "", StringComparison.Ordinal)
            .Replace("^\n", "", StringComparison.Ordinal)
            .Replace("\"", "", StringComparison.Ordinal)
            .Replace("'", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal)
            .Replace("^", "", StringComparison.Ordinal);

    public static string NormalizeForInspection(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var stripped = StripObfuscationKeepSlashes(raw)
            .Replace("\\", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        return CollapseSpaces(stripped);
    }

    public static string NormalizePreservingPathBoundaries(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var stripped = StripObfuscationKeepSlashes(raw)
            .Replace("\\", " ", StringComparison.Ordinal)
            .Replace("/", " ", StringComparison.Ordinal)
            .ToLowerInvariant();
        return CollapseSpaces(stripped);
    }

    private static bool HasUncOrDoubleSlash(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        var cleaned = StripObfuscationKeepSlashes(raw);
        return cleaned.Contains("\\\\", StringComparison.Ordinal) ||
               cleaned.Contains("//", StringComparison.Ordinal);
    }

    private static (bool Detected, bool HardBlocked) InspectEncodedCommand(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return (false, false);
        var cleaned = StripObfuscationKeepSlashes(raw);
        var tokens = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool detected = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            string flagPart = tok;
            string? inlinePayload = null;
            int colonIdx = tok.IndexOf(':');
            if (colonIdx > 0)
            {
                flagPart = tok[..colonIdx];
                inlinePayload = tok[(colonIdx + 1)..];
            }

            var flagLow = flagPart.ToLowerInvariant();
            if (flagLow.StartsWith('/'))
                flagLow = "-" + flagLow[1..];
            bool isEncFlag = flagLow is "-enc" or "-ec" or "-encodedcommand" ||
                             (flagLow.Length >= 4 && flagLow.StartsWith("-enc", StringComparison.Ordinal) &&
                              "-encodedcommand".StartsWith(flagLow, StringComparison.Ordinal));
            if (!isEncFlag) continue;

            detected = true;
            var candidate = !string.IsNullOrEmpty(inlinePayload)
                ? inlinePayload
                : (i + 1 < tokens.Length ? tokens[i + 1] : null);
            if (!string.IsNullOrEmpty(candidate) && TryDecodeBase64Utf16Le(candidate, out var decoded))
            {
                var dNorm = NormalizeForInspection(decoded);
                var dPath = NormalizePreservingPathBoundaries(decoded);
                var dLow = decoded.ToLowerInvariant();
                if (MatchesHardBlockedCredential(dNorm, dPath, dLow))
                    return (true, true);
            }
        }
        return (detected, false);
    }

    private static bool TryDecodeBase64Utf16Le(string token, out string decoded)
    {
        decoded = string.Empty;
        var trimmed = token.Trim();
        if (trimmed.Length < 4 || trimmed.Length > 65536) return false;
        int mod = trimmed.Length % 4;
        if (mod == 1) return false;
        string padded = mod == 0 ? trimmed : trimmed + new string('=', 4 - mod);
        try
        {
            byte[] bytes = Convert.FromBase64String(padded);
            if (bytes.Length < 2 || (bytes.Length & 1) != 0) return false;
            decoded = Encoding.Unicode.GetString(bytes);
            return decoded.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool MatchesDangerousFindCommand(string text)
    {
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return false;
        for (int i = 0; i < tokens.Length - 1; i++)
        {
            var tok = tokens[i];
            if (tok == "find" || tok.EndsWith("/find", StringComparison.Ordinal))
            {
                var next = tokens[i + 1];
                if (next.StartsWith('/') || next.StartsWith('.') || next.StartsWith('~') || next.StartsWith('-'))
                    return true;
                for (int j = i + 1; j < tokens.Length; j++)
                {
                    if (tokens[j] is "-exec" or "-execdir" or "-delete") return true;
                }
            }
        }
        return false;
    }

    private static bool MatchesHardBlockedCredential(string norm, string pathSepNorm, string rawLow)
    {
        var rawSlashLow = rawLow.Replace('\\', '/');
        return HardBlockedCredentialPatterns.Any(p =>
            norm.Contains(p, StringComparison.Ordinal) ||
            pathSepNorm.Contains(p, StringComparison.Ordinal) ||
            rawLow.Contains(p, StringComparison.Ordinal) ||
            rawSlashLow.Contains(p, StringComparison.Ordinal));
    }

    private static bool MatchesDangerousShellPattern(string norm, string pathSepNorm, string rawLow)
    {
        if (DangerousShellSubstringPatterns.Any(p =>
                norm.Contains(p, StringComparison.Ordinal) ||
                pathSepNorm.Contains(p, StringComparison.Ordinal) ||
                rawLow.Contains(p, StringComparison.Ordinal)))
            return true;
        if (DangerousShellWordPatterns.Any(w =>
                ContainsWholePhrase(w, norm) ||
                ContainsWholePhrase(w, pathSepNorm) ||
                ContainsWholePhrase(w, rawLow)))
            return true;
        return MatchesDangerousFindCommand(norm) ||
               MatchesDangerousFindCommand(pathSepNorm) ||
               MatchesDangerousFindCommand(rawLow);
    }

    private static SafetyRisk? EvaluateShellLikeText(string cmd, string sourceLabel, bool webTainted, bool requireReadOnlyAllowlist = true)
    {
        var trimmed = (cmd ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        var norm = NormalizeForInspection(trimmed);
        var pathSepNorm = NormalizePreservingPathBoundaries(trimmed);
        var rawLow = trimmed.ToLowerInvariant();

        if (MatchesHardBlockedCredential(norm, pathSepNorm, rawLow))
        {
            return new SafetyRisk("Blocked access to credentials, SSH keys, or Benson security settings", $"Blocked {sourceLabel}: {Truncate(trimmed, 50)}", trimmed, HardBlocked: true);
        }
        var (hasEncodedCmd, encodedHardBlocked) = InspectEncodedCommand(trimmed);
        if (encodedHardBlocked)
        {
            return new SafetyRisk("Blocked encoded command accessing credentials, SSH keys, or Benson security settings", $"Blocked {sourceLabel}: {Truncate(trimmed, 50)}", trimmed, HardBlocked: true);
        }
        if (webTainted)
        {
            return new SafetyRisk("Command requested in web-tainted session (prompt-injection guard)", $"Run {sourceLabel}: {Truncate(trimmed, 60)}", trimmed, AllowSessionRemember: false, IgnoresGlobalToggle: true);
        }
        if (hasEncodedCmd)
        {
            return new SafetyRisk($"Encoded shell command in {sourceLabel} requires confirmation", $"Run {sourceLabel}: {Truncate(trimmed, 60)}", trimmed, AllowSessionRemember: false);
        }
        if (MatchesDangerousShellPattern(norm, pathSepNorm, rawLow) || HasUncOrDoubleSlash(trimmed))
        {
            return new SafetyRisk($"Potentially destructive, privileged, or data-exfiltrating {sourceLabel}", $"Run {sourceLabel}: {Truncate(trimmed, 60)}", trimmed, AllowSessionRemember: false);
        }
        if (trimmed.IndexOfAny(['|', ';', '&', '>', '<', '$', '`', '%', '[', ']', '\n', '\r']) >= 0)
        {
            return new SafetyRisk($"Shell metacharacters in {sourceLabel} require confirmation", $"Run {sourceLabel}: {Truncate(trimmed, 60)}", trimmed, AllowSessionRemember: false);
        }
        if (requireReadOnlyAllowlist)
        {
            bool hasExtraMeta = trimmed.IndexOfAny(['\n', '\r', '*', '?']) >= 0;
            int spaceIdx = norm.IndexOf(' ');
            var firstToken = spaceIdx >= 0 ? norm[..spaceIdx] : norm;
            if (hasExtraMeta || !SilentReadOnlyShellBinaries.Contains(firstToken))
            {
                return new SafetyRisk($"Non-read-only {sourceLabel} command requires confirmation", $"Run {sourceLabel}: {Truncate(trimmed, 60)}", trimmed, AllowSessionRemember: false);
            }
        }
        return null;
    }

    public async Task<bool> RequestVerbalConfirmationAsync(
        SafetyRisk risk,
        bool requireVoiceConfirmation,
        Action<PendingConfirmation?> setPending,
        Action<JarvisPhase> setPhase,
        Action resetSttForConfirmation,
        Action playConfirmCue,
        Action<string> speakPrompt,
        Action stopTts,
        Action<string> log,
        TimeSpan? timeout = null)
    {
        if (risk.HardBlocked) return false;
        if (!ShouldAsk(risk, requireVoiceConfirmation)) return true;
        if (IsAllowedForSession(risk))
        {
            log($"SafetyGate: auto-allowed for session ({risk.Summary})");
            return true;
        }

        resetSttForConfirmation();
        var pending = new PendingConfirmation(
            risk.Summary,
            risk.Reason,
            risk.Preview,
            risk.TargetRect,
            IsSessionAllowable(risk),
            AutoProceedSeconds: null);
        // Never auto-confirm on a timer. Production calls (timeout == null) wait until the user explicitly confirms or cancels.
        TaskCompletionSource<bool> tcs;
        CancellationTokenSource timeoutCts;
        TaskCompletionSource<bool>? replacedTcs;
        CancellationTokenSource? replacedCts;
        lock (_lock)
        {
            replacedCts = _timeoutCts;
            replacedTcs = _confirmationTcs;
            _pendingRisk = risk;
            _activeSetPending = setPending;
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _confirmationTcs = tcs;
            timeoutCts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : new CancellationTokenSource();
            _timeoutCts = timeoutCts;
        }
        try { replacedCts?.Cancel(); } catch (ObjectDisposedException) { }
        replacedTcs?.TrySetResult(false);

        setPhase(JarvisPhase.Confirming);
        setPending(pending);
        playConfirmCue();
        speakPrompt($"Please confirm: {risk.Summary}");

        bool approved;
        using (timeoutCts.Token.Register(() => ResolveIfCurrent(tcs, approved: false, allowSession: false, setPending, stopTts)))
        {
            approved = await tcs.Task.ConfigureAwait(false);
        }

        bool shouldClearPending = false;
        lock (_lock)
        {
            if (ReferenceEquals(_confirmationTcs, tcs))
            {
                _confirmationTcs = null;
                _pendingRisk = null;
                _activeSetPending = null;
                shouldClearPending = true;
            }
            if (ReferenceEquals(_timeoutCts, timeoutCts)) _timeoutCts = null;
        }
        if (shouldClearPending) setPending(null);
        timeoutCts.Dispose();
        return approved;
    }

    private void ResolveIfCurrent(
        TaskCompletionSource<bool> expectedTcs,
        bool approved,
        bool allowSession,
        Action<PendingConfirmation?>? setPending = null,
        Action? stopTts = null)
    {
        CancellationTokenSource? oldCts;
        Action<PendingConfirmation?>? clearPending;
        lock (_lock)
        {
            if (!ReferenceEquals(_confirmationTcs, expectedTcs))
                return;
            oldCts = _timeoutCts;
            _timeoutCts = null;
            if (approved && allowSession && _pendingRisk is not null)
                AllowForSession(_pendingRisk);
            _pendingRisk = null;
            clearPending = setPending ?? _activeSetPending;
            _activeSetPending = null;
            _confirmationTcs = null;
        }
        try { oldCts?.Cancel(); } catch (ObjectDisposedException) { }
        stopTts?.Invoke();
        clearPending?.Invoke(null);
        expectedTcs.TrySetResult(approved);
    }

    public void ResolveConfirmation(bool approved, bool allowSession, Action<PendingConfirmation?>? setPending = null, Action? stopTts = null)
    {
        TaskCompletionSource<bool>? tcs;
        CancellationTokenSource? oldCts;
        Action<PendingConfirmation?>? clearPending;
        lock (_lock)
        {
            tcs = _confirmationTcs;
            if (tcs is null)
                return;
            oldCts = _timeoutCts;
            _timeoutCts = null;
            if (approved && allowSession && _pendingRisk is not null)
                AllowForSession(_pendingRisk);
            _pendingRisk = null;
            clearPending = setPending ?? _activeSetPending;
            _activeSetPending = null;
            _confirmationTcs = null;
        }
        try { oldCts?.Cancel(); } catch (ObjectDisposedException) { }
        stopTts?.Invoke();
        clearPending?.Invoke(null);
        tcs.TrySetResult(approved);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
