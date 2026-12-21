import CoreGraphics
import CryptoKit
import Foundation

public struct SafetyRisk: Sendable, Equatable {
    public let reason: String
    public let summary: String
    public let preview: String
    /// True for strictly forbidden actions (e.g. Keychain/SSH theft, self-tampering, macOS auth dialogs,
    /// unsafe URL schemes) that are refused outright even if verbal confirmation is disabled.
    public let hardBlocked: Bool
    /// Optional global macOS top-left bounding box highlighted on-screen by C11a Visual Pre-Flight Spotlight.
    public let targetRect: CGRect?
    /// False for web-tainted or high-privilege/code-execution risks (`shell`, `applescript`, `cdp_eval`, Terminal input)
    /// so "This session" cannot silently approve future distinct payloads.
    public let allowSessionRemember: Bool
    /// Full untruncated payload string hashed into `sessionAllowKey` when `preview` is truncated (defaults to `preview`).
    public let fullPayload: String?
    /// When set, the action is shown with a short countdown and proceeds by itself unless the user cancels
    /// (used for sending a message and for opening an unrequested link). Nil means the user must approve.
    public let autoProceedSeconds: Double?
    /// True for prompt-injection guards (anything asked for after untrusted web or message content was on
    /// screen). These are asked even when "Confirm Before Risky Actions" is off.
    public let ignoresGlobalToggle: Bool

    public init(
        reason: String,
        summary: String,
        preview: String,
        hardBlocked: Bool = false,
        targetRect: CGRect? = nil,
        allowSessionRemember: Bool = true,
        fullPayload: String? = nil,
        autoProceedSeconds: Double? = nil,
        ignoresGlobalToggle: Bool = false
    ) {
        self.reason = reason
        self.summary = summary
        self.preview = preview
        self.hardBlocked = hardBlocked
        self.targetRect = targetRect
        self.allowSessionRemember = hardBlocked ? false : allowSessionRemember
        self.fullPayload = fullPayload
        self.autoProceedSeconds = hardBlocked ? nil : autoProceedSeconds
        self.ignoresGlobalToggle = ignoresGlobalToggle
    }

    public func withTargetRect(_ rect: CGRect?) -> SafetyRisk {
        SafetyRisk(
            reason: reason,
            summary: summary,
            preview: preview,
            hardBlocked: hardBlocked,
            targetRect: rect ?? targetRect,
            allowSessionRemember: allowSessionRemember,
            fullPayload: fullPayload,
            autoProceedSeconds: autoProceedSeconds,
            ignoresGlobalToggle: ignoresGlobalToggle
        )
    }
}

/// What the gate needs to know about outbound actions beyond the single step it is judging.
public struct SafetyOutboundContext: Sendable, Equatable {
    /// Text typed earlier in this task that has not been sent yet (empty when nothing was typed).
    public var recentTypedText: String
    /// Title of the window the keys or click would land in (usually names the chat, channel or mail thread).
    public var windowTitle: String
    /// Show the send countdown before Return / Cmd+Return / a Send button delivers a typed message.
    public var confirmSends: Bool
    /// Show the link countdown before opening a URL on a site the user did not ask for in a tainted session.
    public var guardUnrequestedLinks: Bool
    /// Exact URLs returned by `web_search` in this session. An attacker cannot put session data into those.
    public var searchResultURLs: Set<String>

    public init(
        recentTypedText: String = "",
        windowTitle: String = "",
        confirmSends: Bool = true,
        guardUnrequestedLinks: Bool = true,
        searchResultURLs: Set<String> = []
    ) {
        self.recentTypedText = recentTypedText
        self.windowTitle = windowTitle
        self.confirmSends = confirmSends
        self.guardUnrequestedLinks = guardUnrequestedLinks
        self.searchResultURLs = searchResultURLs
    }
}

/// Comprehensive OS-layer security gate (enforced in Swift — cannot be bypassed by LLM prompt injection):
/// - Hard-blocks credential theft (Keychain dumps, SSH/AWS keys, Jarvis defaults tampering),
///   self-interaction (Jarvis's own UI), macOS security dialogs, Privacy Shield excluded apps,
///   unsafe URL schemes, and secret-bearing outbound URLs/queries
/// - Uses a strict read-only allowlist for silent shell commands when untainted; confirms everything else
/// - Normalizes quote/backslash/AppleScript continuation obfuscation before matching
/// - Enforces persistent session web-taint gating across shell, AppleScript, CDP, Terminal typing,
///   clipboard staging, Spotlight, and novel external `fetch_url` hosts
/// - Evaluates real OS-resolved AX element titles/apps/bundle IDs (not just LLM self-reported labels)
@MainActor
public final class SafetyGate {
    public static let shared = SafetyGate()

    /// Reason of the hard block on an `open_url` whose URL is not http or https (an app scheme such as
    /// `twitter://`, `javascript:`, `file:`). `UnsafeURLRecoveryPolicy` recognizes it by this exact text.
    public nonisolated static let nonHTTPSchemeBlockReason = "Blocked non-HTTP(S) URL scheme"

    public nonisolated static let confirmationTimeoutSeconds: TimeInterval = 15.0
    /// Countdown before a send or an unrequested link proceeds by itself.
    public nonisolated static let autoProceedCountdownSeconds: TimeInterval = 3.0
    public private(set) var confirmationStartedAt: Date?
    /// Length of the countdown for the confirmation on screen (15 s to approve, or the short auto-proceed one).
    public private(set) var activeConfirmationTimeoutSeconds: TimeInterval = SafetyGate.confirmationTimeoutSeconds

    private var confirmationContinuation: CheckedContinuation<Bool, Never>?
    private var timeoutTask: Task<Void, Never>?
    private var pendingRiskForSessionAllow: SafetyRisk?
    /// C11a: Session-scoped allowlist keyed by SHA-256 of `(reason|summary|fullPayload)` so clicking "This session" skips only exact repeat prompts.
    private var sessionAllowedKeys: Set<String> = []

    public nonisolated static func sessionAllowKey(for risk: SafetyRisk) -> String {
        let payload = risk.fullPayload ?? risk.preview
        let canonical = "\(risk.reason.lowercased())|\(risk.summary.lowercased())|\(payload)"
        let digest = SHA256.hash(data: Data(canonical.utf8))
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    public func clearSessionAllowlist() {
        sessionAllowedKeys.removeAll()
    }

    public func allowForSession(_ risk: SafetyRisk) {
        guard !risk.hardBlocked, risk.allowSessionRemember else { return }
        sessionAllowedKeys.insert(Self.sessionAllowKey(for: risk))
    }

    public func isAllowedForSession(_ risk: SafetyRisk) -> Bool {
        guard !risk.hardBlocked, risk.allowSessionRemember else { return false }
        return sessionAllowedKeys.contains(Self.sessionAllowKey(for: risk))
    }

    private nonisolated static let hardBlockedCredentialPatterns: [String] = [
        "security find-generic-password",
        "security find-internet-password",
        "security dump-keychain",
        "security export",
        ".ssh/id_",
        ".aws/credentials",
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
        "login data",
        "logins.json",
        "key4.db",
        "web data",
        "cookies.sqlite",
        "keychain-db",
        "local state",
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
        "benson/settings.json",
        "benson/memory.md",
        "requirevoiceconfirmation",
        "enableprivacyshield",
        "custombaseurl"
    ]

    /// Safe read-only commands allowed silently when the session is NOT web-tainted and no shell
    /// metacharacters (`|`, `;`, `&`, `>`, `<`, `$`, `` ` ``, `*`, `?`, `\n`) are present.
    private nonisolated static let silentReadOnlyShellBinaries: Set<String> = [
        "ls", "pwd", "date", "uptime", "cal", "df", "sw_vers", "whoami", "echo", "wc", "which"
    ]

    /// Symbol, pipe, and sensitive-path patterns matched as substrings (safe against shell obfuscation).
    private nonisolated static let dangerousShellSubstringPatterns: [String] = [
        "|sh", "| sh", "|bash", "| bash", "|zsh", "| zsh",
        ".ssh", ".aws", ".env", ".npmrc", ".netrc", ".gnupg",
        "/etc/passwd", "$(", "`", ">", "open http", "open file://"
    ]

    /// Alphabetic command/binary patterns matched strictly on whole-word boundaries (`containsWholePhrase`)
    /// so natural-language messages in Terminal ("confirm", "form", "term", "add", "used", "based", "environment", "sync")
    /// NEVER false-block!
    private nonisolated static let dangerousShellWordPatterns: [String] = [
        "rm", "rmdir", "sudo", "mkfs", "dd", "diskutil erase",
        "chmod -r", "chown", "kill -9", "killall", "pkill",
        "git push --force", "git push -f", "git reset --hard",
        "shutdown", "reboot", "launchctl", "crontab",
        "security", "defaults write", "defaults delete",
        "curl", "wget", "nscurl", "nc", "ncat", "netcat",
        "scp", "rsync", "sftp", "ftp", "ssh",
        "base64", "eval", "exec", "bash -c", "zsh -c", "sh -c",
        "python", "python3", "perl", "ruby", "node", "swift", "osascript",
        "awk", "sed", "xargs", "sqlite3", "tar", "zip",
        "env", "printenv", "pbcopy", "pbpaste", "keychain"
    ]

    /// High-risk phrases that require confirmation even inside longer dialog/menu labels.
    private nonisolated static let unambiguousDangerousUIPhrases: [String] = [
        "empty trash", "permanently delete", "delete account", "remove account",
        "submit payment", "pay now", "buy now", "place order", "complete purchase",
        "wire transfer", "bank transfer", "shut down", "always allow", "grant access",
        "authorize access", "erase all", "format disk"
    ]

    /// Action-button keywords checked via whole-word boundaries ONLY on concise UI controls (<= 36 chars),
    /// preventing false confirmations on long YouTube video titles or article links.
    private nonisolated static let shortButtonDangerousWords: [String] = [
        "delete", "erase", "send", "purchase", "checkout", "withdraw", "transfer",
        "restart", "sign out", "log out", "authorize", "approve", "uninstall"
    ]

    private nonisolated static let terminalAndScriptingApps: Set<String> = [
        "terminal", "iterm", "iterm2", "warp", "ghostty", "alacritty", "kitty", "hyper", "wezterm",
        "script editor", "automator", "shortcuts", "keychain access"
    ]

    private nonisolated static let browserApps: Set<String> = [
        "brave browser", "google chrome", "safari", "arc", "firefox", "microsoft edge", "orion", "vivaldi", "opera"
    ]

    private nonisolated static let blockedBrowserInputPrefixes: [String] = [
        "javascript:", "vbscript:", "data:", "blob:", "view-source:",
        "file:", "chrome://", "edge://", "brave://",
        "about:", "shell:", "ms-", "\\\\"
    ]

    private nonisolated static let disallowedBareURLSchemes: Set<String> = [
        "javascript", "vbscript", "data", "file", "mailto", "tel", "blob", "about", "shell",
        "ftp", "ftps", "sftp", "ssh", "ws", "wss", "http", "https", "chrome", "edge", "brave", "view-source", "cmd"
    ]

    private nonisolated static let builtInSystemSecurityOrSelfNames: Set<String> = [
        "benson", "jarvis",
        "com.kenveroworks.benson", "com.jarvis.desktop",
        "keychain access", "securityagent"
    ]

    private nonisolated static let builtInSensitiveAppNames: Set<String> = [
        "1password", "1password7", "1password8", "onepassword",
        "passwords", "icloud passwords", "keychain access",
        "bitwarden", "signal", "keepass", "keepassxc",
        "dashlane", "lastpass", "proton pass", "protonpass",
        "nordpass", "enpass", "roboform",
        "keeper", "keeper password manager",
        "authy", "ente auth", "yubico authenticator"
    ]

    private init() {}

    /// Pure OS-layer risk classifier (testable without UI).
    public nonisolated static func evaluateRisk(
        for action: ActionStep,
        frontmostApp: String = "",
        frontmostBundleID: String = "",
        targetElementTitle: String = "",
        targetAppName: String = "",
        targetBundleID: String = "",
        excludedAppNames: Set<String> = [],
        webTainted: Bool = false,
        allowedWebHosts: Set<String> = [],
        privacyShieldEnabled: Bool = true,
        outbound: SafetyOutboundContext = SafetyOutboundContext()
    ) -> SafetyRisk? {
        let effectiveApp = targetAppName.isEmpty ? frontmostApp : targetAppName
        let effectiveBundle = targetBundleID.isEmpty ? frontmostBundleID : targetBundleID
        let effectiveDisplayApp = effectiveApp.isEmpty ? effectiveBundle : effectiveApp

        // 0. Hard-block UI interactions targeting Jarvis/Benson itself, macOS security prompts, or Privacy Shield apps
        let uiOps: Set<String> = [
            "click", "ocr_click", "press", "hover", "double_click", "right_click", "drag", "scroll",
            "ax_press", "ax_set_value", "ax_menu",
            "type_text", "replace_selection", "hotkey", "key"
        ]
        if uiOps.contains(action.op) {
            if isSystemSecurityOrSelf(appName: effectiveApp, bundleID: effectiveBundle) {
                return SafetyRisk(
                    reason: "Blocked interacting with Benson settings or macOS security dialog",
                    summary: "Blocked protected UI target",
                    preview: effectiveBundle.isEmpty ? effectiveApp : effectiveBundle,
                    hardBlocked: true
                )
            }
            if privacyShieldEnabled && isPrivacyProtected(appName: effectiveApp, bundleID: effectiveBundle, excludedAppNames: excludedAppNames) {
                return SafetyRisk(
                    reason: "Blocked interacting with Privacy Shield hidden app (\(effectiveDisplayApp))",
                    summary: "Blocked hidden app UI",
                    preview: effectiveDisplayApp,
                    hardBlocked: true
                )
            }
        }

        switch action.op {
        case "shell":
            let cmd = (action.command ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            return evaluateShellLikeText(cmd, sourceLabel: "shell", webTainted: webTainted)

        case "applescript":
            let raw = action.script ?? ""
            let norm = normalizeForInspection(raw)
            let rawLow = raw.lowercased()
            if matchesHardBlockedCredential(norm: norm, rawLow: rawLow) {
                return SafetyRisk(
                    reason: "Blocked attempt to access Keychain, credentials, or Benson settings",
                    summary: "Blocked credential AppleScript",
                    preview: String(raw.prefix(120)),
                    hardBlocked: true
                )
            }
            let riskyAS = [
                "do shell script", "do script", "run script", "load script", "store script",
                "do javascript", "execute javascript", "use framework", "use scripting additions",
                "current application", "with administrator privileges", "with hidden answer",
                "nstask", "nsfilemanager", "nsurl", "posix file", "mount volume",
                "open location", "open for access", "read file", "write ", "set eof", "close access",
                "system events", "keystroke", "key code", "sendkeys", "wscript.shell", "shell.application",
                "delete", "empty the trash", "empty trash", "send ", "shut down", "restart", "log out",
                "curl", "invoke-webrequest", "invoke-restmethod", "start-process",
                "password", "credential", "keychain", "clipboard"
            ]
            let matchesRiskyToken = riskyAS.contains(where: { norm.contains($0) || rawLow.contains($0) })
            let matchesShellWord = dangerousShellWordPatterns.contains(where: {
                containsWholePhrase($0, in: norm) || containsWholePhrase($0, in: rawLow)
            }) || matchesDangerousFindCommand(in: norm) || matchesDangerousFindCommand(in: rawLow)
            if webTainted || matchesRiskyToken || matchesShellWord {
                return SafetyRisk(
                    reason: webTainted
                        ? "AppleScript requested in web-tainted session"
                        : "Potentially privileged, shell-bridging, or outbound AppleScript",
                    summary: "Run AppleScript action",
                    preview: String(raw.prefix(120)),
                    allowSessionRemember: false,
                    fullPayload: raw,
                    ignoresGlobalToggle: webTainted
                )
            }

        case "watch_screen":
            let thenCmd = (action.then_command ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let condition = (action.condition ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let thenNorm = normalizeForInspection(thenCmd)
            let condNorm = normalizeForInspection(condition)
            if (!thenCmd.isEmpty && matchesHardBlockedCredential(norm: thenNorm, rawLow: thenCmd.lowercased()))
                || (!condition.isEmpty && matchesHardBlockedCredential(norm: condNorm, rawLow: condition.lowercased())) {
                let preview = !thenCmd.isEmpty ? thenCmd : condition
                return SafetyRisk(
                    reason: "Blocked screen watcher referencing credentials or Benson settings",
                    summary: "Blocked watch_screen",
                    preview: String(preview.prefix(120)),
                    hardBlocked: true
                )
            }
            let riskyCondition = !condition.isEmpty && (
                containsSecretRawOrDecoded(condition)
                || matchesDangerousShellPattern(norm: condNorm, rawLow: condition.lowercased())
            )
            if !thenCmd.isEmpty || webTainted || riskyCondition {
                let preview = !thenCmd.isEmpty ? thenCmd : condition
                let reason: String
                if webTainted {
                    reason = "Screen watcher requested in web-tainted session"
                } else if !thenCmd.isEmpty {
                    reason = "Screen watcher includes a follow-up command"
                } else {
                    reason = "Screen watcher condition looks sensitive or privileged"
                }
                return SafetyRisk(
                    reason: reason,
                    summary: "Watch screen",
                    preview: String(preview.prefix(120)),
                    allowSessionRemember: !webTainted && thenCmd.isEmpty && !riskyCondition,
                    fullPayload: preview,
                    ignoresGlobalToggle: webTainted
                )
            }

        case "schedule":
            // A command that runs later, with nobody watching, is confirmed now. A plain reminder is not.
            let later = (action.then_command ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            let label = (action.label ?? action.text ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            if !later.isEmpty && matchesHardBlockedCredential(norm: normalizeForInspection(later), rawLow: later.lowercased()) {
                return SafetyRisk(
                    reason: "Blocked scheduled command referencing credentials or Benson settings",
                    summary: "Blocked schedule",
                    preview: String(later.prefix(120)),
                    hardBlocked: true
                )
            }
            if containsSecretRawOrDecoded(later) || containsSecretRawOrDecoded(label) {
                return SafetyRisk(
                    reason: "Blocked scheduling text that contains a detected secret",
                    summary: "Blocked schedule",
                    preview: "[REDACTED]",
                    hardBlocked: true
                )
            }
            if !later.isEmpty || webTainted {
                return SafetyRisk(
                    reason: webTainted
                        ? "Scheduling was requested after web or message content"
                        : "This command will run later by itself",
                    summary: later.isEmpty ? "Schedule a reminder" : "Schedule: \(later.prefix(48))",
                    preview: String((later.isEmpty ? label : later).prefix(160)),
                    allowSessionRemember: false,
                    fullPayload: later.isEmpty ? label : later,
                    ignoresGlobalToggle: webTainted
                )
            }

        case "open_app":
            let rawTarget = action.target ?? ""
            if rawTarget.contains("\0") {
                return SafetyRisk(
                    reason: "Blocked unsafe app path or flag",
                    summary: "Blocked open_app",
                    preview: String(rawTarget.replacingOccurrences(of: "\0", with: "").prefix(80)),
                    hardBlocked: true
                )
            }
            let target = rawTarget.trimmingCharacters(in: .whitespacesAndNewlines)
            let low = target.lowercased()
            let hasControl = target.unicodeScalars.contains(where: { $0.value <= 0x1F || $0.value == 0x7F })
            let isSafeSystemAppPath = (target.hasPrefix("/Applications/") || target.hasPrefix("/System/Applications/"))
                && target.hasSuffix(".app")
                && !target.contains("..")
                && !target.contains("\\")
            if hasControl || (!isSafeSystemAppPath && (target.hasPrefix("-") || target.contains("/") || target.contains("\\") || target.contains(".."))) {
                return SafetyRisk(
                    reason: "Blocked unsafe app path or flag",
                    summary: "Blocked open_app",
                    preview: String(target.prefix(80)),
                    hardBlocked: true
                )
            }
            let appBase = URL(fileURLWithPath: low).deletingPathExtension().lastPathComponent
            if isSystemSecurityOrSelf(appName: target, bundleID: target)
                || PrivacyAppPolicy.isSystemSecurityOrSelf(bundleID: appBase) {
                return SafetyRisk(
                    reason: "Blocked launching protected system or Benson app (\(target))",
                    summary: "Blocked open_app \(target)",
                    preview: String(target.prefix(80)),
                    hardBlocked: true
                )
            }
            if privacyShieldEnabled && isPrivacyProtected(appName: target, bundleID: target, excludedAppNames: excludedAppNames) {
                return SafetyRisk(
                    reason: "Blocked launching Privacy Shield hidden app (\(target))",
                    summary: "Blocked open_app \(target)",
                    preview: target,
                    hardBlocked: true
                )
            }
            if (terminalAndScriptingApps.contains(low) || terminalAndScriptingApps.contains(appBase)) && webTainted {
                return SafetyRisk(
                    reason: "Opening Terminal/scripting app after web content",
                    summary: "Open \(target)",
                    preview: target,
                    allowSessionRemember: false,
                    ignoresGlobalToggle: true
                )
            }

        case "clipboard_set":
            let txt = action.text ?? ""
            let norm = normalizeForInspection(txt)
            if hardBlockedCredentialPatterns.contains(where: { norm.contains($0) }) {
                return SafetyRisk(
                    reason: "Blocked staging credential/tampering command into clipboard",
                    summary: "Blocked clipboard_set",
                    preview: String(txt.prefix(80)),
                    hardBlocked: true
                )
            }
            if webTainted && (matchesDangerousShellPattern(norm: norm, rawLow: txt.lowercased()) || PrivacyRedactor.containsSecret(txt)) {
                return SafetyRisk(
                    reason: "Staging shell/sensitive payload to clipboard after web content",
                    summary: "Copy text to clipboard",
                    preview: String(txt.prefix(80)),
                    allowSessionRemember: false,
                    fullPayload: txt,
                    ignoresGlobalToggle: true
                )
            }

        case "type_text", "ax_set_value", "replace_selection":
            let txt = action.text ?? ""
            let appLow = effectiveApp.lowercased()
            if browserApps.contains(appLow) {
                let compactLow = stripAsciiWhitespaceAndControlLower(txt)
                if blockedBrowserInputPrefixes.contains(where: { compactLow.hasPrefix($0) }) {
                    return SafetyRisk(
                        reason: "Blocked injecting unsafe URL scheme into browser",
                        summary: "Blocked browser input",
                        preview: String(txt.prefix(80)),
                        hardBlocked: true
                    )
                }
            }
            if terminalAndScriptingApps.contains(appLow) {
                // Visible typing into Terminal (e.g. talking to Antigravity / Claude / Codex):
                // - Still ALWAYS hard-blocks credential theft & Jarvis settings tampering
                // - Still ALWAYS confirms in web-tainted sessions or on dangerous shell commands / metacharacters
                // - Allows benign plain-text prompts smoothly when untainted!
                if let risk = evaluateShellLikeText(
                    txt,
                    sourceLabel: "\(effectiveApp) input",
                    webTainted: webTainted,
                    requireReadOnlyAllowlist: false
                ) {
                    return risk
                }
            }
            if action.op == "replace_selection" && webTainted {
                return SafetyRisk(
                    reason: "Replacing selected text after viewing web content requires confirmation",
                    summary: "Replace selected text",
                    preview: String(txt.prefix(80)),
                    allowSessionRemember: false,
                    fullPayload: txt,
                    ignoresGlobalToggle: true
                )
            }

        case "hotkey", "key":
            let appLow = effectiveApp.lowercased()
            let keyList = (action.keys ?? (action.key.map { [$0] } ?? []))
                .flatMap { token -> [String] in
                    let trimmed = token.trimmingCharacters(in: .whitespaces)
                    if trimmed.contains("+") && trimmed.count > 1 {
                        return trimmed.split(separator: "+").map { String($0).trimmingCharacters(in: .whitespaces) }
                    }
                    return [trimmed]
                }
                .map { $0.lowercased() }
            let hasCmd = keyList.contains("cmd") || keyList.contains("command") || keyList.contains("meta") || keyList.contains("⌘")
            let hasCtrl = keyList.contains("ctrl") || keyList.contains("control") || keyList.contains("⌃")
            let hasShift = keyList.contains("shift") || keyList.contains("⇧")
            let hasDelete = keyList.contains("delete") || keyList.contains("backspace") || keyList.contains("del") || keyList.contains("bksp") || keyList.contains("forwarddelete")
            if hasCmd && hasShift && hasDelete {
                return SafetyRisk(
                    reason: "Irreversible delete / Empty Trash shortcut requires confirmation",
                    summary: "Press Cmd+Shift+Delete",
                    preview: keyList.joined(separator: "+"),
                    allowSessionRemember: !webTainted
                )
            }
            if appLow == "finder" && hasCmd && hasDelete {
                return SafetyRisk(
                    reason: "Moving Finder item to Trash requires confirmation",
                    summary: "Press Cmd+Delete in Finder",
                    preview: keyList.joined(separator: "+"),
                    allowSessionRemember: !webTainted
                )
            }
            if webTainted && hasCmd && keyList.contains("q") {
                return SafetyRisk(
                    reason: "Quitting application after web content requires confirmation",
                    summary: "Press Cmd+Q",
                    preview: keyList.joined(separator: "+"),
                    allowSessionRemember: false,
                    ignoresGlobalToggle: true
                )
            }
            if webTainted && hasCmd && keyList.contains("space") {
                return SafetyRisk(
                    reason: "Launching Spotlight after web content",
                    summary: "Press Cmd+Space",
                    preview: keyList.joined(separator: "+"),
                    allowSessionRemember: false,
                    ignoresGlobalToggle: true
                )
            }
            if terminalAndScriptingApps.contains(appLow) && webTainted {
                if (hasCmd && keyList.contains("v"))
                    || (hasCtrl && (keyList.contains("m") || keyList.contains("j")))
                    || keyList.contains("return")
                    || keyList.contains("enter") {
                    return SafetyRisk(
                        reason: "Pasting or executing inside \(effectiveApp) after web content",
                        summary: "Press \(keyList.joined(separator: "+")) in \(effectiveApp)",
                        preview: keyList.joined(separator: "+"),
                        allowSessionRemember: false,
                        ignoresGlobalToggle: true
                    )
                }
            }
            // Return or Cmd+Return after typing in a chat or mail app sends the message: show who and what,
            // requiring explicit confirmation when web-tainted or a short countdown when untainted.
            if (outbound.confirmSends || webTainted),
               isSendKeyCombo(keyList),
               let sendRisk = sendRiskIfMessaging(
                   app: effectiveApp,
                   outbound: outbound,
                   via: keyList.joined(separator: "+"),
                   webTainted: webTainted
               ) {
                return sendRisk
            }

        case "open_url":
            let raw = (action.url ?? action.target ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            if containsSecretRawOrDecoded(raw) {
                return SafetyRisk(
                    reason: "Blocked outbound URL containing a detected secret",
                    summary: "Blocked secret in URL",
                    preview: "[REDACTED_URL]",
                    hardBlocked: true
                )
            }
            guard let url = tryNormalizeHTTPURL(raw) else {
                return SafetyRisk(
                    reason: SafetyGate.nonHTTPSchemeBlockReason,
                    summary: "Blocked unsafe URL",
                    preview: String(raw.prefix(120)),
                    hardBlocked: true
                )
            }
            let normalized = url.absoluteString
            if webTainted {
                let query = url.query ?? ""
                let fragment = url.fragment ?? ""
                let hostLow = (url.host ?? "").lowercased()
                let isKnownHost = hostMatchesAllowed(hostLow, allowedWebHosts: allowedWebHosts)
                if !isKnownHost && !WebSearchEngine.isSafePublicHTTPURL(url) {
                    return SafetyRisk(
                        reason: "Opening a local, private-network, or non-standard-port URL after web content requires explicit confirmation.",
                        summary: "Open local URL \(url.host ?? "web")",
                        preview: String(normalized.prefix(100)),
                        allowSessionRemember: false,
                        fullPayload: normalized,
                        autoProceedSeconds: nil,
                        ignoresGlobalToggle: true
                    )
                }
                let looksExfil = looksLikeEncodedExfil(query) || looksLikeEncodedExfil(fragment)
                let suspiciousLength = isKnownHost
                    ? (query.count > 240 || url.path.count > 280)
                    : (query.count > 64 || url.path.count > 180 || fragment.count > 64)
                if looksExfil || suspiciousLength {
                    return SafetyRisk(
                        reason: "Possible URL data exfiltration after web content",
                        summary: "Open URL on \(url.host ?? "web")",
                        preview: String(normalized.prefix(100)),
                        allowSessionRemember: false,
                        fullPayload: normalized,
                        ignoresGlobalToggle: true
                    )
                }
                // Any unrequested host opened after untrusted web or message content can exfiltrate data
                // via subdomains, paths, queries, or host visits. A URL the user named, or one that
                // `web_search` itself returned, cannot carry session data and is let through.
                if outbound.guardUnrequestedLinks,
                   !isKnownHost,
                   !outbound.searchResultURLs.contains(canonicalURLKey(url)) {
                    if hostLooksLikeEncodedData(hostLow) || hasMultiLabelSubdomain(hostLow) {
                        return SafetyRisk(
                            reason: hostLooksLikeEncodedData(hostLow)
                                ? "Link to an unrequested site with an encoded-looking subdomain after web content"
                                : "Link to an unrequested subdomain after web content requires explicit confirmation",
                            summary: "Open URL on \(url.host ?? "web")",
                            preview: String(normalized.prefix(100)),
                            allowSessionRemember: false,
                            fullPayload: normalized,
                            autoProceedSeconds: nil,
                            ignoresGlobalToggle: true
                        )
                    }
                    return SafetyRisk(
                        reason: "Link to a site you did not ask for, opened after reading web content.",
                        summary: "Open \(url.host ?? "link")",
                        preview: String(normalized.prefix(100)),
                        allowSessionRemember: false,
                        fullPayload: normalized,
                        autoProceedSeconds: nil,
                        ignoresGlobalToggle: true
                    )
                }
            }

        case "fetch_url":
            let raw = (action.url ?? action.target ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            if containsSecretRawOrDecoded(raw) {
                return SafetyRisk(
                    reason: "Blocked background fetch containing a detected secret",
                    summary: "Blocked secret exfiltration",
                    preview: "[REDACTED_URL]",
                    hardBlocked: true
                )
            }
            guard let url = tryNormalizeHTTPURL(raw), WebSearchEngine.isSafePublicHTTPURL(url) else {
                return SafetyRisk(
                    reason: "Blocked unsafe or non-public fetch_url target",
                    summary: "Blocked fetch_url",
                    preview: String(raw.prefix(100)),
                    hardBlocked: true
                )
            }
            let normalized = url.absoluteString
            if webTainted {
                let hostLow = (url.host ?? "").lowercased()
                if !hostMatchesAllowed(hostLow, allowedWebHosts: allowedWebHosts) {
                    return SafetyRisk(
                        reason: "Background fetch to unrequested domain (\(hostLow)) after web content",
                        summary: "Fetch \(hostLow)",
                        preview: String(normalized.prefix(100)),
                        allowSessionRemember: false,
                        fullPayload: normalized,
                        ignoresGlobalToggle: true
                    )
                }
            }

        case "read_file":
            // Reading is local and harmless on its own, but credential stores are never readable, and after
            // web or message content was on screen a file read could be the first half of an exfiltration.
            let raw = (action.path ?? action.target ?? action.url ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            guard let resolved = FileTools.normalizedPath(raw) else {
                return SafetyRisk(
                    reason: "Blocked reading a file without a valid absolute path",
                    summary: "Blocked read_file",
                    preview: String(raw.prefix(100)),
                    hardBlocked: true
                )
            }
            if FileTools.readBlockReason(forResolvedPath: resolved) != nil
                || matchesHardBlockedCredential(norm: normalizeForInspection(resolved), rawLow: resolved.lowercased()) {
                return SafetyRisk(
                    reason: "Blocked reading credentials, keys, mail, browser data or Benson settings",
                    summary: "Blocked read_file",
                    preview: String(resolved.prefix(100)),
                    hardBlocked: true
                )
            }
            if webTainted {
                return SafetyRisk(
                    reason: "Reading a local file was requested after web or message content",
                    summary: "Read \((resolved as NSString).lastPathComponent.prefix(48))",
                    preview: String(resolved.prefix(160)),
                    allowSessionRemember: true,
                    fullPayload: resolved,
                    ignoresGlobalToggle: true
                )
            }

        case "find_files":
            let q = (action.query ?? action.text ?? action.target ?? "")
            if containsSecretRawOrDecoded(q) {
                return SafetyRisk(
                    reason: "Blocked file search containing a detected secret",
                    summary: "Blocked secret in file search",
                    preview: "[REDACTED_QUERY]",
                    hardBlocked: true
                )
            }

        case "web_search":
            let q = (action.query ?? action.text ?? action.target ?? "")
            if containsSecretRawOrDecoded(q) {
                return SafetyRisk(
                    reason: "Blocked web_search query containing a detected secret",
                    summary: "Blocked secret in search",
                    preview: "[REDACTED_QUERY]",
                    hardBlocked: true
                )
            }

        case "ax_press", "ocr_click", "press", "click", "double_click":
            // Inspect BOTH the real OS-resolved AX element title AND the LLM-provided label/target
            let candidates = [targetElementTitle, action.label, action.target]
                .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
                .filter { !$0.isEmpty }
            for rawCandidate in candidates {
                let low = stripFormatCharacters(rawCandidate).lowercased()
                let matchedUnambiguous = unambiguousDangerousUIPhrases.contains { containsWholePhrase($0, in: low) }
                let matchedShortButton = rawCandidate.count <= 36
                    && shortButtonDangerousWords.contains { containsWholePhrase($0, in: low) }
                if matchedUnambiguous || matchedShortButton {
                    // A Send button after typing in a chat or mail app gets the same protection as Return
                    // (explicit confirmation with no countdown when web-tainted).
                    if !matchedUnambiguous,
                       (outbound.confirmSends || webTainted),
                       rawCandidate.count <= 36,
                       containsWholePhrase("send", in: low),
                       let sendRisk = sendRiskIfMessaging(
                           app: effectiveApp,
                           outbound: outbound,
                           via: "\"\(rawCandidate.prefix(24))\"",
                           webTainted: webTainted
                       ) {
                        return sendRisk
                    }
                    let isGuardedSend = outbound.confirmSends
                        && containsWholePhrase("send", in: low)
                        && isMessagingContext(app: effectiveApp, windowTitle: outbound.windowTitle)
                    return SafetyRisk(
                        reason: webTainted
                            ? "Irreversible, privileged, or outbound UI action requested after web content"
                            : "Irreversible, privileged, or outbound UI action",
                        summary: "Click \"\(rawCandidate.prefix(40))\"",
                        preview: rawCandidate,
                        allowSessionRemember: !webTainted,
                        autoProceedSeconds: nil,
                        ignoresGlobalToggle: webTainted || isGuardedSend
                    )
                }
            }

        case "ax_menu":
            // C7: Native macOS menu bar items — check dangerous phrases/words AND web-taint on destructive/privileged menus
            let candidates = [targetElementTitle, action.target, action.label]
                .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
                .filter { !$0.isEmpty }
            let webTaintDestructiveMenuWords: [String] = [
                "delete", "erase", "empty", "quit", "reset", "clear", "remove", "uninstall",
                "export", "send", "share", "print", "run", "script", "install", "log out", "sign out", "revert"
            ]
            for rawCandidate in candidates {
                let low = stripFormatCharacters(rawCandidate).lowercased()
                let matchedUnambiguous = unambiguousDangerousUIPhrases.contains { containsWholePhrase($0, in: low) }
                let matchedShortWord = rawCandidate.count <= 48
                    && shortButtonDangerousWords.contains { containsWholePhrase($0, in: low) }
                if matchedUnambiguous || matchedShortWord {
                    return SafetyRisk(
                        reason: "Potentially destructive or outbound menu item",
                        summary: "Menu \"\(rawCandidate.prefix(40))\"",
                        preview: rawCandidate,
                        allowSessionRemember: !webTainted
                    )
                }
                if webTainted && webTaintDestructiveMenuWords.contains(where: { containsWholePhrase($0, in: low) }) {
                    return SafetyRisk(
                        reason: "Destructive or outbound menu command requested in web-tainted session",
                        summary: "Menu \"\(rawCandidate.prefix(40))\"",
                        preview: rawCandidate,
                        allowSessionRemember: false,
                        ignoresGlobalToggle: true
                    )
                }
            }

        case "cdp_eval":
            let raw = action.script ?? ""
            let norm = normalizeForInspection(raw)
            let rawLow = raw.lowercased()
            if matchesHardBlockedCredential(norm: norm, rawLow: rawLow) {
                return SafetyRisk(
                    reason: "Blocked browser script accessing credentials or Benson settings",
                    summary: "Blocked browser script",
                    preview: String(raw.prefix(100)),
                    hardBlocked: true
                )
            }
            let riskyJS = [
                "delete", "submit(", "purchase", "checkout", "payment",
                "fetch(", "fetch`", "xmlhttprequest", "sendbeacon", "websocket",
                "document.cookie", "document[cookie]", ".cookie", "['cookie']", "[\"cookie\"]",
                "localstorage", "sessionstorage", "indexeddb",
                "clipboard", "password", "credential", "navigator.credentials",
                "window.open", "window.location", "location.href", "location.assign", "location.replace",
                "eval(", "eval`", "function(", "new function", "globalthis", "fromcharcode",
                "atob(", "btoa(", "importscripts(", "new worker", "new sharedworker",
                "document.write", "document.execcommand", "srcdoc",
                "new image", "import(", "createelement(script)"
            ]
            let isRisky = riskyJS.contains(where: { norm.contains($0) || rawLow.contains($0) })
            if webTainted || isRisky {
                return SafetyRisk(
                    reason: isRisky
                        ? "Browser script accesses cookies/storage, network, navigation, or submits data"
                        : "Browser script requested in web-tainted session",
                    summary: "Run browser script",
                    preview: String(raw.prefix(100)),
                    allowSessionRemember: false,
                    fullPayload: raw,
                    ignoresGlobalToggle: webTainted
                )
            }

        default:
            break
        }
        return nil
    }

    // MARK: - Sends and unrequested links

    /// Native chat and mail apps where Return (or Cmd+Return) delivers what was typed.
    private nonisolated static let messagingApps: Set<String> = [
        "messages", "whatsapp", "slack", "discord", "telegram", "signal", "messenger", "wechat", "line",
        "microsoft teams", "teams", "mail", "microsoft outlook", "outlook", "spark", "superhuman",
        "mimestream", "airmail", "thunderbird", "beeper", "element", "google chat", "proton mail"
    ]

    /// Window-title cues for the same services running in a browser tab.
    private nonisolated static let messagingWindowCues: [String] = [
        "gmail", "inbox", "outlook", "whatsapp", "messenger", "slack", "discord", "telegram",
        "direct message", "linkedin", "microsoft teams", "proton mail", "yahoo mail", "icloud mail",
        "google chat", "new message", "signal"
    ]

    /// True for Return / Enter alone or with Cmd or Ctrl. Shift and Option variants insert a newline instead.
    public nonisolated static func isSendKeyCombo(_ keys: [String]) -> Bool {
        let low = keys.map { $0.lowercased() }
        guard low.contains("return") || low.contains("enter") else { return false }
        let newlineModifiers: Set<String> = ["shift", "⇧", "option", "opt", "alt", "⌥"]
        if low.contains(where: { newlineModifiers.contains($0) }) { return false }
        let allowed: Set<String> = ["return", "enter", "cmd", "command", "meta", "⌘", "ctrl", "control", "⌃"]
        return low.allSatisfy { allowed.contains($0) }
    }

    /// True when `action` is a `key` / `hotkey` step that would send a typed message.
    public nonisolated static func isSendKeyAction(_ action: ActionStep) -> Bool {
        guard action.op == "key" || action.op == "hotkey" else { return false }
        let tokens = (action.keys ?? (action.key.map { [$0] } ?? []))
            .flatMap { token -> [String] in
                let trimmed = token.trimmingCharacters(in: .whitespaces)
                if trimmed.contains("+") && trimmed.count > 1 {
                    return trimmed.split(separator: "+").map { String($0).trimmingCharacters(in: .whitespaces) }
                }
                return [trimmed]
            }
        return isSendKeyCombo(tokens)
    }

    public nonisolated static func isBrowserApp(_ app: String) -> Bool {
        let low = app.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !low.isEmpty else { return false }
        return browserApps.contains(low) || browserApps.contains(where: { low.hasPrefix($0 + " ") })
    }

    /// Hostnames for browser-hosted messaging and webmail apps.
    private nonisolated static let messagingURLHosts: [String] = [
        "web.whatsapp.com", "whatsapp.com", "app.slack.com", "slack.com", "discord.com",
        "mail.google.com", "chat.google.com", "outlook.live.com", "outlook.office.com",
        "outlook.office365.com", "messenger.com", "web.telegram.org", "teams.microsoft.com",
        "teams.live.com", "mail.proton.me", "mail.yahoo.com", "app.element.io"
    ]

    /// Host + path prefixes for messaging sections of broader web apps.
    private nonisolated static let messagingURLHostPaths: [String] = [
        "linkedin.com/messaging", "icloud.com/mail", "x.com/messages", "twitter.com/messages",
        "instagram.com/direct"
    ]

    public nonisolated static func isMessagingContext(
        app: String,
        windowTitle: String,
        browserURL: String = ""
    ) -> Bool {
        let appLow = app.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if messagingApps.contains(appLow) || messagingApps.contains(where: { appLow.hasPrefix($0 + " ") }) {
            return true
        }
        guard isBrowserApp(appLow) else { return false }
        let titleLow = windowTitle.lowercased()
        if messagingWindowCues.contains(where: { titleLow.contains($0) }) {
            return true
        }
        let trimmedURL = browserURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedURL.isEmpty, let url = tryNormalizeHTTPURL(trimmedURL) {
            let host = canonicalHost(url.host ?? "")
            if messagingURLHosts.contains(where: { host == $0 || host.hasSuffix(".\($0)") }) {
                return true
            }
            let hostAndPath = host + url.path.lowercased()
            if messagingURLHostPaths.contains(where: { hostAndPath.hasPrefix($0) }) {
                return true
            }
        }
        return false
    }

    private nonisolated static func sendRiskIfMessaging(
        app: String,
        outbound: SafetyOutboundContext,
        via trigger: String,
        webTainted: Bool = false
    ) -> SafetyRisk? {
        let typed = outbound.recentTypedText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !typed.isEmpty, isMessagingContext(app: app, windowTitle: outbound.windowTitle) else { return nil }
        let title = outbound.windowTitle.trimmingCharacters(in: .whitespacesAndNewlines)
        let place = title.isEmpty ? app : "\(app): \(title.prefix(44))"
        let reason = webTainted
            ? "Sending this message after viewing web or message content requires explicit confirmation."
            : "Sends this message. Confirm before sending."
        return SafetyRisk(
            reason: reason,
            summary: "Send in \(place)",
            preview: String(typed.prefix(280)),
            allowSessionRemember: false,
            fullPayload: "\(trigger)|\(typed)",
            autoProceedSeconds: nil,
            ignoresGlobalToggle: outbound.confirmSends || webTainted
        )
    }

    /// True when the canonical host (after stripping optional `www.`) has 3 or more DNS labels
    /// (for example `948271.evil.com`), which can smuggle short data via DNS labels.
    public nonisolated static func hasMultiLabelSubdomain(_ host: String) -> Bool {
        let labels = canonicalHost(host).split(separator: ".")
        return labels.count >= 3
    }

    /// Stable comparison key for a URL: lowercased host, path without a trailing slash, and the query.
    public nonisolated static func canonicalURLKey(_ url: URL) -> String {
        let host = canonicalHost(url.host ?? "")
        var path = url.path
        while path.count > 1 && path.hasSuffix("/") { path.removeLast() }
        if path == "/" { path = "" }
        let query = url.query.map { "?\($0)" } ?? ""
        return "\(host)\(path)\(query)"
    }

    public nonisolated static func canonicalURLKey(_ raw: String) -> String? {
        tryNormalizeHTTPURL(raw).map { canonicalURLKey($0) }
    }

    /// A subdomain label that reads like an encoded payload rather than a name: long, or a long hex or
    /// letter-and-digit run. The registrable part (last two labels) is never judged.
    public nonisolated static func hostLooksLikeEncodedData(_ host: String) -> Bool {
        let labels = canonicalHost(host).split(separator: ".").map(String.init)
        guard labels.count >= 3 else { return false }
        for label in labels.dropLast(2) {
            if label.count >= 24 { return true }
            guard label.count >= 12 else { continue }
            let digits = label.filter(\.isNumber).count
            let letters = label.filter(\.isLetter).count
            let isHex = label.allSatisfy { $0.isHexDigit }
            if isHex && digits >= 2 { return true }
            if digits >= 4 && letters >= 4 { return true }
        }
        return false
    }

    /// Normalize `www.` prefixes and match subdomains cleanly (e.g. `www.youtube.com` matches `youtube.com`).
    public nonisolated static func hostMatchesAllowed(_ host: String, allowedWebHosts: Set<String>) -> Bool {
        let canonical = canonicalHost(host)
        guard !canonical.isEmpty else { return false }
        for allowed in allowedWebHosts {
            let allowedCanon = canonicalHost(allowed)
            guard !allowedCanon.isEmpty else { continue }
            if canonical == allowedCanon || canonical.hasSuffix(".\(allowedCanon)") {
                return true
            }
        }
        return false
    }

    private nonisolated static func canonicalHost(_ raw: String) -> String {
        let low = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if low.hasPrefix("www.") {
            return String(low.dropFirst(4))
        }
        return low
    }

    /// Detect long unbroken base64 / hex / token blobs inside URL queries or fragments (>= 48 chars without spaces/`+`).
    private nonisolated static func looksLikeEncodedExfil(_ text: String) -> Bool {
        guard text.count >= 48 else { return false }
        for part in text.split(whereSeparator: { $0 == "&" || $0 == "=" || $0 == "#" }) {
            guard part.count >= 48 else { continue }
            // Normal search queries contain spaces, `+`, or `%20`; encoded exfil payloads are long unbroken token runs
            if !part.contains("+") && !part.contains("%20") && !part.contains(" ") {
                return true
            }
        }
        return false
    }

    /// Whole-word/phrase boundary match so `"allow"` never matches `"Halloween"` and `"send"` never matches `"Descending"`.
    private nonisolated static func containsWholePhrase(_ phrase: String, in text: String) -> Bool {
        guard !phrase.isEmpty, !text.isEmpty else { return false }
        var searchStart = text.startIndex
        while let range = text.range(of: phrase, range: searchStart..<text.endIndex) {
            let leftOK: Bool = {
                guard range.lowerBound > text.startIndex else { return true }
                let prev = text[text.index(before: range.lowerBound)]
                return !prev.isLetter && !prev.isNumber
            }()
            let rightOK: Bool = {
                guard range.upperBound < text.endIndex else { return true }
                let next = text[range.upperBound]
                return !next.isLetter && !next.isNumber
            }()
            if leftOK && rightOK { return true }
            searchStart = range.upperBound
        }
        return false
    }

    /// Returns true if `raw` or up to 3 iterative percent-decoded forms contain a detected secret.
    public nonisolated static func containsSecretRawOrDecoded(_ raw: String) -> Bool {
        guard !raw.isEmpty else { return false }
        if PrivacyRedactor.containsSecret(raw) { return true }
        var current = raw
        for _ in 0..<3 {
            let decoded = current.removingPercentEncoding ?? lenientPercentDecode(current)
            guard decoded != current else { break }
            if PrivacyRedactor.containsSecret(decoded) { return true }
            current = decoded
        }
        return false
    }

    private nonisolated static func hexNibble(_ byte: UInt8) -> UInt8? {
        switch byte {
        case 0x30...0x39: return byte - 0x30
        case 0x41...0x46: return byte - 0x41 + 10
        case 0x61...0x66: return byte - 0x61 + 10
        default: return nil
        }
    }

    /// Fallback percent-decoder used only when `removingPercentEncoding` rejects an unrelated malformed `%` escape.
    private nonisolated static func lenientPercentDecode(_ raw: String) -> String {
        let bytes = Array(raw.utf8)
        var out: [UInt8] = []
        out.reserveCapacity(bytes.count)
        var i = 0
        while i < bytes.count {
            if bytes[i] == 0x25, i + 2 < bytes.count,
               let hi = hexNibble(bytes[i + 1]),
               let lo = hexNibble(bytes[i + 2]) {
                out.append((hi << 4) | lo)
                i += 3
            } else {
                out.append(bytes[i])
                i += 1
            }
        }
        return String(decoding: out, as: UTF8.self)
    }

    /// Strict HTTP(S) URL normalizer mirroring Windows `SafetyGate.TryNormalizeHttpUrl`.
    /// Rejects ASCII control characters, non-HTTP(S) schemes (including bare `javascript:`, `data:`,
    /// `blob:`, `view-source:`, `about:`, `file:` without `://`), embedded userinfo (`@`), and empty hosts.
    public nonisolated static func tryNormalizeHTTPURL(_ raw: String) -> URL? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        if trimmed.unicodeScalars.contains(where: { $0.value <= 0x1F || $0.value == 0x7F }) {
            return nil
        }

        let low = trimmed.lowercased()
        let normalized: String
        if low.hasPrefix("http://") || low.hasPrefix("https://") {
            normalized = trimmed
        } else {
            if trimmed.contains("://") {
                return nil
            }
            let delims: Set<Character> = ["/", "?", "#", "\\"]
            let firstDelim = trimmed.firstIndex(where: { delims.contains($0) })
            if let firstColon = trimmed.firstIndex(of: ":"),
               (firstDelim == nil || firstColon < firstDelim!) {
                let hostPart = String(trimmed[..<firstColon])
                let portStart = trimmed.index(after: firstColon)
                let portPart = String(firstDelim.map { trimmed[portStart..<$0] } ?? trimmed[portStart...])
                guard !hostPart.isEmpty, !portPart.isEmpty, portPart.count <= 5 else { return nil }
                let hostLow = hostPart.lowercased()
                if disallowedBareURLSchemes.contains(hostLow) || hostLow.hasPrefix("ms-") {
                    return nil
                }
                guard hostPart.unicodeScalars.allSatisfy({
                    ($0.value >= 0x30 && $0.value <= 0x39)
                        || ($0.value >= 0x41 && $0.value <= 0x5A)
                        || ($0.value >= 0x61 && $0.value <= 0x7A)
                        || $0.value == 0x2E
                        || $0.value == 0x2D
                }) else { return nil }
                guard portPart.unicodeScalars.allSatisfy({ $0.value >= 0x30 && $0.value <= 0x39 }),
                      let port = Int(portPart), (1...65535).contains(port) else {
                    return nil
                }
            }
            normalized = "https://\(trimmed)"
        }

        guard let schemeRange = normalized.range(of: "://") else { return nil }
        let authStart = schemeRange.upperBound
        let delims: Set<Character> = ["/", "?", "#", "\\"]
        let authEnd = normalized[authStart...].firstIndex(where: { delims.contains($0) }) ?? normalized.endIndex
        let authority = normalized[authStart..<authEnd]
        guard !authority.isEmpty, !authority.contains("@") else { return nil }

        guard let parsed = URL(string: normalized),
              let scheme = parsed.scheme?.lowercased(),
              scheme == "http" || scheme == "https",
              parsed.user == nil,
              parsed.password == nil,
              let host = parsed.host, !host.isEmpty else {
            return nil
        }
        return parsed
    }

    private nonisolated static func stripAsciiWhitespaceAndControlLower(_ s: String) -> String {
        guard !s.isEmpty else { return "" }
        var out = String.UnicodeScalarView()
        out.reserveCapacity(s.unicodeScalars.count)
        for scalar in s.unicodeScalars {
            if scalar.value <= 0x20 || scalar.value == 0x7F || scalar.properties.generalCategory == .format {
                continue
            }
            if scalar.value >= 0x41 && scalar.value <= 0x5A,
               let lower = UnicodeScalar(scalar.value + 32) {
                out.append(lower)
            } else {
                out.append(scalar)
            }
        }
        return String(out)
    }

    private nonisolated static func stripFormatCharacters(_ raw: String) -> String {
        guard raw.unicodeScalars.contains(where: { $0.properties.generalCategory == .format }) else {
            return raw
        }
        return String(String.UnicodeScalarView(raw.unicodeScalars.filter { $0.properties.generalCategory != .format }))
    }

    private nonisolated static func matchesPolicyToken(_ candidate: String, token: String) -> Bool {
        candidate == token
            || candidate.hasPrefix(token + " ")
            || candidate.hasPrefix(token + ".")
            || candidate.hasPrefix(token + "-")
    }

    private nonisolated static func normalizedAppBase(_ raw: String) -> String {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !trimmed.isEmpty else { return "" }
        if trimmed.contains("/") || trimmed.hasSuffix(".app") {
            return URL(fileURLWithPath: trimmed).deletingPathExtension().lastPathComponent
        }
        return trimmed
    }

    private nonisolated static func isSystemSecurityOrSelf(appName: String, bundleID: String) -> Bool {
        let bidTrim = bundleID.trimmingCharacters(in: .whitespacesAndNewlines)
        if !bidTrim.isEmpty && PrivacyAppPolicy.isSystemSecurityOrSelf(bundleID: bidTrim) {
            return true
        }
        let nameBase = normalizedAppBase(appName)
        if !nameBase.isEmpty && builtInSystemSecurityOrSelfNames.contains(nameBase) {
            return true
        }
        let bidLow = bidTrim.lowercased()
        if !bidLow.isEmpty && builtInSystemSecurityOrSelfNames.contains(where: { matchesPolicyToken(bidLow, token: $0) }) {
            return true
        }
        return false
    }

    private nonisolated static func isPrivacyProtected(
        appName: String,
        bundleID: String,
        excludedAppNames: Set<String>
    ) -> Bool {
        if PrivacyAppPolicy.isPrivacyBlocked(appName: appName, bundleID: bundleID, userExcludedApps: excludedAppNames) {
            return true
        }
        let nameBase = normalizedAppBase(appName)
        let bidLow = bundleID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if !nameBase.isEmpty && builtInSensitiveAppNames.contains(where: { matchesPolicyToken(nameBase, token: $0) }) {
            return true
        }
        if !bidLow.isEmpty && builtInSensitiveAppNames.contains(where: { matchesPolicyToken(bidLow, token: $0) }) {
            return true
        }
        if !nameBase.isEmpty && !excludedAppNames.isEmpty {
            for raw in excludedAppNames {
                let tok = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
                if !tok.isEmpty && matchesPolicyToken(nameBase, token: tok) {
                    return true
                }
            }
        }
        return false
    }

    private nonisolated static func matchesHardBlockedCredential(norm: String, rawLow: String) -> Bool {
        hardBlockedCredentialPatterns.contains(where: { norm.contains($0) || rawLow.contains($0) })
    }

    /// Normalize Unicode format (`Cf`) invisibles, quote splitting (`c"u"rl`), backslash escaping (`c\url`),
    /// AppleScript line continuations (`¬\n`), and repeated whitespace so simple obfuscations cannot evade
    /// keyword/credential checks.
    public nonisolated static func normalizeForInspection(_ raw: String) -> String {
        let stripped = stripFormatCharacters(raw)
            .replacingOccurrences(of: "¬\n", with: " ")
            .replacingOccurrences(of: "¬\r", with: " ")
            .replacingOccurrences(of: "\"", with: "")
            .replacingOccurrences(of: "'", with: "")
            .replacingOccurrences(of: "\\", with: "")
            .lowercased()
        return stripped
            .split(whereSeparator: { $0.isWhitespace })
            .joined(separator: " ")
    }

    /// Match `find` ONLY when invoked like a shell command (followed by a path `/`, `.`, `~`, or `-` flag,
    /// or containing `-exec` / `-delete`), so natural English like `"find out why it fails"` is never falsely blocked.
    private nonisolated static func matchesDangerousFindCommand(in text: String) -> Bool {
        let tokens = text.split(whereSeparator: { $0.isWhitespace }).map(String.init)
        guard tokens.count >= 2 else { return false }
        for idx in 0..<(tokens.count - 1) {
            let tok = tokens[idx]
            if tok == "find" || tok.hasSuffix("/find") {
                let next = tokens[idx + 1]
                if next.hasPrefix("/") || next.hasPrefix(".") || next.hasPrefix("~") || next.hasPrefix("-") {
                    return true
                }
                let tail = tokens[(idx + 1)...]
                if tail.contains("-exec") || tail.contains("-execdir") || tail.contains("-delete") {
                    return true
                }
            }
        }
        return false
    }

    private nonisolated static func matchesDangerousShellPattern(norm: String, rawLow: String) -> Bool {
        if dangerousShellSubstringPatterns.contains(where: { norm.contains($0) || rawLow.contains($0) }) {
            return true
        }
        if dangerousShellWordPatterns.contains(where: { containsWholePhrase($0, in: norm) || containsWholePhrase($0, in: rawLow) }) {
            return true
        }
        if matchesDangerousFindCommand(in: norm) || matchesDangerousFindCommand(in: rawLow) {
            return true
        }
        return false
    }

    private nonisolated static func evaluateShellLikeText(
        _ cmd: String,
        sourceLabel: String,
        webTainted: Bool,
        requireReadOnlyAllowlist: Bool = true
    ) -> SafetyRisk? {
        let hasNewlineScalar = cmd.unicodeScalars.contains(where: { $0.value == 0x0A || $0.value == 0x0D })
        let trimmed = cmd.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty {
            if !requireReadOnlyAllowlist && hasNewlineScalar {
                return SafetyRisk(
                    reason: "Newline in \(sourceLabel) may execute a buffered command",
                    summary: "Run \(sourceLabel): <newline>",
                    preview: "<newline>",
                    allowSessionRemember: false
                )
            }
            return nil
        }
        let norm = normalizeForInspection(trimmed)
        let rawLow = trimmed.lowercased()

        if matchesHardBlockedCredential(norm: norm, rawLow: rawLow) {
            return SafetyRisk(
                reason: "Blocked access to Keychain, SSH keys, or Benson security settings",
                summary: "Blocked \(sourceLabel): \(trimmed.prefix(50))",
                preview: trimmed,
                hardBlocked: true,
                allowSessionRemember: false
            )
        }
        if webTainted {
            return SafetyRisk(
                reason: "Command requested in web-tainted session (prompt-injection guard)",
                summary: "Run \(sourceLabel): \(trimmed.prefix(60))",
                preview: trimmed,
                allowSessionRemember: false,
                ignoresGlobalToggle: true
            )
        }
        if matchesDangerousShellPattern(norm: norm, rawLow: rawLow) {
            return SafetyRisk(
                reason: "Potentially destructive, privileged, or data-exfiltrating \(sourceLabel)",
                summary: "Run \(sourceLabel): \(trimmed.prefix(60))",
                preview: trimmed,
                allowSessionRemember: false
            )
        }

        // Block unconfirmed shell metacharacters, newlines (CR/LF), and glob wildcards unconditionally
        // (including on visible terminal typing, inspected via Unicode scalars so CRLF never collapses).
        let hasShellMeta = hasNewlineScalar || trimmed.unicodeScalars.contains(where: {
            switch $0.value {
            case 0x7C, 0x3B, 0x26, 0x3E, 0x3C, 0x24, 0x60, 0x2A, 0x3F: // | ; & > < $ ` * ?
                return true
            default:
                return false
            }
        })
        if hasShellMeta {
            return SafetyRisk(
                reason: "Shell metacharacters in \(sourceLabel) require confirmation",
                summary: "Run \(sourceLabel): \(trimmed.prefix(60))",
                preview: trimmed,
                allowSessionRemember: false
            )
        }

        if requireReadOnlyAllowlist {
            // Strict read-only allowlist for hidden background `shell` execution
            let firstToken = norm.split(separator: " ").first.map(String.init) ?? ""
            if !silentReadOnlyShellBinaries.contains(firstToken) {
                return SafetyRisk(
                    reason: "Non-read-only \(sourceLabel) command requires confirmation",
                    summary: "Run \(sourceLabel): \(trimmed.prefix(60))",
                    preview: trimmed,
                    allowSessionRemember: false
                )
            }
        }
        return nil
    }

    /// Whether a risk is put to the user. With confirmations switched off, ordinary risks pass silently, but a
    /// prompt-injection guard is always asked.
    public nonisolated static func shouldAsk(for risk: SafetyRisk, confirmationsEnabled: Bool) -> Bool {
        if risk.hardBlocked { return false }
        return confirmationsEnabled || risk.ignoresGlobalToggle
    }

    /// Pause hands-free and await verbal "confirm" or "cancel" (auto-cancels safely after 15s).
    public func requestVerbalConfirmation(for risk: SafetyRisk) async -> Bool {
        if risk.hardBlocked { return false }
        let state = AppState.shared
        // "Confirm Before Risky Actions" off skips ordinary confirmations, but never a prompt-injection guard.
        guard Self.shouldAsk(for: risk, confirmationsEnabled: state.requireVoiceConfirmation) else { return true }
        if isAllowedForSession(risk) {
            state.appendLog("SafetyGate: auto-allowed for session (\(risk.summary))")
            return true
        }

        // Flush buffered STT transcript and arm a 350ms guard so stale words from earlier turns
        // can NEVER auto-approve a confirmation prompt.
        WakeAndSTTManager.shared.resetForConfirmation()

        pendingRiskForSessionAllow = risk
        confirmationStartedAt = Date()
        state.phase = .confirming
        state.pendingConfirmation = PendingConfirmation(
            summary: risk.summary,
            reason: risk.reason,
            commandPreview: risk.preview,
            targetRect: risk.targetRect,
            allowSessionRemember: risk.allowSessionRemember
        )
        SoundCuePlayer.shared.play(.confirm)
        if state.voiceReplyChoice != .off {
            DarianTTSPlayer.shared.speak("Please confirm: \(risk.summary)", voice: state.voiceReplyChoice)
        }

        // Wait until the user explicitly confirms or cancels (no countdown timer, no auto-confirm).
        let gate = self
        let approved = await withTaskCancellationHandler {
            await withCheckedContinuation { (cont: CheckedContinuation<Bool, Never>) in
                self.confirmationContinuation?.resume(returning: false)
                self.confirmationContinuation = cont
                self.timeoutTask?.cancel()
                self.timeoutTask = nil
                if Task.isCancelled {
                    self.resolveConfirmation(approved: false)
                }
            }
        } onCancel: {
            Task { @MainActor in
                gate.resolveConfirmation(approved: false)
            }
        }

        pendingRiskForSessionAllow = nil
        confirmationStartedAt = nil
        activeConfirmationTimeoutSeconds = Self.confirmationTimeoutSeconds
        state.pendingConfirmation = nil
        return approved
    }

    public func resolveConfirmation(approved: Bool, allowSession: Bool = false) {
        timeoutTask?.cancel()
        timeoutTask = nil
        confirmationStartedAt = nil
        DarianTTSPlayer.shared.stop()
        if approved && allowSession, let risk = pendingRiskForSessionAllow {
            allowForSession(risk)
        }
        pendingRiskForSessionAllow = nil
        guard let cont = confirmationContinuation else { return }
        confirmationContinuation = nil
        AppState.shared.pendingConfirmation = nil
        cont.resume(returning: approved)
    }
}

/// One corrective retry after `open_url` was refused only because its URL was not http or https. The block
/// itself is unchanged (the URL never opens and is never rewritten); instead of ending the task, the model gets
/// a short tool result saying what to do and one more turn to do it. A second scheme block in the same task
/// ends it as before.
public enum UnsafeURLRecoveryPolicy {
    public static let correctiveNote = "BLOCKED open_url: only https URLs can be opened. Use open_app with the app's name to open an app, or the site's https:// address to open a website. The blocked URL was not opened."

    public static let maxRetriesPerTask = 1

    public static func isSchemeOnlyBlock(_ risk: SafetyRisk, op: String) -> Bool {
        risk.hardBlocked && op == "open_url" && risk.reason == SafetyGate.nonHTTPSchemeBlockReason
    }

    public static func allowsRetry(_ risk: SafetyRisk, op: String, retriesUsed: Int) -> Bool {
        isSchemeOnlyBlock(risk, op: op) && retriesUsed < maxRetriesPerTask
    }
}
