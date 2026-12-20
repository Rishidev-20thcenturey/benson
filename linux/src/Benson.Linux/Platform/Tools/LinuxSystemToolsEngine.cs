using System.Text;
using Benson.Core.Abstractions;
using Benson.Core.Browser;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Linux.Platform.Apps;
using Benson.Linux.Platform.AtSpi;
using Benson.Linux.Platform.Audio;

namespace Benson.Linux.Platform.Tools;

/// <summary>Clipboard access. The desktop app uses Avalonia's clipboard; headless modes use wl-copy, xclip or xsel when present.</summary>
internal interface IClipboardBridge
{
    string? GetText();
    void SetText(string? text);
    /// <summary>True when a password manager marked the clipboard as secret (x-kde-passwordManagerHint).</summary>
    bool IsConcealed();
}

internal sealed class CommandLineClipboard : IClipboardBridge
{
    private readonly bool _wayland;

    public CommandLineClipboard(bool wayland)
    {
        _wayland = wayland;
    }

    public string? GetText()
    {
        var (exe, args) = _wayland && ProcessRunner.FindOnPath("wl-paste") is { } wp
            ? (wp, new[] { "--no-newline" })
            : ProcessRunner.FindOnPath("xclip") is { } xc
                ? (xc, new[] { "-selection", "clipboard", "-o" })
                : ProcessRunner.FindOnPath("xsel") is { } xs ? (xs, new[] { "--clipboard", "--output" }) : (null, Array.Empty<string>());
        if (exe is null) return null;
        var r = ProcessRunner.RunAsync(exe, args, TimeSpan.FromSeconds(2), maxOutputBytes: 64 * 1024).GetAwaiter().GetResult();
        return r.ExitCode == 0 ? r.Stdout : null;
    }

    public void SetText(string? text)
    {
        var (exe, args) = _wayland && ProcessRunner.FindOnPath("wl-copy") is { } wc
            ? (wc, Array.Empty<string>())
            : ProcessRunner.FindOnPath("xclip") is { } xc
                ? (xc, new[] { "-selection", "clipboard", "-i" })
                : ProcessRunner.FindOnPath("xsel") is { } xs ? (xs, new[] { "--clipboard", "--input" }) : (null, Array.Empty<string>());
        if (exe is null) return;
        _ = ProcessRunner.RunAsync(exe, args, TimeSpan.FromSeconds(2), stdin: text ?? string.Empty).GetAwaiter().GetResult();
    }

    public bool IsConcealed()
    {
        string? exe = _wayland ? ProcessRunner.FindOnPath("wl-paste") : ProcessRunner.FindOnPath("xclip");
        if (exe is null) return false;
        var args = _wayland ? new[] { "--list-types" } : new[] { "-selection", "clipboard", "-t", "TARGETS", "-o" };
        var r = ProcessRunner.RunAsync(exe, args, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        return r.Stdout.Contains("x-kde-passwordManagerHint", StringComparison.Ordinal);
    }
}

/// <summary>
/// Apps, URLs, shell commands, clipboard, dark mode and the loopback browser bridge on Linux.
/// Apps come from freedesktop .desktop files (system, user, Flatpak and Snap) and start detached.
/// </summary>
internal sealed class LinuxSystemToolsEngine : ISystemToolsEngine, IDisposable
{
    private const int MaxStdoutReturnChars = 6_000;
    private const int MaxStderrReturnChars = 2_000;

    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "gnome-shell", "plasmashell", "kwin_x11", "kwin_wayland", "xfwm4", "xfce4-panel", "xfdesktop", "mutter", "marco", "muffin",
        "cinnamon", "mate-panel", "systemd", "xorg", "xwayland", "gnome-session-binary", "ksmserver", "dbus-daemon", "pipewire",
        "pulseaudio", "wireplumber", "gdm", "sddm", "lightdm", "benson", "polkitd"
    };

    private static readonly HashSet<string> AllowedEditorExtensions = new(StringComparer.OrdinalIgnoreCase) { ".md", ".txt" };

    private readonly LinuxSession _session;
    private readonly LinuxAccessibilityEngine _ax;
    private readonly IInputInjector _input;
    private readonly CdpBrowserClient _cdp = new();
    private readonly AppCatalog _catalog;
    private (long At, string Name)? _browserCache;
    private bool _disposed;

    public LinuxSystemToolsEngine(LinuxSession session, AppCatalog catalog, LinuxAccessibilityEngine ax, IInputInjector input, IClipboardBridge clipboard)
    {
        _session = session;
        _catalog = catalog;
        _ax = ax;
        _input = input;
        Clipboard = clipboard;
    }

    public IClipboardBridge Clipboard { get; set; }

    public Func<IReadOnlyList<RectD>>? ScreenRectsProvider { get; set; }

    /// <summary>Installed apps, refreshed at most once a minute.</summary>
    public IReadOnlyList<DesktopEntry> DesktopEntries => _catalog.Entries;

    public string DefaultBrowserName()
    {
        if (_browserCache is { } c && Environment.TickCount64 - c.At < 30_000) return c.Name;
        string name = "Firefox";
        try
        {
            string? xdgSettings = ProcessRunner.FindOnPath("xdg-settings");
            if (xdgSettings is not null)
            {
                var r = ProcessRunner.RunAsync(xdgSettings, ["get", "default-web-browser"], TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                string id = r.Stdout.Trim();
                if (id.Length > 0) name = BrowserNameForDesktopId(id, DesktopEntries);
            }
        }
        catch
        {
        }
        _browserCache = (Environment.TickCount64, name);
        return name;
    }

    public static string BrowserNameForDesktopId(string desktopId, IReadOnlyList<DesktopEntry> entries)
    {
        string low = desktopId.ToLowerInvariant();
        if (low.Contains("chrome", StringComparison.Ordinal) && !low.Contains("chromium", StringComparison.Ordinal)) return "Google Chrome";
        if (low.Contains("chromium", StringComparison.Ordinal)) return "Chromium";
        if (low.Contains("firefox", StringComparison.Ordinal)) return "Firefox";
        if (low.Contains("brave", StringComparison.Ordinal)) return "Brave Browser";
        if (low.Contains("edge", StringComparison.Ordinal)) return "Microsoft Edge";
        if (low.Contains("vivaldi", StringComparison.Ordinal)) return "Vivaldi";
        if (low.Contains("opera", StringComparison.Ordinal)) return "Opera";
        var entry = entries.FirstOrDefault(e => string.Equals(e.Id, desktopId, StringComparison.Ordinal));
        return entry?.Name ?? "Web browser";
    }

    /// <summary>Resolves a spoken or typed app name to an installed app.</summary>
    public DesktopEntry? ResolveApp(string nameOrPath)
    {
        var entries = DesktopEntries;
        string query = (nameOrPath ?? string.Empty).Trim();
        if (query.Length == 0) return null;
        switch (Apps.DesktopEntries.AliasCategory(query))
        {
            case "terminal":
                return Apps.DesktopEntries.FindTerminal(entries, _session.Desktop);
            case "files":
                return entries.FirstOrDefault(e => e.Id is "org.gnome.Nautilus.desktop" or "org.kde.dolphin.desktop" or "thunar.desktop" or "nemo.desktop" or "caja.desktop" or "pcmanfm.desktop")
                       ?? entries.FirstOrDefault(e => !e.NoDisplay && e.Categories.Contains("FileManager"));
            case "settings":
                return entries.FirstOrDefault(e => e.Id is "org.gnome.Settings.desktop" or "gnome-control-center.desktop" or "systemsettings.desktop" or "xfce-settings-manager.desktop" or "cinnamon-settings.desktop")
                       ?? entries.FirstOrDefault(e => !e.NoDisplay && e.Categories.Contains("Settings") && e.Categories.Contains("DesktopSettings"));
            case "browser":
                return Apps.DesktopEntries.FindBest(entries, DefaultBrowserName());
            case "editor":
                return entries.FirstOrDefault(e => e.Id is "org.gnome.TextEditor.desktop" or "org.gnome.gedit.desktop" or "org.kde.kate.desktop" or "org.xfce.mousepad.desktop" or "pluma.desktop" or "xed.desktop")
                       ?? entries.FirstOrDefault(e => !e.NoDisplay && e.Categories.Contains("TextEditor"));
            case "calculator":
                return entries.FirstOrDefault(e => e.Id is "org.gnome.Calculator.desktop" or "org.kde.kcalc.desktop" or "galculator.desktop" or "mate-calc.desktop")
                       ?? Apps.DesktopEntries.FindBest(entries, "calculator");
        }
        return Apps.DesktopEntries.FindBest(entries, query);
    }

    public Task<ToolExecResult> OpenAppAsync(string nameOrPath, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string raw = (nameOrPath ?? string.Empty).Trim();
            if (raw.Length == 0 || raw.Contains('\0') || raw.Length > 200) return new ToolExecResult(false, "Missing app name");
            var excluded = excludedAppNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entry = ResolveApp(raw);
            if (entry is null) return new ToolExecResult(false, $"No installed app matches \"{raw}\"");

            string exe = entry.ExecutableName;
            if (PrivacyAppPolicy.IsSystemSecurityOrSelf(exe) ||
                PrivacyAppPolicy.IsPrivacyBlocked(entry.Name, exe, excluded) ||
                PrivacyAppPolicy.IsPrivacyBlocked(raw, raw, excluded))
                return new ToolExecResult(false, "Blocked by Privacy Shield");
            if (entry.Terminal) return new ToolExecResult(false, $"{entry.Name} runs in a terminal; open a terminal instead");

            // Already running: bring its window forward instead of starting a second copy.
            foreach (var (title, app, _) in _ax.VisibleWindows())
            {
                if (MatchesEntry(entry, app.ProcessName, app.AppName))
                {
                    _ax.ActivateWindow(app.MainWindowHandle);
                    return new ToolExecResult(true, $"Switched to {entry.Name}");
                }
            }

            bool ok;
            string? gio = ProcessRunner.Find("/usr/bin/gio", "/bin/gio");
            if (gio is not null && File.Exists(entry.Path))
                ok = ProcessRunner.LaunchDetached([gio, "launch", entry.Path]);
            else
                ok = ProcessRunner.LaunchDetached(Apps.DesktopEntries.ParseExec(entry.Exec));
            return ok ? new ToolExecResult(true, $"Opened {entry.Name}") : new ToolExecResult(false, $"Could not start {entry.Name}");
        }, ct);
    }

    private static bool MatchesEntry(DesktopEntry entry, string processName, string appName)
    {
        string proc = Apps.DesktopEntries.Normalize(PrivacyAppPolicy.NormalizeProcessName(processName));
        string exe = Apps.DesktopEntries.Normalize(entry.ExecutableName);
        if (proc.Length > 0 && exe.Length > 0 && (proc == exe || proc.StartsWith(exe, StringComparison.Ordinal))) return true;
        return Apps.DesktopEntries.Normalize(appName) == Apps.DesktopEntries.Normalize(entry.Name);
    }

    public Task<ToolExecResult> CloseAppAsync(string name, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string raw = (name ?? string.Empty).Trim();
            if (raw.Length == 0) return new ToolExecResult(false, "Missing app name");
            var excluded = excludedAppNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entry = ResolveApp(raw);
            string want = Apps.DesktopEntries.Normalize(raw);
            int requested = 0;
            foreach (var (title, app, _) in _ax.VisibleWindows())
            {
                string proc = PrivacyAppPolicy.NormalizeProcessName(app.ProcessName);
                if (ProtectedProcesses.Contains(proc) || PrivacyAppPolicy.IsSystemSecurityOrSelf(app.ProcessName, app.Pid)) continue;
                bool match = entry is not null
                    ? MatchesEntry(entry, app.ProcessName, app.AppName)
                    : Apps.DesktopEntries.Normalize(app.AppName) == want || Apps.DesktopEntries.Normalize(proc) == want;
                if (!match) continue;
                if (PrivacyAppPolicy.IsPrivacyBlocked(app.AppName, app.ProcessName, excluded)) return new ToolExecResult(false, "Blocked by Privacy Shield");
                if (_ax is { } && app.MainWindowHandle != IntPtr.Zero)
                {
                    _closer?.Invoke(app.MainWindowHandle);
                    requested++;
                }
            }
            string label = entry?.Name ?? raw;
            return requested > 0
                ? new ToolExecResult(true, $"Requested close for {label}")
                : new ToolExecResult(false, $"{label} has no open windows");
        }, ct);
    }

    private Action<IntPtr>? _closer;

    /// <summary>How to close a window (the X11 backend sends _NET_CLOSE_WINDOW).</summary>
    public void SetWindowCloser(Action<IntPtr> closer) => _closer = closer;

    public async Task<(bool Ok, string Detail, bool ReusedTab)> OpenUrlAsync(string url, bool activateBrowser = true, bool allowTabReuse = true, int? cdpPort = null, CancellationToken ct = default)
    {
        if (PrivacyRedactor.ContainsSecret(url)) return (false, "Blocked URL containing a detected secret", false);
        if (!TryNormalizeHttpUrl(url, out string normalized)) return (false, "Only http:// and https:// URLs without embedded credentials are allowed", false);

        if (allowTabReuse && cdpPort is { } port && BrowserUrlHelpers.IsRootNavigation(normalized))
        {
            var tabs = await _cdp.ListTabsAsync(port, ct).ConfigureAwait(false);
            var match = tabs.FirstOrDefault(t => BrowserUrlHelpers.TabUrlMatchesHost(t.Url, normalized));
            if (match is not null && await CdpFocusTabAsync(port, match.Id, ct).ConfigureAwait(false))
                return (true, $"Switched to existing tab: {PrivacyRedactor.RedactText(match.Title)}", true);
        }

        string? xdgOpen = ProcessRunner.FindOnPath("xdg-open");
        bool ok = xdgOpen is not null && ProcessRunner.LaunchDetached([xdgOpen, normalized]);
        if (!ok)
        {
            var browser = ResolveApp("browser");
            if (browser is not null)
            {
                var argv = Apps.DesktopEntries.ParseExec(browser.Exec);
                argv.Add(normalized);
                ok = ProcessRunner.LaunchDetached(argv);
            }
        }
        return ok ? (true, $"Opened {BrowserUrlHelpers.SanitizedTabUrl(normalized)}", false) : (false, "No browser could be started (xdg-open missing)", false);
    }

    public async Task<ToolExecResult> CloseBrowserTabAsync(string urlOrHost, bool allowScriptReuse = true, int? cdpPort = null, CancellationToken ct = default)
    {
        string target = (urlOrHost ?? string.Empty).Trim();
        if (target.Length == 0) return new ToolExecResult(false, "Missing URL or host");
        if (cdpPort is { } port)
        {
            var tabs = await _cdp.ListTabsAsync(port, ct).ConfigureAwait(false);
            var match = tabs.FirstOrDefault(t => BrowserUrlHelpers.TabUrlMatchesHost(t.Url, target) || t.Title.Contains(target, StringComparison.OrdinalIgnoreCase));
            if (match is not null && await _cdp.CloseTabAsync(port, match.Id, ct).ConfigureAwait(false))
                return new ToolExecResult(true, $"Closed tab: {PrivacyRedactor.RedactText(match.Title)}");
        }
        if (allowScriptReuse)
        {
            var front = _ax.GetFrontmostApp();
            string title = _ax.FocusedWindowHint(front.Pid);
            if (SafetyGate.IsBrowserApp(front.AppName) && title.Contains(target.Replace("https://", string.Empty).Replace("http://", string.Empty).Split('/')[0], StringComparison.OrdinalIgnoreCase))
            {
                _input.PressHotkey(["ctrl", "w"]);
                return new ToolExecResult(true, $"Closed tab: {PrivacyRedactor.RedactText(title)}");
            }
        }
        return new ToolExecResult(false, $"No matching open browser tab found for '{target}'");
    }

    public string? GetClipboardIfSafe(bool redactSecrets = true)
    {
        try
        {
            if (Clipboard.IsConcealed()) return null;
            string? text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text)) return null;
            string cleaned = (redactSecrets ? PrivacyRedactor.RedactText(text) : text).Trim();
            if (cleaned.Length == 0) return null;
            return cleaned.Length <= 2000 ? cleaned : cleaned[..2000];
        }
        catch
        {
            return null;
        }
    }

    public void SetClipboard(string? text)
    {
        try { Clipboard.SetText(text); } catch { }
    }

    public bool IsClipboardConcealed()
    {
        try { return Clipboard.IsConcealed(); }
        catch { return false; }
    }

    /// <summary>File-manager selection is not exposed on Linux; Benson asks for paths instead.</summary>
    public IReadOnlyList<string> GetExplorerSelectedPaths(bool redactSecrets = true) => Array.Empty<string>();

    /// <summary>The environment a shell command gets: enough for desktop tools to work, never Benson's keys.</summary>
    public static Dictionary<string, string> SanitizedShellEnvironment(Func<string, string?> env)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/snap/bin",
            ["TERM"] = "dumb",
            ["LANG"] = env("LANG") is { Length: > 0 } lang ? lang : "C.UTF-8"
        };
        foreach (var key in new[] { "HOME", "USER", "LOGNAME", "SHELL", "LC_ALL", "LANGUAGE", "DISPLAY", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR",
                     "XDG_SESSION_TYPE", "XDG_CURRENT_DESKTOP", "XDG_DATA_DIRS", "XDG_CONFIG_DIRS", "DBUS_SESSION_BUS_ADDRESS", "TMPDIR", "XAUTHORITY" })
        {
            if (env(key) is { Length: > 0 } v) result[key] = v;
        }
        return result;
    }

    public async Task<ToolExecResult> RunShellAsync(string command, int timeoutSeconds = 15, bool sanitizedEnvironment = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0')) return new ToolExecResult(false, "Empty or invalid shell command");
        int timeout = Math.Clamp(timeoutSeconds, 1, 120);
        string? shell = ProcessRunner.Find("/bin/bash", "/usr/bin/bash", "/bin/sh");
        if (shell is null) return new ToolExecResult(false, "No shell found");
        var env = sanitizedEnvironment ? SanitizedShellEnvironment(Environment.GetEnvironmentVariable) : null;
        var r = await ProcessRunner.RunAsync(shell, ["-c", command], TimeSpan.FromSeconds(timeout), ct, env).ConfigureAwait(false);
        if (!r.Started) return new ToolExecResult(false, "Failed to start the shell");
        if (r.TimedOut) return new ToolExecResult(false, $"Timed out after {timeout}s");
        if (ct.IsCancellationRequested) return new ToolExecResult(false, "Command cancelled");
        string outStr = r.Stdout.Trim();
        string errStr = r.Stderr.Trim();
        if (outStr.Length > MaxStdoutReturnChars) outStr = outStr[..MaxStdoutReturnChars];
        if (errStr.Length > MaxStderrReturnChars) errStr = errStr[..MaxStderrReturnChars];
        string combined = errStr.Length == 0 ? outStr : (outStr.Length == 0 ? $"stderr: {errStr}" : $"{outStr}\nstderr: {errStr}");
        return new ToolExecResult(r.ExitCode == 0, combined.Length == 0 ? "OK" : combined);
    }

    public Task<ToolExecResult> RunScriptAsync(string script, int timeoutSeconds = 8, CancellationToken ct = default) =>
        RunShellAsync(script, timeoutSeconds, sanitizedEnvironment: true, ct);

    public async Task<ToolExecResult> SetDarkModeAsync(bool? enable, CancellationToken ct = default)
    {
        string? gsettings = ProcessRunner.FindOnPath("gsettings");
        if (_session.IsKde && ProcessRunner.FindOnPath("plasma-apply-colorscheme") is { } apply)
        {
            bool dark = enable ?? true;
            var r = await ProcessRunner.RunAsync(apply, [dark ? "BreezeDark" : "BreezeLight"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return new ToolExecResult(r.ExitCode == 0, r.ExitCode == 0 ? (dark ? "Dark mode enabled" : "Light mode enabled") : "Could not change the color scheme");
        }
        if (gsettings is null) return new ToolExecResult(false, "This desktop does not support switching dark mode from Benson");

        bool targetDark;
        if (enable is { } e)
        {
            targetDark = e;
        }
        else
        {
            var cur = await ProcessRunner.RunAsync(gsettings, ["get", "org.gnome.desktop.interface", "color-scheme"], TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            targetDark = !cur.Stdout.Contains("dark", StringComparison.OrdinalIgnoreCase);
        }
        var set = await ProcessRunner.RunAsync(gsettings, ["set", "org.gnome.desktop.interface", "color-scheme", targetDark ? "prefer-dark" : "default"], TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        // Older GTK apps follow the theme name rather than color-scheme.
        var theme = await ProcessRunner.RunAsync(gsettings, ["get", "org.gnome.desktop.interface", "gtk-theme"], TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        string themeName = theme.Stdout.Trim().Trim('\'');
        if (themeName.StartsWith("Adwaita", StringComparison.Ordinal) || themeName.StartsWith("Yaru", StringComparison.Ordinal))
        {
            string baseName = themeName.Replace("-dark", string.Empty, StringComparison.Ordinal);
            await ProcessRunner.RunAsync(gsettings, ["set", "org.gnome.desktop.interface", "gtk-theme", targetDark ? baseName + "-dark" : baseName], TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
        return set.ExitCode == 0
            ? new ToolExecResult(true, targetDark ? "Dark mode enabled" : "Light mode enabled")
            : new ToolExecResult(false, "Could not change the color scheme");
    }

    public Task<IReadOnlyList<CdpTabInfo>> ListCdpTabsAsync(int port, CancellationToken ct = default) => _cdp.ListTabsAsync(port, ct);
    public Task<string?> CdpSummaryAsync(int port, CancellationToken ct = default) => _cdp.SummaryAsync(port, ct);

    public Task<string?> CaptureCdpInteractiveDomAsync(int port, int maxElements = 40, CancellationToken ct = default) =>
        _cdp.CaptureInteractiveDomAsync(port, _ax.FocusedWindowHint(_ax.GetFrontmostApp().Pid), maxElements, ct);

    public Task<ToolExecResult> BrowserEvalJsAsync(string script, int? cdpPort = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(script) || script.Contains('\0') || cdpPort is null)
            return _cdp.EvalJsAsync(script, cdpPort, preferredTitle: null, ct);
        return _cdp.EvalJsAsync(script, cdpPort, _ax.FocusedWindowHint(_ax.GetFrontmostApp().Pid), ct);
    }

    public Task<byte[]?> CdpCaptureScreenshotAsync(int port, string? tabId = null, CancellationToken ct = default) =>
        _cdp.CaptureScreenshotAsync(port, tabId, _ax.FocusedWindowHint(_ax.GetFrontmostApp().Pid), ct);

    public Task<bool> CdpDispatchClickAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default) =>
        _cdp.DispatchClickAsync(port, tabId, x, y, doubleClick, rightClick, ct);

    public Task<bool> CdpInsertTextAsync(int port, string tabId, string text, CancellationToken ct = default) => _cdp.InsertTextAsync(port, tabId, text, ct);

    public Task<bool> CdpDispatchKeyAsync(int port, string tabId, string key, CancellationToken ct = default) => _cdp.DispatchKeyAsync(port, tabId, key, ct);

    public async Task<bool> CdpFocusTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (!await _cdp.ActivateTabAsync(port, tabId, ct).ConfigureAwait(false)) return false;
        string browser = DefaultBrowserName();
        string alias = browser switch
        {
            "Google Chrome" => "chrome",
            "Chromium" => "chromium",
            "Brave Browser" => "brave",
            "Microsoft Edge" => "msedge",
            "Vivaldi" => "vivaldi",
            "Opera" => "opera",
            _ => "chrome"
        };
        _ax.ActivateWindow(IntPtr.Zero, alias);
        return true;
    }

    public void OpenFileInDefaultEditor(string path)
    {
        string trimmed = (path ?? string.Empty).Trim().Trim('"');
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl) || trimmed.Contains("..", StringComparison.Ordinal)) return;
        if (!Path.IsPathFullyQualified(trimmed)) return;
        try
        {
            string full = Path.GetFullPath(trimmed);
            if (!AllowedEditorExtensions.Contains(Path.GetExtension(full)) || !File.Exists(full)) return;
            if (ProcessRunner.FindOnPath("xdg-open") is { } xdg) ProcessRunner.LaunchDetached([xdg, full]);
        }
        catch
        {
        }
    }

    public void OpenUrlExternal(string url)
    {
        if (!TryNormalizeHttpUrl(url, out string normalized)) return;
        if (ProcessRunner.FindOnPath("xdg-open") is { } xdg) ProcessRunner.LaunchDetached([xdg, normalized]);
    }

    public PermissionStatus CheckPermissions()
    {
        bool mic = PulseSimple.IsLibraryPresent() && (PulseAudioDevices.PactlBinary is null || new PulseAudioDevices().GetInputDevices().Count > 0);
        return new PermissionStatus(Microphone: mic, SpeechRecognition: true, Accessibility: _ax.HasPermission, ScreenRecording: true);
    }

    public Func<string?, int, bool, IReadOnlyCollection<string>, CancellationToken, Task<string?>>? WindowTextReader { get; set; }

    public Task<string?> ReadFocusedWindowTextAsync(string? scope, int maxChars, bool privacyShieldEnabled, IReadOnlyCollection<string> excludedApps, CancellationToken ct = default) =>
        WindowTextReader?.Invoke(scope, maxChars, privacyShieldEnabled, excludedApps, ct) ?? Task.FromResult<string?>(null);

    /// <summary>http(s) only, no embedded credentials, no control characters.</summary>
    public static bool TryNormalizeHttpUrl(string raw, out string normalized)
    {
        normalized = string.Empty;
        string s = (raw ?? string.Empty).Trim();
        if (s.Length == 0 || s.Length > 4096 || s.Any(char.IsControl)) return false;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (string.IsNullOrEmpty(uri.Host)) return false;
        normalized = uri.AbsoluteUri;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cdp.Dispose();
    }
}
