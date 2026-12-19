using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Text;
using System.Text.Json;
using Benson.Core.Abstractions;
using Benson.Core.Browser;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Windows.Native;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Forms = System.Windows.Forms;
using Uia = System.Windows.Automation;

namespace Benson.Windows.Hands;

/// <summary>
/// Windows OS automation, browser tab management, clipboard safety, File Explorer inspection,
/// sanitized PowerShell execution, theme toggle, permission checks, and hardened loopback CDP bridge.
/// </summary>
public sealed class WindowsSystemToolsEngine : ISystemToolsEngine, IDisposable
{
    private const int MaxStdoutCaptureBytes = 16_384;
    private const int MaxStderrCaptureBytes = 4_096;
    private const int MaxStdoutReturnChars = 6_000;
    private const int MaxStderrReturnChars = 2_000;
    private const int MaxCdpJsonBytes = 2 * 1024 * 1024;
    private const int MaxCdpMessageBytes = 8 * 1024 * 1024;
    private const long BrowserCacheTtlMs = 30_000;
    private const long AppPathCacheTtlMs = 60_000;

    private static readonly HashSet<string> ProtectedCloseProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "benson", "benson.windows", "jarvis", "csrss", "lsass", "smss", "services", "wininit", "svchost", "dwm",
        "applicationframehost", "msmpeng", "taskmgr", "sihost", "ctfmon", "conhost", "lsaiso", "audiodg", "spoolsv",
        "runtimebroker", "searchhost", "startmenuexperiencehost", "shellexperiencehost", "fontdrvhost", "system", "registry"
    };

    private static readonly HashSet<string> AllowedEditorExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".log", ".json"
    };

    private static readonly HashSet<string> KnownAddressBarAutomationIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "urlbar-input", "addressEditBox", "view_1012", "view_1022"
    };

    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "brave", "msedge", "firefox", "opera", "vivaldi", "arc"
    };

    private static readonly Dictionary<string, string> BuiltInAppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wt"] = "wt.exe",
        ["windows terminal"] = "wt.exe",
        ["terminal"] = "wt.exe",
        ["notepad"] = "notepad.exe",
        ["calc"] = "calc.exe",
        ["calculator"] = "calc.exe",
        ["mspaint"] = "mspaint.exe",
        ["paint"] = "mspaint.exe",
        ["explorer"] = "explorer.exe",
        ["file explorer"] = "explorer.exe",
        ["windows explorer"] = "explorer.exe",
        ["cmd"] = "cmd.exe",
        ["command prompt"] = "cmd.exe",
        ["powershell"] = "powershell.exe",
        ["pwsh"] = "pwsh.exe",
        ["task manager"] = "taskmgr.exe",
        ["snipping tool"] = "snippingtool.exe"
    };

    private readonly IAccessibilityEngine _ax;
    private readonly IInputInjector _input;
    private readonly HttpClient _cdpHttp;
    private readonly object _cacheLock = new();
    private (string Name, long ExpiresAt)? _defaultBrowserCache;
    private readonly Dictionary<string, (string Target, long ExpiresAt)> _appPathCache = new(StringComparer.OrdinalIgnoreCase);
    private (List<(string Name, string Path)> Items, long ExpiresAt)? _storeAppsCache;
    private int _cdpRequestSeq;
    private bool _disposed;

    public WindowsSystemToolsEngine(IAccessibilityEngine ax, IInputInjector input)
    {
        _ax = ax ?? throw new ArgumentNullException(nameof(ax));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _cdpHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    public string DefaultBrowserName()
    {
        long now = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_defaultBrowserCache is { } cached && now < cached.ExpiresAt)
            {
                return cached.Name;
            }
        }

        string resolved = "Microsoft Edge";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice");
            string? progId = key?.GetValue("ProgId") as string;
            if (!string.IsNullOrWhiteSpace(progId))
            {
                resolved = progId switch
                {
                    var p when p.StartsWith("ChromeHTML", StringComparison.OrdinalIgnoreCase) => "Google Chrome",
                    var p when p.StartsWith("BraveHTML", StringComparison.OrdinalIgnoreCase) => "Brave Browser",
                    var p when p.StartsWith("MSEdgeHTM", StringComparison.OrdinalIgnoreCase) => "Microsoft Edge",
                    var p when p.StartsWith("FirefoxURL", StringComparison.OrdinalIgnoreCase) => "Mozilla Firefox",
                    var p when p.StartsWith("Opera", StringComparison.OrdinalIgnoreCase) => "Opera",
                    var p when p.StartsWith("Vivaldi", StringComparison.OrdinalIgnoreCase) => "Vivaldi",
                    var p when p.StartsWith("Arc", StringComparison.OrdinalIgnoreCase) => "Arc",
                    _ => resolved
                };
            }
        }
        catch
        {
        }

        lock (_cacheLock)
        {
            _defaultBrowserCache = (resolved, now + BrowserCacheTtlMs);
        }
        return resolved;
    }

    public Task<ToolExecResult> OpenAppAsync(
        string nameOrPath,
        IReadOnlySet<string>? excludedAppNames = null,
        CancellationToken ct = default)
    {
        string raw = (nameOrPath ?? string.Empty).Trim().Trim('"').Trim();
        if (raw.Length == 0 || raw.Contains('\0') || raw.Any(char.IsControl))
        {
            return Task.FromResult(new ToolExecResult(false, "Invalid application name"));
        }
        if (raw.StartsWith('-') || raw.Contains("..", StringComparison.Ordinal))
        {
            return Task.FromResult(new ToolExecResult(false, "Rejected unsafe application path"));
        }

        var excluded = excludedAppNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string canonical = BrowserUrlHelpers.CanonicalAppName(raw);

        // Dedicated hardcoded exception for Windows Settings before rejecting URI schemes / colons.
        if (raw.Equals("settings", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("windows settings", StringComparison.OrdinalIgnoreCase))
        {
            if (PrivacyAppPolicy.IsPrivacyBlocked(canonical, raw, excluded))
            {
                return Task.FromResult(new ToolExecResult(false, $"Blocked by Privacy Shield: {canonical}"));
            }
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var proc = Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true });
                    return new ToolExecResult(true, "Opened Settings");
                }
                catch (Exception ex)
                {
                    return new ToolExecResult(false, $"Could not open 'Settings': {ex.Message}");
                }
            }, ct);
        }

        bool isRooted = Path.IsPathRooted(raw);
        if (isRooted || raw.Contains(':') || raw.Contains('\\') || raw.Contains('/'))
        {
            if (!isRooted || !IsAllowedTrustedExePath(raw, out _))
            {
                return Task.FromResult(new ToolExecResult(false, "Rejected unsafe application path"));
            }
        }

        string rawStem;
        try
        {
            rawStem = Path.GetFileNameWithoutExtension(raw);
        }
        catch
        {
            return Task.FromResult(new ToolExecResult(false, "Invalid application name"));
        }

        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(raw) ||
            PrivacyAppPolicy.IsSystemSecurityOrSelf(rawStem) ||
            PrivacyAppPolicy.IsSystemSecurityOrSelf(canonical) ||
            PrivacyAppPolicy.IsPrivacyBlocked(canonical, raw, excluded) ||
            PrivacyAppPolicy.IsPrivacyBlocked(rawStem, rawStem, excluded))
        {
            return Task.FromResult(new ToolExecResult(false, $"Blocked by Privacy Shield: {canonical}"));
        }

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string? resolved = ResolveApplicationTarget(raw, canonical);
            if (resolved is null)
            {
                if (!isRooted && TryLaunchStoreApp(raw, canonical, excluded, out var storeResult))
                {
                    return storeResult;
                }
                return new ToolExecResult(false, $"Application not found: {canonical}");
            }

            string launchTarget;
            bool allowedExe = isRooted
                ? IsAllowedTrustedExePath(resolved, out launchTarget)
                : IsAllowedLaunchExePath(resolved, out launchTarget);
            if (!allowedExe)
            {
                return new ToolExecResult(false, $"Rejected untrusted application target: {canonical}");
            }

            try
            {
                string fileNameOnly = Path.GetFileNameWithoutExtension(launchTarget);
                string fileDesc = string.Empty;
                try
                {
                    fileDesc = FileVersionInfo.GetVersionInfo(launchTarget).FileDescription?.Trim() ?? string.Empty;
                }
                catch
                {
                }
                if (string.IsNullOrWhiteSpace(fileNameOnly) ||
                    PrivacyAppPolicy.IsSystemSecurityOrSelf(fileNameOnly) ||
                    PrivacyAppPolicy.IsPrivacyBlocked(fileNameOnly, fileNameOnly, excluded) ||
                    (!string.IsNullOrEmpty(fileDesc) &&
                     (PrivacyAppPolicy.IsSystemSecurityOrSelf(fileDesc) ||
                      PrivacyAppPolicy.IsPrivacyBlocked(fileDesc, fileNameOnly, excluded))))
                {
                    return new ToolExecResult(false, $"Blocked by Privacy Shield: {canonical}");
                }
            }
            catch
            {
                // Fail closed if policy validation on the resolved target fails.
                return new ToolExecResult(false, $"Blocked: could not verify application target '{canonical}'");
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = launchTarget,
                    UseShellExecute = false
                };
                using var proc = Process.Start(psi);
                return proc is not null
                    ? new ToolExecResult(true, $"Opened {canonical}")
                    : new ToolExecResult(false, $"Could not open '{canonical}'");
            }
            catch (Exception ex)
            {
                return new ToolExecResult(false, $"Could not open '{canonical}': {ex.Message}");
            }
        }, ct);
    }

    public async Task<ToolExecResult> CloseAppAsync(
        string name,
        IReadOnlySet<string>? excludedAppNames = null,
        CancellationToken ct = default)
    {
        string raw = (name ?? string.Empty).Trim();
        if (raw.Length == 0 || raw.Contains('\0'))
        {
            return new ToolExecResult(false, "Invalid application name");
        }

        string canonical = BrowserUrlHelpers.CanonicalAppName(raw);
        string normRaw = PrivacyAppPolicy.NormalizeProcessName(raw);
        string normCan = PrivacyAppPolicy.NormalizeProcessName(canonical);
        var excluded = excludedAppNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (ProtectedCloseProcesses.Contains(normRaw) || ProtectedCloseProcesses.Contains(normCan) ||
            normRaw is "file explorer" or "windows explorer" ||
            PrivacyAppPolicy.IsSystemSecurityOrSelf(normRaw) ||
            PrivacyAppPolicy.IsPrivacyBlocked(canonical, normRaw, excluded))
        {
            return new ToolExecResult(false, $"Refused to close protected application: {canonical}");
        }

        var aliases = ExpandProcessAliases(normRaw, normCan);
        var matches = new List<Process>();
        var processes = Process.GetProcesses();
        try
        {
            for (int i = 0; i < processes.Length; i++)
            {
                var p = processes[i];
                bool keep = false;
                try
                {
                    string pn = PrivacyAppPolicy.NormalizeProcessName(p.ProcessName);
                    if (aliases.Contains(pn) && !ProtectedCloseProcesses.Contains(pn) &&
                        !PrivacyAppPolicy.IsSystemSecurityOrSelf(pn, p.Id) &&
                        !PrivacyAppPolicy.IsPrivacyBlocked(pn, pn, excluded))
                    {
                        string? fileDesc = null;
                        try { fileDesc = p.MainModule?.FileVersionInfo.FileDescription?.Trim(); }
                        catch { }

                        bool descBlocked = !string.IsNullOrEmpty(fileDesc) &&
                                           (PrivacyAppPolicy.IsSystemSecurityOrSelf(fileDesc) ||
                                            PrivacyAppPolicy.IsPrivacyBlocked(fileDesc, pn, excluded));
                        if (!descBlocked)
                        {
                            keep = true;
                        }
                    }
                }
                catch { }

                if (keep)
                {
                    matches.Add(p);
                    processes[i] = null!;
                }
            }
        }
        finally
        {
            foreach (var p in processes) p?.Dispose();
        }

        if (matches.Count == 0)
        {
            return new ToolExecResult(false, $"{canonical} is not running");
        }

        int requested = 0;
        int exited = 0;
        try
        {
            foreach (var p in matches)
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero && p.CloseMainWindow())
                    {
                        requested++;
                    }
                }
                catch { }
            }

            if (requested > 0)
            {
                await Task.Delay(550, ct).ConfigureAwait(false);
            }

            foreach (var p in matches)
            {
                if (SafeHasExited(p)) exited++;
            }
        }
        finally
        {
            foreach (var p in matches) p.Dispose();
        }

        if (exited > 0 && exited == matches.Count)
        {
            return new ToolExecResult(true, $"Closed {canonical}");
        }
        if (requested > 0 || exited > 0)
        {
            return new ToolExecResult(true, $"Requested close for {canonical}");
        }
        return new ToolExecResult(false, $"Could not gracefully close {canonical}");
    }

    public async Task<(bool Ok, string Detail, bool ReusedTab)> OpenUrlAsync(
        string url,
        bool activateBrowser = true,
        bool allowTabReuse = true,
        int? cdpPort = null,
        CancellationToken ct = default)
    {
        if (PrivacyRedactor.ContainsSecret(url))
        {
            return (false, "Blocked URL containing a detected secret", false);
        }
        if (!TryNormalizeHttpUrl(url, out string normalized, out string host))
        {
            return (false, "Only http:// and https:// URLs without embedded credentials are allowed", false);
        }

        // 1. CDP exact-host tab reuse on root navigation.
        if (allowTabReuse && cdpPort is { } port && BrowserUrlHelpers.IsRootNavigation(normalized))
        {
            var tabs = await ListCdpTabsAsync(port, ct).ConfigureAwait(false);
            var match = tabs.FirstOrDefault(t => BrowserUrlHelpers.TabUrlMatchesHost(t.Url, normalized));
            if (match is not null && await CdpFocusTabAsync(port, match.Id, ct).ConfigureAwait(false))
            {
                return (true, $"Switched to existing tab: {PrivacyRedactor.RedactText(match.Title)}", true);
            }
        }

        // 2. UIA tab-bar / address-bar check on running browsers.
        if (allowTabReuse && TryReuseBrowserTabViaUia(normalized, host, activateBrowser, out string detail))
        {
            return (true, detail, true);
        }

        // 3. Default OS shell launch.
        try
        {
            var psi = new ProcessStartInfo(normalized) { UseShellExecute = true };
            using var proc = Process.Start(psi);
            return (true, $"Opened {BrowserUrlHelpers.SanitizedTabUrl(normalized)}", false);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to open URL: {ex.Message}", false);
        }
    }

    public async Task<ToolExecResult> CloseBrowserTabAsync(
        string urlOrHost,
        bool allowScriptReuse = true,
        int? cdpPort = null,
        CancellationToken ct = default)
    {
        string target = (urlOrHost ?? string.Empty).Trim();
        if (target.Length == 0) return new ToolExecResult(false, "Missing URL or host");

        if (cdpPort is { } port)
        {
            int safePort = ClampPort(port);
            var tabs = await ListCdpTabsAsync(safePort, ct).ConfigureAwait(false);
            var match = tabs.FirstOrDefault(t =>
                BrowserUrlHelpers.TabUrlMatchesHost(t.Url, target) ||
                t.Title.Contains(target, StringComparison.OrdinalIgnoreCase));
            if (match is not null && BrowserUrlHelpers.IsValidCdpTabId(match.Id))
            {
                try
                {
                    using var resp = await _cdpHttp.GetAsync($"http://127.0.0.1:{safePort}/json/close/{match.Id}", ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        return new ToolExecResult(true, $"Closed tab: {PrivacyRedactor.RedactText(match.Title)}");
                    }
                }
                catch
                {
                }
            }
        }

        if (allowScriptReuse && TryCloseBrowserTabViaUia(target, out string closedTitle))
        {
            return new ToolExecResult(true, $"Closed tab: {closedTitle}");
        }

        return new ToolExecResult(false, $"No matching open browser tab found for '{target}'");
    }

    public string? GetClipboardIfSafe(bool redactSecrets = true)
    {
        string? text = Win32.RunOnSta<string?>(() =>
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    uint seqBefore = Win32.GetClipboardSequenceNumber();
                    if (Win32.IsClipboardConcealedNative()) return null;
                    if (Win32.GetClipboardSequenceNumber() != seqBefore) continue;
                    if (!Forms.Clipboard.ContainsText()) return null;
                    string value = Forms.Clipboard.GetText(Forms.TextDataFormat.UnicodeText);
                    if (Win32.GetClipboardSequenceNumber() != seqBefore) return null;
                    return value;
                }
                catch
                {
                    Thread.Sleep(15);
                }
            }
            return null;
        }, null);

        if (string.IsNullOrEmpty(text)) return null;
        string cleaned = redactSecrets ? PrivacyRedactor.RedactText(text) : text;
        cleaned = cleaned.Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length <= 2000 ? cleaned : cleaned[..2000];
    }

    public void SetClipboard(string? text)
    {
        Win32.RunOnSta(() =>
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (string.IsNullOrEmpty(text))
                        Forms.Clipboard.Clear();
                    else
                        Forms.Clipboard.SetText(text, Forms.TextDataFormat.UnicodeText);
                    return;
                }
                catch
                {
                    Thread.Sleep(15);
                }
            }
        });
    }

    public bool IsClipboardConcealed() => Win32.IsClipboardConcealedNative();

    public IReadOnlyList<string> GetExplorerSelectedPaths(bool redactSecrets = true)
    {
        return Win32.RunOnSta<IReadOnlyList<string>>(() =>
        {
            var results = new List<string>(12);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string winRoot = !string.IsNullOrEmpty(winDir)
                ? Path.GetFullPath(winDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar
                : string.Empty;
            if (winRoot.Length == 0) return results;

            object? shellObj = null;
            object? windowsObj = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null) return results;
                shellObj = Activator.CreateInstance(shellType);
                if (shellObj is null) return results;
                windowsObj = ((dynamic)shellObj).Windows();
                if (windowsObj is null) return results;
                int count = (int)((dynamic)windowsObj).Count;
                for (int i = 0; i < count && results.Count < 12; i++)
                {
                    object? winObj = null;
                    object? docObj = null;
                    object? selectedObj = null;
                    try
                    {
                        winObj = ((dynamic)windowsObj).Item(i);
                        if (winObj is null) continue;
                        string? fullName = ((dynamic)winObj).FullName as string;
                        if (string.IsNullOrWhiteSpace(fullName) ||
                            !Path.IsPathFullyQualified(fullName) ||
                            !Path.GetFileName(fullName).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ||
                            !Path.GetFullPath(fullName).StartsWith(winRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        docObj = ((dynamic)winObj).Document;
                        if (docObj is null) continue;
                        selectedObj = ((dynamic)docObj).SelectedItems();
                        if (selectedObj is null) continue;
                        int selCount = (int)((dynamic)selectedObj).Count;
                        for (int j = 0; j < selCount && results.Count < 12; j++)
                        {
                            object? itemObj = null;
                            try
                            {
                                itemObj = ((dynamic)selectedObj).Item(j);
                                if (itemObj is null) continue;
                                string? path = ((dynamic)itemObj).Path as string;
                                if (string.IsNullOrWhiteSpace(path)) continue;
                                string safe = redactSecrets ? PrivacyRedactor.RedactText(path) : path;
                                if (!results.Contains(safe, StringComparer.OrdinalIgnoreCase))
                                {
                                    results.Add(safe);
                                }
                            }
                            finally
                            {
                                ReleaseComObjectSafe(itemObj);
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        ReleaseComObjectSafe(selectedObj);
                        ReleaseComObjectSafe(docObj);
                        ReleaseComObjectSafe(winObj);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseComObjectSafe(windowsObj);
                ReleaseComObjectSafe(shellObj);
            }
            return results;
        }, [], timeoutMs: 1200);
    }

    public async Task<ToolExecResult> RunShellAsync(
        string command,
        int timeoutSeconds = 15,
        bool sanitizedEnvironment = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0'))
        {
            return new ToolExecResult(false, "Empty or invalid shell command");
        }

        int timeout = Math.Clamp(timeoutSeconds, 1, 120);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pwshPath = !string.IsNullOrEmpty(programFiles)
            ? Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe")
            : string.Empty;
        string sysFolder = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (string.IsNullOrEmpty(sysFolder)) sysFolder = @"C:\Windows\System32";
        string winPsPath = Path.Combine(sysFolder, @"WindowsPowerShell\v1.0\powershell.exe");
        string shellExe = !string.IsNullOrEmpty(pwshPath) && File.Exists(pwshPath) ? pwshPath : winPsPath;
        var psi = new ProcessStartInfo
        {
            FileName = shellExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));

        if (sanitizedEnvironment)
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(winDir)) winDir = @"C:\Windows";
            string sysDrive = Path.GetPathRoot(winDir)?.TrimEnd('\\', '/') ?? "C:";
            if (sysDrive.Length == 0) sysDrive = "C:";
            string sys32 = Path.Combine(winDir, "System32");
            string psDir = Path.Combine(sys32, "WindowsPowerShell", "v1.0");
            string tempDir = Path.GetTempPath();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            psi.Environment.Clear();
            psi.Environment["SystemRoot"] = winDir;
            psi.Environment["SystemDrive"] = sysDrive;
            psi.Environment["ComSpec"] = Path.Combine(sys32, "cmd.exe");
            psi.Environment["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            psi.Environment["PATH"] = $"{sys32};{winDir};{psDir}";
            if (!string.IsNullOrEmpty(tempDir))
            {
                psi.Environment["TEMP"] = tempDir;
                psi.Environment["TMP"] = tempDir;
            }
            if (!string.IsNullOrEmpty(userProfile))
            {
                psi.Environment["USERPROFILE"] = userProfile;
            }
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return new ToolExecResult(false, "Failed to launch PowerShell");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

            var outTask = ReadStreamCappedAsync(proc.StandardOutput.BaseStream, MaxStdoutCaptureBytes, timeoutCts.Token);
            var errTask = ReadStreamCappedAsync(proc.StandardError.BaseStream, MaxStderrCaptureBytes, timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return ct.IsCancellationRequested
                    ? new ToolExecResult(false, "Command cancelled")
                    : new ToolExecResult(false, $"Timed out after {timeout}s");
            }

            byte[] outBytes = await outTask.ConfigureAwait(false);
            byte[] errBytes = await errTask.ConfigureAwait(false);

            if (timeoutCts.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return ct.IsCancellationRequested
                    ? new ToolExecResult(false, "Command cancelled")
                    : new ToolExecResult(false, $"Timed out after {timeout}s");
            }

            string outStr = Encoding.UTF8.GetString(outBytes).Trim();
            string errStr = Encoding.UTF8.GetString(errBytes).Trim();
            if (outStr.Length > MaxStdoutReturnChars) outStr = outStr[..MaxStdoutReturnChars];
            if (errStr.Length > MaxStderrReturnChars) errStr = errStr[..MaxStderrReturnChars];

            string combined = string.IsNullOrEmpty(errStr)
                ? outStr
                : (string.IsNullOrEmpty(outStr) ? $"stderr: {errStr}" : $"{outStr}\nstderr: {errStr}");
            return new ToolExecResult(proc.ExitCode == 0, combined.Length == 0 ? "OK" : combined);
        }
        catch (Exception ex)
        {
            try { proc?.Kill(entireProcessTree: true); } catch { }
            return new ToolExecResult(false, ex.Message);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    public Task<ToolExecResult> RunScriptAsync(string script, int timeoutSeconds = 8, CancellationToken ct = default) =>
        RunShellAsync(script, timeoutSeconds, sanitizedEnvironment: true, ct);

    public Task<ToolExecResult> SetDarkModeAsync(bool? enable, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true)
                                ?? Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true);
                if (key is null) return new ToolExecResult(false, "Could not open Personalize registry key");

                int currentLight = key.GetValue("AppsUseLightTheme") is int v ? v : 1;
                bool targetDark = enable ?? (currentLight != 0);
                int dword = targetDark ? 0 : 1;

                key.SetValue("AppsUseLightTheme", dword, RegistryValueKind.DWord);
                key.SetValue("SystemUsesLightTheme", dword, RegistryValueKind.DWord);

                _ = Win32.SendMessageTimeoutW(
                    Win32.HWND_BROADCAST,
                    Win32.WM_SETTINGCHANGE,
                    UIntPtr.Zero,
                    "ImmersiveColorSet",
                    Win32.SMTO_ABORTIFHUNG,
                    500,
                    out _);

                return new ToolExecResult(true, targetDark ? "Dark mode enabled" : "Light mode enabled");
            }
            catch (Exception ex)
            {
                return new ToolExecResult(false, $"Failed to update theme: {ex.Message}");
            }
        }, ct);
    }

    public async Task<IReadOnlyList<CdpTabInfo>> ListCdpTabsAsync(int port, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        try
        {
            using var resp = await _cdpHttp.GetAsync(
                $"http://127.0.0.1:{safePort}/json",
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return [];
            if (resp.Content.Headers.ContentLength is > MaxCdpJsonBytes) return [];
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream(8192);
            var buf = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxCdpJsonBytes) return [];
                ms.Write(buf, 0, read);
            }
            string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var tabs = new List<CdpTabInfo>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string type = GetJsonString(el, "type");
                if (!string.Equals(type, "page", StringComparison.Ordinal)) continue;
                string id = GetJsonString(el, "id");
                if (!BrowserUrlHelpers.IsValidCdpTabId(id)) continue;
                string title = GetJsonString(el, "title");
                string url = GetJsonString(el, "url");
                string? wsUrl = el.TryGetProperty("webSocketDebuggerUrl", out var wp) && wp.ValueKind == JsonValueKind.String
                    ? wp.GetString()
                    : null;
                tabs.Add(new CdpTabInfo(id, title, url, type, wsUrl));
            }
            return tabs;
        }
        catch
        {
            return [];
        }
    }

    public async Task<string?> CdpSummaryAsync(int port, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        var tabs = await ListCdpTabsAsync(safePort, ct).ConfigureAwait(false);
        if (tabs.Count == 0) return null;

        var sb = new StringBuilder();
        sb.AppendLine($"Browser CDP Tabs (port {safePort}):");
        int count = Math.Min(12, tabs.Count);
        for (int i = 0; i < count; i++)
        {
            var t = tabs[i];
            string redactedTitle = PrivacyRedactor.RedactText(t.Title);
            string title = redactedTitle.Length <= 50 ? redactedTitle : redactedTitle[..50];
            sb.AppendLine($"  Tab {i + 1}: \"{title}\" ({BrowserUrlHelpers.SanitizedTabUrl(t.Url)})");
        }
        return sb.ToString().TrimEnd();
    }

    public async Task<string?> CaptureCdpInteractiveDomAsync(int port, int maxElements = 40, CancellationToken ct = default)
    {
        int cap = Math.Clamp(maxElements, 5, 60);
        string js = $$"""
            (() => {
              const vw = window.innerWidth || 1280, vh = window.innerHeight || 800;
              const nodes = document.querySelectorAll('a,button,input,textarea,select,[role="button"],[contenteditable="true"]');
              const out = [];
              for (const el of nodes) {
                if (out.length >= {{cap}}) break;
                if (el.tagName === 'INPUT' && (el.type || '').toLowerCase() === 'password') continue;
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                if (ac.some(t => t === 'current-password' || t === 'new-password' || t === 'one-time-code' || t === 'cc-number' || t === 'cc-csc')) continue;
                const r = el.getBoundingClientRect();
                if (r.width < 6 || r.height < 6 || r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw) continue;
                const st = window.getComputedStyle(el);
                if (st.visibility === 'hidden' || st.display === 'none' || parseFloat(st.opacity) === 0) continue;
                const label = (el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || el.getAttribute('title') || el.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                if (!label && el.tagName !== 'INPUT' && el.tagName !== 'TEXTAREA') continue;
                out.push(`${el.tagName.toLowerCase()} "${label}" @(${Math.round(r.left + r.width/2)},${Math.round(r.top + r.height/2)}) ${Math.round(r.width)}x${Math.round(r.height)}`);
              }
              return out.join('\n');
            })()
            """;

        string? preferredTitle = _ax.FocusedWindowHint(_ax.GetFrontmostApp().Pid);
        var (ok, fullJson, _) = await SendCdpCommandAsync(
            port,
            tabId: null,
            preferredTitle,
            "Runtime.evaluate",
            new { expression = js, returnByValue = true },
            TimeSpan.FromMilliseconds(1800),
            ct).ConfigureAwait(false);

        if (!ok || string.IsNullOrEmpty(fullJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(fullJson);
            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.TryGetProperty("result", out var inner) &&
                inner.TryGetProperty("value", out var val) &&
                val.ValueKind == JsonValueKind.String)
            {
                string trimmed = PrivacyRedactor.RedactText((val.GetString() ?? string.Empty).Trim());
                return trimmed.Length > 0
                    ? "Interactive Browser DOM (viewport CSS px - reference only; use screenshot px for click/annotate):\n" + trimmed
                    : null;
            }
        }
        catch
        {
        }
        return null;
    }

    public async Task<ToolExecResult> BrowserEvalJsAsync(string script, int? cdpPort = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(script) || script.Contains('\0'))
        {
            return new ToolExecResult(false, "Blocked empty or NUL-containing script");
        }
        if (cdpPort is not { } port)
        {
            return new ToolExecResult(false, "Browser CDP is disabled in Settings");
        }

        string? preferredTitle = _ax.FocusedWindowHint(_ax.GetFrontmostApp().Pid);
        var (ok, fullJson, errOrSummary) = await SendCdpCommandAsync(
            port,
            tabId: null,
            preferredTitle,
            "Runtime.evaluate",
            new { expression = script, returnByValue = true, awaitPromise = true },
            TimeSpan.FromSeconds(3),
            ct).ConfigureAwait(false);

        if (!ok)
        {
            string err = PrivacyRedactor.RedactText(errOrSummary);
            if (err.Length > 3000) err = err[..3000];
            return new ToolExecResult(false, err);
        }
        string output = PrivacyRedactor.RedactText(fullJson ?? errOrSummary);
        if (output.Length > 3000) output = output[..3000];
        return new ToolExecResult(true, output);
    }

    public async Task<byte[]?> CdpCaptureScreenshotAsync(int port, string? tabId = null, CancellationToken ct = default)
    {
        string? preferredTitle = _ax.FocusedWindowHint(_ax.GetFrontmostApp().Pid);
        var (ok, fullJson, _) = await SendCdpCommandAsync(
            port,
            tabId,
            preferredTitle,
            "Page.captureScreenshot",
            new { format = "jpeg", quality = 58 },
            TimeSpan.FromMilliseconds(2500),
            ct).ConfigureAwait(false);

        if (!ok || string.IsNullOrEmpty(fullJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(fullJson);
            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.TryGetProperty("data", out var dataProp) &&
                dataProp.ValueKind == JsonValueKind.String)
            {
                string? b64 = dataProp.GetString();
                return string.IsNullOrEmpty(b64) ? null : Convert.FromBase64String(b64);
            }
        }
        catch
        {
        }
        return null;
    }

    public async Task<bool> CdpDispatchClickAsync(
        int port,
        string tabId,
        double x,
        double y,
        bool doubleClick = false,
        bool rightClick = false,
        CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId) || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        string button = rightClick ? "right" : "left";
        int clicks = doubleClick ? 2 : 1;

        _ = await SendCdpCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        for (int n = 1; n <= clicks; n++)
        {
            var down = await SendCdpCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = n }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (!down.Ok) return false;
            var up = await SendCdpCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = n }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (!up.Ok) return false;
        }
        return true;
    }

    public async Task<bool> CdpInsertTextAsync(int port, string tabId, string text, CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId) || text is null) return false;
        var res = await SendCdpCommandAsync(port, tabId, null, "Input.insertText", new { text }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        return res.Ok;
    }

    public async Task<bool> CdpDispatchKeyAsync(int port, string tabId, string key, CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId) || string.IsNullOrEmpty(key)) return false;
        (string normKey, int vk) = key.Trim().ToLowerInvariant() switch
        {
            "return" or "enter" => ("Enter", 13),
            "escape" or "esc" => ("Escape", 27),
            "tab" => ("Tab", 9),
            "backspace" or "bksp" => ("Backspace", 8),
            "delete" or "del" => ("Delete", 46),
            "space" or " " => (" ", 32),
            "up" or "arrowup" => ("ArrowUp", 38),
            "down" or "arrowdown" => ("ArrowDown", 40),
            "left" or "arrowleft" => ("ArrowLeft", 37),
            "right" or "arrowright" => ("ArrowRight", 39),
            "home" => ("Home", 36),
            "end" => ("End", 35),
            "pageup" => ("PageUp", 33),
            "pagedown" => ("PageDown", 34),
            _ => (key, key.Length == 1 ? char.ToUpperInvariant(key[0]) : 0)
        };

        var down = await SendCdpCommandAsync(port, tabId, null, "Input.dispatchKeyEvent", new { type = "keyDown", key = normKey, windowsVirtualKeyCode = vk }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        if (!down.Ok) return false;
        var up = await SendCdpCommandAsync(port, tabId, null, "Input.dispatchKeyEvent", new { type = "keyUp", key = normKey, windowsVirtualKeyCode = vk }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        return up.Ok;
    }

    public async Task<bool> CdpFocusTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;

        try
        {
            using var resp = await _cdpHttp.GetAsync($"http://127.0.0.1:{safePort}/json/activate/{tabId}", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;

            string browser = DefaultBrowserName();
            string procAlias = browser switch
            {
                "Google Chrome" => "chrome",
                "Brave Browser" => "brave",
                "Microsoft Edge" => "msedge",
                "Mozilla Firefox" => "firefox",
                "Opera" => "opera",
                "Vivaldi" => "vivaldi",
                "Arc" => "arc",
                _ => "msedge"
            };
            _ax.ActivateWindow(IntPtr.Zero, procAlias);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void OpenFileInDefaultEditor(string path)
    {
        string trimmed = (path ?? string.Empty).Trim().Trim('"').Trim();
        if (trimmed.Length == 0 || trimmed.Contains('\0') || trimmed.Any(char.IsControl)) return;
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) return;
        if (trimmed.Contains("..", StringComparison.Ordinal)) return;
        if (!Path.IsPathFullyQualified(trimmed)) return;
        if (trimmed.IndexOf(':', 2) >= 0) return;
        if (trimmed.Length < 4 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/')) return;

        try
        {
            string full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.IndexOf(':', 2) >= 0) return;
            string ext = Path.GetExtension(full);
            if (!AllowedEditorExtensions.Contains(ext)) return;
            if (!File.Exists(full)) return;
            var attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.Directory) != 0) return;
            using var _ = Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public void OpenWindowsMicrophonePrivacySettings()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public void OpenUrlExternal(string url)
    {
        if (!TryNormalizeHttpUrl(url, out string normalized, out _)) return;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public PermissionStatus CheckPermissions()
    {
        bool hasMicDevice = false;
        try
        {
            if (WaveInEvent.DeviceCount > 0)
            {
                hasMicDevice = true;
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                hasMicDevice = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Count > 0;
            }
        }
        catch
        {
        }

        bool micConsentAllowed = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone");
            if (key is not null)
            {
                if (string.Equals(key.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase))
                {
                    micConsentAllowed = false;
                }
                else
                {
                    using var nonPkg = key.OpenSubKey("NonPackaged");
                    if (string.Equals(nonPkg?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase))
                    {
                        micConsentAllowed = false;
                    }
                }
            }
        }
        catch
        {
        }

        bool speechAvailable = false;
        try
        {
            speechAvailable = SpeechRecognitionEngine.InstalledRecognizers().Count > 0;
        }
        catch
        {
        }

        return new PermissionStatus(
            Microphone: hasMicDevice && micConsentAllowed,
            SpeechRecognition: speechAvailable,
            Accessibility: true,
            ScreenRecording: true);
    }

    private async Task<(bool Ok, string? FullJson, string Summary)> SendCdpCommandAsync(
        int port,
        string? tabId,
        string? preferredTitle,
        string method,
        object parameters,
        TimeSpan timeout,
        CancellationToken ct)
    {
        int safePort = ClampPort(port);
        var tabs = await ListCdpTabsAsync(safePort, ct).ConfigureAwait(false);
        CdpTabInfo? targetTab = null;

        if (!string.IsNullOrEmpty(tabId))
        {
            if (!BrowserUrlHelpers.IsValidCdpTabId(tabId))
                return (false, null, "Invalid CDP tab ID");
            targetTab = tabs.FirstOrDefault(t =>
                t.Id == tabId && BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(t.WebSocketDebuggerUrl, safePort));
        }
        else
        {
            targetTab = BrowserUrlHelpers.SelectBestCdpTab(tabs, safePort, preferredTitle);
        }

        if (targetTab is null ||
            string.IsNullOrEmpty(targetTab.WebSocketDebuggerUrl) ||
            !BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(targetTab.WebSocketDebuggerUrl, safePort))
        {
            return (false, null, "No local CDP browser tab available");
        }

        int reqId = (Interlocked.Increment(ref _cdpRequestSeq) & 0x7FFF_FFFF) % 900_000 + 1;
        string payload = JsonSerializer.Serialize(new { id = reqId, method, @params = parameters });
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);

        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await ws.ConnectAsync(new Uri(targetTab.WebSocketDebuggerUrl), timeoutCts.Token).ConfigureAwait(false);
            await ws.SendAsync(payloadBytes, WebSocketMessageType.Text, endOfMessage: true, timeoutCts.Token).ConfigureAwait(false);

            var recvBuf = new byte[16_384];
            using var msgStream = new MemoryStream(16_384);

            while (ws.State == WebSocketState.Open && !timeoutCts.IsCancellationRequested)
            {
                msgStream.SetLength(0);
                WebSocketReceiveResult recv;
                do
                {
                    recv = await ws.ReceiveAsync(recvBuf, timeoutCts.Token).ConfigureAwait(false);
                    if (recv.MessageType == WebSocketMessageType.Close)
                    {
                        return (false, null, "CDP WebSocket closed");
                    }
                    if (msgStream.Length + recv.Count > MaxCdpMessageBytes)
                    {
                        return (false, null, "CDP response exceeded maximum size");
                    }
                    msgStream.Write(recvBuf, 0, recv.Count);
                } while (!recv.EndOfMessage);

                if (recv.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary))
                    continue;

                string rawText = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Length);
                var parsed = BrowserUrlHelpers.ExtractCdpResponse(rawText, reqId, MaxCdpMessageBytes);
                if (!parsed.Matched) continue;

                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        closeCts.CancelAfter(250);
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeCts.Token).ConfigureAwait(false);
                    }
                }
                catch { }

                return parsed.Ok
                    ? (true, rawText, parsed.ValueOrError)
                    : (false, rawText, parsed.ValueOrError);
            }

            return (false, null, "CDP WebSocket closed before reply");
        }
        catch (OperationCanceledException)
        {
            return (false, null, ct.IsCancellationRequested ? "CDP request cancelled" : "CDP command timed out");
        }
        catch (Exception ex)
        {
            return (false, null, $"CDP error: {ex.Message}");
        }
    }

    private bool TryReuseBrowserTabViaUia(string normalizedUrl, string host, bool activateBrowser, out string detail)
    {
        detail = string.Empty;
        bool isRoot = BrowserUrlHelpers.IsRootNavigation(normalizedUrl);
        string normHost = host.Trim().ToLowerInvariant();
        if (normHost.StartsWith("www.", StringComparison.Ordinal) && normHost.IndexOf('.', 4) >= 0)
            normHost = normHost[4..];
        else if (normHost.StartsWith("m.", StringComparison.Ordinal) && normHost.IndexOf('.', 2) >= 0)
            normHost = normHost[2..];
        bool isBareGoogle = normHost == "google.com";
        string[] googleSubAppTitles =
        [
            "gmail", "google mail", "google docs", "google sheets", "google slides", "google meet",
            "google drive", "google calendar", "google maps", "google cloud", "google photos",
            "google keep", "google translate", "google analytics", "google classroom", "google forms",
            "google chat", "google news", "google finance", "google scholar", "google colab", "google play"
        ];
        string hostBrand = normHost.Split('.')[0];

        var processes = Process.GetProcesses();
        try
        {
            foreach (var proc in processes)
            {
                try
                {
                    string pn = PrivacyAppPolicy.NormalizeProcessName(proc.ProcessName);
                    if (!BrowserProcessNames.Contains(pn)) continue;
                    IntPtr hwnd = proc.MainWindowHandle != IntPtr.Zero
                        ? proc.MainWindowHandle
                        : WindowsAccessibilityEngine.FindPrimaryWindowForPid(proc.Id);
                    if (hwnd == IntPtr.Zero) continue;

                    var root = Uia.AutomationElement.FromHandle(hwnd);
                    if (root is null) continue;

                    // Match existing tab item by host/brand name when navigating to root URL.
                    if (isRoot && hostBrand.Length >= 3)
                    {
                        var tabs = root.FindAll(
                            Uia.TreeScope.Descendants,
                            new Uia.PropertyCondition(Uia.AutomationElement.ControlTypeProperty, Uia.ControlType.TabItem));
                        for (int i = 0; i < tabs.Count && i < 40; i++)
                        {
                            var tab = tabs[i];
                            string name = (tab.Current.Name ?? string.Empty).Trim();
                            if (isBareGoogle && googleSubAppTitles.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase)))
                                continue;
                            if (name.Contains(normHost, StringComparison.OrdinalIgnoreCase) ||
                                (hostBrand.Length >= 4 && name.Contains(hostBrand, StringComparison.OrdinalIgnoreCase)))
                            {
                                if (WindowsAccessibilityEngine.TryInvokeElement(tab))
                                {
                                    if (activateBrowser) _ax.ActivateWindow(hwnd);
                                    detail = $"Switched to existing tab: {PrivacyRedactor.RedactText(name)}";
                                    return true;
                                }
                            }
                        }
                    }

                    // If frontmost window is this browser and the top-chrome address bar is on a disposable tab, navigate in place.
                    if (activateBrowser && Win32.GetForegroundWindow() == hwnd)
                    {
                        var winRect = root.Current.BoundingRectangle;
                        if (winRect.IsEmpty || !double.IsFinite(winRect.Top)) continue;

                        var edits = root.FindAll(
                            Uia.TreeScope.Descendants,
                            new Uia.PropertyCondition(Uia.AutomationElement.ControlTypeProperty, Uia.ControlType.Edit));
                        for (int i = 0; i < edits.Count && i < 10; i++)
                        {
                            var edit = edits[i];
                            var eCur = edit.Current;
                            if (eCur.IsPassword) continue;
                            var eRect = eCur.BoundingRectangle;
                            if (eRect.IsEmpty || !double.IsFinite(eRect.Top) || eRect.Top < winRect.Top || eRect.Top > winRect.Top + 140.0)
                                continue;

                            string name = (eCur.Name ?? string.Empty).ToLowerInvariant();
                            string autoId = (eCur.AutomationId ?? string.Empty).Trim();
                            string className = (eCur.ClassName ?? string.Empty).Trim();
                            bool isKnownBrowserBar = KnownAddressBarAutomationIds.Contains(autoId) ||
                                                     className.Equals("OmniboxViewViews", StringComparison.OrdinalIgnoreCase);
                            if (!isKnownBrowserBar &&
                                !name.Contains("address", StringComparison.Ordinal) &&
                                !name.Contains("url", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            if (edit.TryGetCurrentPattern(Uia.ValuePattern.Pattern, out var pat) && pat is Uia.ValuePattern vp && !vp.Current.IsReadOnly)
                            {
                                string curUrl = (vp.Current.Value ?? string.Empty).Trim();
                                bool isExplicitDisposable = curUrl.Length > 0 && BrowserUrlHelpers.IsDisposableBrowserTabUrl(curUrl);
                                if ((isKnownBrowserBar && BrowserUrlHelpers.IsDisposableBrowserTabUrl(curUrl)) || isExplicitDisposable)
                                {
                                    vp.SetValue(normalizedUrl);
                                    try { edit.SetFocus(); } catch { }
                                    _input.PressKey("enter");
                                    detail = $"Navigated active tab to {BrowserUrlHelpers.SanitizedTabUrl(normalizedUrl)}";
                                    return true;
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }
        finally
        {
            foreach (var proc in processes) proc.Dispose();
        }
        return false;
    }

    private static bool TryCloseBrowserTabViaUia(string target, out string closedTitle)
    {
        closedTitle = string.Empty;
        string needle = target.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                              .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
                              .Trim('/');
        string brand = needle.Split('/')[0].Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (brand.Length < 3) return false;

        var processes = Process.GetProcesses();
        try
        {
            foreach (var proc in processes)
            {
                try
                {
                    string pn = PrivacyAppPolicy.NormalizeProcessName(proc.ProcessName);
                    if (!BrowserProcessNames.Contains(pn)) continue;
                    IntPtr hwnd = proc.MainWindowHandle != IntPtr.Zero
                        ? proc.MainWindowHandle
                        : WindowsAccessibilityEngine.FindPrimaryWindowForPid(proc.Id);
                    if (hwnd == IntPtr.Zero) continue;

                    var root = Uia.AutomationElement.FromHandle(hwnd);
                    if (root is null) continue;
                    var tabs = root.FindAll(
                        Uia.TreeScope.Descendants,
                        new Uia.PropertyCondition(Uia.AutomationElement.ControlTypeProperty, Uia.ControlType.TabItem));

                    for (int i = 0; i < tabs.Count && i < 40; i++)
                    {
                        var tab = tabs[i];
                        string name = (tab.Current.Name ?? string.Empty).Trim();
                        if (!name.Contains(target, StringComparison.OrdinalIgnoreCase) &&
                            !name.Contains(brand, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var closeBtn = tab.FindFirst(
                            Uia.TreeScope.Descendants,
                            new Uia.AndCondition(
                                new Uia.PropertyCondition(Uia.AutomationElement.ControlTypeProperty, Uia.ControlType.Button),
                                new Uia.PropertyCondition(Uia.AutomationElement.NameProperty, "Close")));
                        if (closeBtn is not null && WindowsAccessibilityEngine.TryInvokeElement(closeBtn))
                        {
                            closedTitle = PrivacyRedactor.RedactText(name);
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }
        }
        finally
        {
            foreach (var proc in processes) proc.Dispose();
        }
        return false;
    }

    private string? ResolveApplicationTarget(string raw, string canonical)
    {
        if (Path.IsPathRooted(raw))
        {
            return IsAllowedTrustedExePath(raw, out string trustedRooted) ? trustedRooted : null;
        }

        string key = canonical.ToLowerInvariant();
        long now = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_appPathCache.TryGetValue(key, out var cached) && now < cached.ExpiresAt)
            {
                if (IsAllowedLaunchExePath(cached.Target, out string cachedFull))
                {
                    return cachedFull;
                }
            }
        }

        string? found =
            FindInBuiltInAliases(raw, canonical) ??
            FindInAppPathsRegistry(raw, canonical) ??
            FindInStartMenu(raw, canonical) ??
            FindInProgramDirs(raw, canonical) ??
            FindInSystem32(raw, canonical);

        if (found is not null && IsAllowedLaunchExePath(found, out string verified))
        {
            CacheAppTarget(key, verified, now);
            return verified;
        }
        return null;
    }

    private void CacheAppTarget(string key, string target, long now)
    {
        lock (_cacheLock)
        {
            if (_appPathCache.Count >= 128) _appPathCache.Clear();
            _appPathCache[key] = (target, now + AppPathCacheTtlMs);
        }
    }

    private static string? FindInBuiltInAliases(string raw, string canonical)
    {
        if (!BuiltInAppAliases.TryGetValue(raw, out string? exeName) &&
            !BuiltInAppAliases.TryGetValue(canonical, out exeName))
        {
            return null;
        }
        if (string.IsNullOrEmpty(exeName)) return null;

        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string windowsApps = string.IsNullOrEmpty(localAppData)
            ? string.Empty
            : Path.Combine(localAppData, "Microsoft", "WindowsApps");
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var candidates = new List<string>(3);
        if (exeName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(winDir)) candidates.Add(Path.Combine(winDir, "explorer.exe"));
        }
        else if (exeName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(sys32)) candidates.Add(Path.Combine(sys32, @"WindowsPowerShell\v1.0\powershell.exe"));
        }
        else if (exeName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(programFiles)) candidates.Add(Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"));
        }
        else if (exeName.Equals("wt.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(windowsApps)) candidates.Add(Path.Combine(windowsApps, "wt.exe"));
            if (!string.IsNullOrEmpty(sys32)) candidates.Add(Path.Combine(sys32, "wt.exe"));
        }
        else
        {
            if (!string.IsNullOrEmpty(sys32)) candidates.Add(Path.Combine(sys32, exeName));
            if (!string.IsNullOrEmpty(windowsApps)) candidates.Add(Path.Combine(windowsApps, exeName));
        }

        foreach (string candidate in candidates)
        {
            if (IsAllowedLaunchExePath(candidate, out string full))
            {
                return full;
            }
        }
        return null;
    }

    private static string? FindInAppPathsRegistry(string raw, string canonical)
    {
        var candidates = ExpandExeCandidates(raw, canonical);
        RegistryKey[] roots = [Registry.CurrentUser, Registry.LocalMachine];
        foreach (var root in roots)
        {
            try
            {
                using var appPaths = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (appPaths is null) continue;
                foreach (string exe in candidates)
                {
                    using var sub = appPaths.OpenSubKey(exe);
                    string? val = (sub?.GetValue(null) as string)?.Trim().Trim('"');
                    if (IsAllowedTrustedExePath(val, out string full))
                    {
                        return full;
                    }
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private static string? FindInStartMenu(string raw, string canonical)
    {
        string commonStart = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        string[] dirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            string.IsNullOrEmpty(commonStart) ? string.Empty : Path.Combine(commonStart, "Programs")
        ];
        string normRaw = raw.Trim().ToLowerInvariant();
        string normCan = canonical.Trim().ToLowerInvariant();
        string? prefixMatchTarget = null;

        foreach (string dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (string lnk in EnumerateFilesBounded(dir, "*.lnk", maxDepth: 3))
            {
                string stem = Path.GetFileNameWithoutExtension(lnk).Trim().ToLowerInvariant();
                if (stem.Contains("uninstall", StringComparison.Ordinal)) continue;
                bool isExact = stem == normCan || stem == normRaw;
                bool isPrefix = !isExact && prefixMatchTarget is null &&
                                ((normCan.Length >= 3 && stem.StartsWith(normCan, StringComparison.Ordinal)) ||
                                 (normRaw.Length >= 3 && stem.StartsWith(normRaw, StringComparison.Ordinal)));
                if (!isExact && !isPrefix) continue;

                string? target = ResolveShortcutTarget(lnk);
                if (!IsAllowedTrustedExePath(target, out string fullTarget))
                {
                    continue;
                }
                if (isExact) return fullTarget;
                prefixMatchTarget = fullTarget;
            }
        }
        return prefixMatchTarget;
    }

    private static string? ResolveShortcutTarget(string lnkPath)
    {
        return Win32.RunOnSta<string?>(() =>
        {
            object? shellObj = null;
            object? shortcutObj = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType is null) return null;
                shellObj = Activator.CreateInstance(shellType);
                if (shellObj is null) return null;
                shortcutObj = ((dynamic)shellObj).CreateShortcut(lnkPath);
                if (shortcutObj is null) return null;
                string? target = ((dynamic)shortcutObj).TargetPath as string;
                return string.IsNullOrWhiteSpace(target) ? null : target.Trim().Trim('"').Trim();
            }
            catch
            {
                return null;
            }
            finally
            {
                ReleaseComObjectSafe(shortcutObj);
                ReleaseComObjectSafe(shellObj);
            }
        }, null, timeoutMs: 1500);
    }

    private static string? FindInProgramDirs(string raw, string canonical)
    {
        var exeSet = new HashSet<string>(ExpandExeCandidates(raw, canonical), StringComparer.OrdinalIgnoreCase);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string windowsApps = Path.Combine(localAppData, "Microsoft", "WindowsApps");
            if (Directory.Exists(windowsApps))
            {
                foreach (string exePath in EnumerateFilesBounded(windowsApps, "*.exe", maxDepth: 0))
                {
                    string fileName = Path.GetFileName(exePath);
                    if (exeSet.Contains(fileName) && IsAllowedTrustedExePath(exePath, out string full))
                    {
                        return full;
                    }
                }
            }
        }
        string[] dirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            string.IsNullOrEmpty(localAppData) ? string.Empty : Path.Combine(localAppData, "Programs")
        ];

        foreach (string dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (string exePath in EnumerateFilesBounded(dir, "*.exe", maxDepth: 2))
            {
                string fileName = Path.GetFileName(exePath);
                if (fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("update.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (exeSet.Contains(fileName) && IsAllowedTrustedExePath(exePath, out string full))
                {
                    return full;
                }
            }
        }
        return null;
    }

    private static string? FindInSystem32(string raw, string canonical)
    {
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (string.IsNullOrEmpty(sys32)) return null;
        foreach (string exe in ExpandExeCandidates(raw, canonical))
        {
            if (exe.Contains(Path.DirectorySeparatorChar) || exe.Contains(Path.AltDirectorySeparatorChar) || exe.Contains(':'))
                continue;
            string candidate = Path.Combine(sys32, exe);
            if (IsAllowedTrustedExePath(candidate, out string full)) return full;
        }
        return null;
    }

    private static bool IsAllowedLaunchExePath(string? candidate, out string fullPath) =>
        IsAllowedTrustedExePath(candidate, out fullPath) || IsWindowsExplorerPath(candidate, out fullPath);

    private static bool IsWindowsExplorerPath(string? candidate, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        string p = candidate.Trim().Trim('"').Trim();
        if (p.Length < 4 || p.Contains('\0') || p.Any(char.IsControl) || p.Contains("..", StringComparison.Ordinal) || p.IndexOf(':', 2) >= 0)
            return false;
        if (!Path.IsPathFullyQualified(p)) return false;
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(winDir)) return false;
        try
        {
            string expected = Path.GetFullPath(Path.Combine(winDir, "explorer.exe"));
            string resolved = Path.GetFullPath(p);
            if (resolved.Equals(expected, StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
            {
                fullPath = resolved;
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool IsAllowedTrustedExePath(string? candidate, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        string p = candidate.Trim().Trim('"').Trim();
        if (p.Length < 4 || p.Contains('\0') || p.Any(char.IsControl)) return false;
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal)) return false;
        if (p.Contains("..", StringComparison.Ordinal)) return false;
        if (!Path.IsPathFullyQualified(p)) return false;
        if (p.IndexOf(':', 2) >= 0) return false;
        if (!char.IsAsciiLetter(p[0]) || p[1] != ':' || (p[2] != '\\' && p[2] != '/')) return false;

        string resolved;
        try
        {
            resolved = Path.GetFullPath(p);
        }
        catch
        {
            return false;
        }

        if (resolved.IndexOf(':', 2) >= 0) return false;
        if (!resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;

        bool inTrustedRoot = false;
        foreach (string root in GetTrustedAppRoots())
        {
            if (resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                inTrustedRoot = true;
                break;
            }
        }
        if (!inTrustedRoot || !File.Exists(resolved)) return false;

        fullPath = resolved;
        return true;
    }

    private static List<string> GetTrustedAppRoots()
    {
        var roots = new List<string>(5);
        static void AddRoot(List<string> list, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                list.Add(full);
            }
            catch
            {
            }
        }

        AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            AddRoot(roots, Path.Combine(localAppData, "Programs"));
            AddRoot(roots, Path.Combine(localAppData, "Microsoft", "WindowsApps"));
        }
        AddRoot(roots, Environment.GetFolderPath(Environment.SpecialFolder.System));
        return roots;
    }

    private static void ReleaseComObjectSafe(object? comObj)
    {
        if (comObj is null) return;
        try
        {
            if (Marshal.IsComObject(comObj))
            {
                Marshal.FinalReleaseComObject(comObj);
            }
        }
        catch
        {
        }
    }

    private static IEnumerable<string> EnumerateFilesBounded(string root, string pattern, int maxDepth)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            string[] files;
            try { files = Directory.GetFiles(dir, pattern); }
            catch { continue; }

            foreach (string f in files) yield return f;
            if (depth >= maxDepth) continue;

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (string sd in subDirs) queue.Enqueue((sd, depth + 1));
        }
    }

    private bool TryLaunchStoreApp(
        string raw,
        string canonical,
        IReadOnlySet<string> excluded,
        out ToolExecResult result)
    {
        result = default!;
        var match = BrowserUrlHelpers.SelectBestStoreAppAumid(GetStoreAppsFolderItems(), raw, canonical);
        if (match is null) return false;

        var (displayName, aumid) = match.Value;
        string pkgPrefix = aumid.Split('!')[0];
        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(displayName) ||
            PrivacyAppPolicy.IsSystemSecurityOrSelf(pkgPrefix) ||
            PrivacyAppPolicy.IsPrivacyBlocked(displayName, pkgPrefix, excluded) ||
            PrivacyAppPolicy.IsPrivacyBlocked(canonical, pkgPrefix, excluded))
        {
            result = new ToolExecResult(false, $"Blocked by Privacy Shield: {canonical}");
            return true;
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string explorerCandidate = string.IsNullOrEmpty(winDir) ? string.Empty : Path.Combine(winDir, "explorer.exe");
        if (!IsWindowsExplorerPath(explorerCandidate, out string explorerPath))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = explorerPath,
                UseShellExecute = false
            };
            psi.ArgumentList.Add($"shell:AppsFolder\\{aumid}");
            using var proc = Process.Start(psi);
            result = proc is not null
                ? new ToolExecResult(true, $"Opened {displayName}")
                : new ToolExecResult(false, $"Could not open '{canonical}'");
            return true;
        }
        catch (Exception ex)
        {
            result = new ToolExecResult(false, $"Could not open '{canonical}': {ex.Message}");
            return true;
        }
    }

    private List<(string Name, string Path)> GetStoreAppsFolderItems()
    {
        long now = Environment.TickCount64;
        lock (_cacheLock)
        {
            if (_storeAppsCache is { } cached && now < cached.ExpiresAt)
            {
                return cached.Items;
            }
        }

        var items = Win32.RunOnSta(() =>
        {
            var list = new List<(string Name, string Path)>();
            object? shellObj = null;
            object? folderObj = null;
            object? itemsObj = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null) return list;
                shellObj = Activator.CreateInstance(shellType);
                if (shellObj is null) return list;
                folderObj = ((dynamic)shellObj).NameSpace("shell:AppsFolder");
                if (folderObj is null) return list;
                itemsObj = ((dynamic)folderObj).Items();
                if (itemsObj is null) return list;
                int count = (int)((dynamic)itemsObj).Count;
                int cap = Math.Min(count, 400);
                for (int i = 0; i < cap; i++)
                {
                    object? itemObj = null;
                    try
                    {
                        itemObj = ((dynamic)itemsObj).Item(i);
                        if (itemObj is null) continue;
                        string? name = ((dynamic)itemObj).Name as string;
                        string? path = ((dynamic)itemObj).Path as string;
                        if (!string.IsNullOrWhiteSpace(name) &&
                            BrowserUrlHelpers.TryValidateStoreAppUserModelId(path, out string aumid))
                        {
                            list.Add((name.Trim(), aumid));
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        ReleaseComObjectSafe(itemObj);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseComObjectSafe(itemsObj);
                ReleaseComObjectSafe(folderObj);
                ReleaseComObjectSafe(shellObj);
            }
            return list;
        }, new List<(string Name, string Path)>(), timeoutMs: 2000);

        lock (_cacheLock)
        {
            _storeAppsCache = (items, now + AppPathCacheTtlMs);
        }
        return items;
    }

    private static List<string> ExpandExeCandidates(string raw, string canonical)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string s)
        {
            string t = s.Trim();
            if (t.Length == 0) return;
            set.Add(t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t : t + ".exe");
        }

        Add(raw);
        Add(canonical);
        Add(canonical.Replace(" ", string.Empty, StringComparison.Ordinal));
        switch (canonical.ToLowerInvariant())
        {
            case "google chrome": Add("chrome"); break;
            case "brave browser": Add("brave"); break;
            case "microsoft edge": Add("msedge"); break;
            case "firefox" or "mozilla firefox": Add("firefox"); break;
            case "visual studio code": Add("code"); break;
            case "microsoft word": Add("winword"); break;
            case "microsoft excel": Add("excel"); break;
            case "microsoft powerpoint": Add("powerpnt"); break;
            case "microsoft outlook": Add("outlook"); Add("olk"); break;
            case "microsoft teams": Add("ms-teams"); Add("teams"); break;
            case "windows terminal": Add("wt"); break;
            case "whatsapp": Add("whatsapp"); break;
            case "spotify": Add("spotify"); break;
            case "discord": Add("discord"); break;
            case "telegram": Add("telegram"); break;
        }
        return [.. set];
    }

    private static HashSet<string> ExpandProcessAliases(string normRaw, string normCan)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normRaw, normCan };
        foreach (string exe in ExpandExeCandidates(normRaw, normCan))
        {
            set.Add(PrivacyAppPolicy.NormalizeProcessName(exe));
        }
        return set;
    }

    private static bool TryNormalizeHttpUrl(string raw, out string normalized, out string host)
    {
        normalized = string.Empty;
        host = string.Empty;
        string s = (raw ?? string.Empty).Trim();
        if (s.Length == 0 || s.Contains('\0') || s.Any(char.IsControl) || s.Any(char.IsWhiteSpace))
        {
            return false;
        }
        if (!s.Contains("://", StringComparison.Ordinal))
        {
            if (s.Contains(':')) return false; // Reject non-HTTP schemes like javascript:, file:, ms-settings:.
            s = "https://" + s;
        }
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (PrivacyRedactor.ContainsSecret(s) || PrivacyRedactor.ContainsSecret(uri.AbsoluteUri)) return false;
        normalized = uri.AbsoluteUri;
        host = uri.Host.ToLowerInvariant();
        return true;
    }

    private static async Task<byte[]> ReadStreamCappedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(4096, maxBytes));
        var buf = new byte[4096];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                int remaining = maxBytes - (int)ms.Length;
                if (remaining > 0)
                {
                    ms.Write(buf, 0, Math.Min(read, remaining));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        return ms.ToArray();
    }

    private static string GetJsonString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? string.Empty) : string.Empty;

    private static int ClampPort(int port) => Math.Clamp(port, 1024, 65535);

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; }
        catch { return true; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cdpHttp.Dispose();
    }
}
