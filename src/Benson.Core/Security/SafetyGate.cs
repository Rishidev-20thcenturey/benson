using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Benson.Core.Models;
using Benson.Core.Networking;

namespace Benson.Core.Security;

/// <summary>
/// Comprehensive OS-layer security gate (enforced in code — cannot be bypassed by LLM prompt injection):
/// - Hard-blocks credential theft (Credential Manager, DPAPI, SSH/AWS keys, browser Login Data, Benson settings tampering),
///   self-interaction, Windows security/UAC dialogs, Privacy Shield excluded apps, unsafe URL schemes, and secret-bearing URLs/queries
/// - Strict read-only allowlist for silent shell commands when untainted; confirms everything else
/// - Normalizes quote/backslash/caret/backtick continuation obfuscation before matching
/// - Enforces persistent session web-taint gating across shell, scripts, CDP, terminal typing, clipboard, Start/Run, and novel fetch_url hosts
/// </summary>
public sealed class SafetyGate
{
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
        "microsoft\\vault",
        "microsoft\\protect",
        // Cross-platform / macOS parity patterns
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
        "_netrc",
        ".azure",
        ".config/gcloud",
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
        "firefox", "mozilla firefox", "safari", "arc", "orion", "vivaldi", "opera", "opera gx", "zen", "floorp", "waterfox"
    };

    private static readonly HashSet<string> UiOps = new(StringComparer.Ordinal)
    {
        "click", "ocr_click", "hover", "double_click", "right_click", "drag", "scroll",
        "ax_press", "ax_set_value", "ax_menu",
        "type_text", "replace_selection", "hotkey", "key"
    };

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
        bool privacyShieldEnabled = true)
    {
        excludedAppNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        allowedWebHosts ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var effectiveApp = string.IsNullOrEmpty(targetAppName) ? frontmostApp : targetAppName;
        var effectiveProc = string.IsNullOrEmpty(targetProcessOrBundle) ? frontmostProcessOrBundle : targetProcessOrBundle;
        var effectiveAppNorm = PrivacyAppPolicy.NormalizeProcessName(effectiveApp);
        var effectiveProcNorm = PrivacyAppPolicy.NormalizeProcessName(effectiveProc);
        int effectivePid = targetPid > 0 ? targetPid : frontmostPid;
        var effectiveDisplayApp = string.IsNullOrEmpty(effectiveApp) ? effectiveProc : effectiveApp;
        bool isTerminal = TerminalAndScriptingApps.Contains(effectiveAppNorm) || TerminalAndScriptingApps.Contains(effectiveProcNorm);
        bool isBrowser = BrowserApps.Contains(effectiveAppNorm) || BrowserApps.Contains(effectiveProcNorm);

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
                        FullPayload: raw);
                }
                break;
            }

            case "watch_screen":
            {
                if (!string.IsNullOrWhiteSpace(action.ThenCommand) || webTainted)
                {
                    var preview = !string.IsNullOrWhiteSpace(action.ThenCommand)
                        ? action.ThenCommand!
                        : (action.Condition ?? string.Empty);
                    return new SafetyRisk(
                        webTainted ? "Screen watcher requested in web-tainted session" : "Screen watcher includes a follow-up command",
                        "Watch screen",
                        Truncate(preview, 120),
                        AllowSessionRemember: !webTainted && string.IsNullOrWhiteSpace(action.ThenCommand),
                        FullPayload: preview);
                }
                break;
            }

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
                    return new SafetyRisk("Opening terminal/scripting app after web content", $"Open {target}", target, AllowSessionRemember: false);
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
                    return new SafetyRisk("Staging shell/sensitive payload to clipboard after web content", "Copy text to clipboard", Truncate(txt, 80), AllowSessionRemember: false, FullPayload: txt);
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
                    return new SafetyRisk("Replacing selected text after viewing web content requires confirmation", "Replace selected text", Truncate(txt, 80), AllowSessionRemember: false, FullPayload: txt);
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
                        AllowSessionRemember: false);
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
                    return new SafetyRisk("Closing application after web content requires confirmation", $"Press {preview}", preview, AllowSessionRemember: false);
                }
                if (webTainted && hasCtrl && hasShift && hasDelete)
                {
                    return new SafetyRisk("Clear data / delete shortcut after web content requires confirmation", $"Press {preview}", preview, AllowSessionRemember: false);
                }
                if (webTainted && (
                        (hasCmd && !hasCtrl && !hasAlt && !hasShift && !hasNonModifier) ||
                        (hasCmd && keyList.Any(k => k is "space" or "r" or "x" or "s" or "i" or "l")) ||
                        (hasCtrl && keyList.Any(k => k is "esc" or "escape")) ||
                        (hasAlt && keyList.Contains("space"))))
                {
                    return new SafetyRisk("Launching system Run/Search shortcut after web content", $"Press {preview}", preview, AllowSessionRemember: false);
                }
                if (isTerminal && webTainted)
                {
                    if (((hasCtrl || hasCmd) && keyList.Contains("v")) ||
                        (hasShift && keyList.Any(k => k is "insert" or "ins")) ||
                        (hasCtrl && keyList.Any(k => k is "m" or "j")) ||
                        keyList.Any(k => k is "return" or "enter"))
                    {
                        return new SafetyRisk($"Pasting or executing inside {effectiveDisplayApp} after web content", $"Press {preview} in {effectiveDisplayApp}", preview, AllowSessionRemember: false);
                    }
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
                    bool looksExfil = LooksLikeEncodedExfil(query) || LooksLikeEncodedExfil(fragment);
                    bool suspiciousLen = isKnownHost
                        ? (query.Length > 240 || uri.AbsolutePath.Length > 280)
                        : (query.Length > 64 || uri.AbsolutePath.Length > 180 || fragment.Length > 64);
                    if (looksExfil || suspiciousLen)
                    {
                        return new SafetyRisk("Possible URL data exfiltration after web content", $"Open URL on {uri.Host}", Truncate(uri.AbsoluteUri, 100), AllowSessionRemember: false, FullPayload: uri.AbsoluteUri);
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
                        return new SafetyRisk($"Background fetch to unrequested domain ({hostLow}) after web content", $"Fetch {hostLow}", Truncate(uri.AbsoluteUri, 100), AllowSessionRemember: false, FullPayload: uri.AbsoluteUri);
                    }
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
            case "click":
            case "double_click":
            {
                string?[] rawCandidates = [targetElementTitle, action.Label, action.Target];
                foreach (var c in rawCandidates)
                {
                    var trimmed = (c ?? string.Empty).Trim();
                    if (trimmed.Length == 0) continue;
                    var low = trimmed.ToLowerInvariant();
                    bool matchedUnambiguous = UnambiguousDangerousUIPhrases.Any(p => ContainsWholePhrase(p, low));
                    bool matchedShort = trimmed.Length <= 36 && ShortButtonDangerousWords.Any(w => ContainsWholePhrase(w, low));
                    if (matchedUnambiguous || matchedShort)
                    {
                        return new SafetyRisk("Irreversible, privileged, or outbound UI action", $"Click \"{Truncate(trimmed, 40)}\"", trimmed, AllowSessionRemember: !webTainted);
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
                    var low = trimmed.ToLowerInvariant();
                    bool matchedUnambiguous = UnambiguousDangerousUIPhrases.Any(p => ContainsWholePhrase(p, low));
                    bool matchedShort = trimmed.Length <= 48 && ShortButtonDangerousWords.Any(w => ContainsWholePhrase(w, low));
                    if (matchedUnambiguous || matchedShort)
                    {
                        return new SafetyRisk("Potentially destructive or outbound menu item", $"Menu \"{Truncate(trimmed, 40)}\"", trimmed, AllowSessionRemember: !webTainted);
                    }
                    if (webTainted && WebTaintDestructiveMenuWords.Any(w => ContainsWholePhrase(w, low)))
                    {
                        return new SafetyRisk("Destructive or outbound menu command requested in web-tainted session", $"Menu \"{Truncate(trimmed, 40)}\"", trimmed, AllowSessionRemember: false);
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
                        FullPayload: raw);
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

    private static bool ContainsSecretRawOrDecoded(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        if (PrivacyRedactor.ContainsSecret(raw)) return true;
        try
        {
            var decoded = Uri.UnescapeDataString(raw);
            if (!string.Equals(decoded, raw, StringComparison.Ordinal) && PrivacyRedactor.ContainsSecret(decoded))
                return true;
        }
        catch (UriFormatException)
        {
            // Ignore malformed escape sequences.
        }
        return false;
    }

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

    private static bool MatchesHardBlockedCredential(string norm, string pathSepNorm, string rawLow) =>
        HardBlockedCredentialPatterns.Any(p =>
            norm.Contains(p, StringComparison.Ordinal) ||
            pathSepNorm.Contains(p, StringComparison.Ordinal) ||
            rawLow.Contains(p, StringComparison.Ordinal));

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
            return new SafetyRisk("Command requested in web-tainted session (prompt-injection guard)", $"Run {sourceLabel}: {Truncate(trimmed, 60)}", trimmed, AllowSessionRemember: false);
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
        if (!requireVoiceConfirmation) return true;
        if (IsAllowedForSession(risk))
        {
            log($"SafetyGate: auto-allowed for session ({risk.Summary})");
            return true;
        }

        resetSttForConfirmation();
        var pending = new PendingConfirmation(risk.Summary, risk.Reason, risk.Preview, risk.TargetRect, IsSessionAllowable(risk));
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
            timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
            _timeoutCts = timeoutCts;
        }
        try { replacedCts?.Cancel(); } catch (ObjectDisposedException) { }
        replacedTcs?.TrySetResult(false);

        setPhase(JarvisPhase.Confirming);
        setPending(pending);
        playConfirmCue();
        speakPrompt($"Please confirm: {risk.Summary}");

        bool approved;
        using (timeoutCts.Token.Register(() => ResolveIfCurrent(tcs, false, false, setPending, stopTts)))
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
