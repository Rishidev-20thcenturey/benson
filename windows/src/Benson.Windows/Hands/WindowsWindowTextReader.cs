using System.Diagnostics;
using System.Text.Json;
using Benson.Core.Abstractions;
using Benson.Core.Brain;
using Benson.Core.Security;
using Benson.Windows.Native;
using Uia = System.Windows.Automation;

namespace Benson.Windows.Hands;

/// <summary>
/// Reads visible text from the focused Windows application via UI Automation
/// (<see cref="Uia.TextPattern"/>, <see cref="Uia.ValuePattern"/>, and bounded reading-order tree walk),
/// with Chrome DevTools Protocol (<see cref="WindowTextReaderHelpers.PageTextScript"/>) fallback for browsers.
/// Enforces Privacy Shield app exclusions, secure-input checks, sensitive-field skipping, and secret redaction.
/// </summary>
public sealed class WindowsWindowTextReader : IWindowTextReader
{
    private const int MaxVisitedNodes = 900;
    private const int MaxTreeDepth = 16;
    private const long WalkDeadlineMs = 600;
    private const int SafeCdpPageChars = 2700;

    private static readonly string[] SensitiveFieldHints =
    [
        "password", "passcode", "pin", "cvv", "cvc", "otp",
        "secret", "api key", "private key", "token"
    ];

    private static readonly HashSet<int> SkippedChromeTypes =
    [
        Uia.ControlType.TitleBar.Id,
        Uia.ControlType.MenuBar.Id,
        Uia.ControlType.ScrollBar.Id,
        Uia.ControlType.Thumb.Id,
        Uia.ControlType.Separator.Id
    ];

    private static readonly HashSet<int> ContainerTypes =
    [
        Uia.ControlType.Window.Id,
        Uia.ControlType.Pane.Id,
        Uia.ControlType.Document.Id,
        Uia.ControlType.Group.Id,
        Uia.ControlType.Custom.Id,
        Uia.ControlType.List.Id,
        Uia.ControlType.Table.Id,
        Uia.ControlType.Tree.Id,
        Uia.ControlType.Tab.Id,
        Uia.ControlType.DataGrid.Id
    ];

    private static readonly HashSet<int> ReadableTextTypes =
    [
        Uia.ControlType.Text.Id,
        Uia.ControlType.Edit.Id,
        Uia.ControlType.Document.Id,
        Uia.ControlType.ListItem.Id,
        Uia.ControlType.DataItem.Id,
        Uia.ControlType.TreeItem.Id,
        Uia.ControlType.Hyperlink.Id,
        Uia.ControlType.HeaderItem.Id,
        Uia.ControlType.TabItem.Id,
        Uia.ControlType.CheckBox.Id,
        Uia.ControlType.RadioButton.Id,
        Uia.ControlType.ComboBox.Id,
        Uia.ControlType.Button.Id
    ];

    private readonly IAccessibilityEngine _ax;
    private readonly ISystemToolsEngine _tools;
    private readonly Func<bool>? _isBrowserCdpEnabled;
    private readonly Func<int>? _getCdpPort;

    public WindowsWindowTextReader(
        IAccessibilityEngine ax,
        ISystemToolsEngine tools,
        Func<bool>? isBrowserCdpEnabled = null,
        Func<int>? getCdpPort = null)
    {
        _ax = ax ?? throw new ArgumentNullException(nameof(ax));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _isBrowserCdpEnabled = isBrowserCdpEnabled;
        _getCdpPort = getCdpPort;
    }

    public async Task<string?> ReadFocusedWindowTextAsync(
        string? scope,
        int maxChars,
        bool privacyShieldEnabled,
        IReadOnlyCollection<string> excludedApps,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        int cap = Math.Clamp(maxChars <= 0 ? WindowTextReaderHelpers.DefaultMaxChars : maxChars, 200, 32_000);
        var parsedScope = WindowTextReaderHelpers.ParseScope(scope);

        var front = _ax.GetFrontmostApp();
        if (front.Pid <= 0 || front.MainWindowHandle == IntPtr.Zero)
        {
            return null;
        }

        string winTitle = Win32.ReadWindowText(front.MainWindowHandle);
        var excludedSet = excludedApps is IReadOnlySet<string> existingSet
            ? existingSet
            : new HashSet<string>(excludedApps ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(front.ProcessName, front.Pid))
        {
            return null;
        }

        if (privacyShieldEnabled)
        {
            if (PrivacyAppPolicy.IsPrivacyBlocked(front.AppName, front.ProcessName, excludedSet) ||
                (!string.IsNullOrEmpty(winTitle) && PrivacyAppPolicy.IsPrivacyBlocked(winTitle, front.ProcessName, excludedSet)))
            {
                return null;
            }
            if (_ax.IsSecureInputEnabled())
            {
                return null;
            }
        }

        string appLabel = !string.IsNullOrWhiteSpace(front.AppName) ? front.AppName : front.ProcessName;

        if (parsedScope == ReadTextScope.Selection)
        {
            string? selected = _ax.ReadSelectedTextIfSafe();
            if (string.IsNullOrWhiteSpace(selected))
            {
                return null;
            }

            var (selText, selTruncated) = WindowTextReaderHelpers.Assemble([selected], cap, privacyShieldEnabled);
            if (string.IsNullOrWhiteSpace(selText))
            {
                return null;
            }

            return WindowTextReaderHelpers.Formatted(
                new WindowTextReadResult(true, selText, "selection", selTruncated),
                appLabel,
                winTitle,
                privacyShieldEnabled);
        }

        bool isBrowser = SafetyGate.IsBrowserApp(front.AppName) || SafetyGate.IsBrowserApp(front.ProcessName);
        bool cdpReady = isBrowser && (_isBrowserCdpEnabled?.Invoke() ?? false);

        if (parsedScope == ReadTextScope.Page && cdpReady)
        {
            var cdpFirst = await TryReadViaCdpAsync(cap, privacyShieldEnabled, ct).ConfigureAwait(false);
            if (cdpFirst is { Ok: true } && !string.IsNullOrWhiteSpace(cdpFirst.Text))
            {
                return WindowTextReaderHelpers.Formatted(cdpFirst, appLabel, winTitle, privacyShieldEnabled);
            }
        }

        var uiaResult = await Task.Run(
            () => ReadViaUiAutomation(front.MainWindowHandle, front.Pid, parsedScope, cap, privacyShieldEnabled, ct),
            ct).ConfigureAwait(false);

        if (uiaResult is { Ok: true } && uiaResult.Text.Length >= 40)
        {
            return WindowTextReaderHelpers.Formatted(uiaResult, appLabel, winTitle, privacyShieldEnabled);
        }

        if (cdpReady)
        {
            var cdpFallback = await TryReadViaCdpAsync(cap, privacyShieldEnabled, ct).ConfigureAwait(false);
            if (cdpFallback is { Ok: true } &&
                cdpFallback.Text.Length > (uiaResult?.Text.Length ?? 0))
            {
                return WindowTextReaderHelpers.Formatted(cdpFallback, appLabel, winTitle, privacyShieldEnabled);
            }
        }

        if (uiaResult is { Ok: true } && !string.IsNullOrWhiteSpace(uiaResult.Text))
        {
            return WindowTextReaderHelpers.Formatted(uiaResult, appLabel, winTitle, privacyShieldEnabled);
        }

        return null;
    }

    private WindowTextReadResult? ReadViaUiAutomation(
        IntPtr windowHandle,
        int expectedPid,
        ReadTextScope scope,
        int maxChars,
        bool redactSecrets,
        CancellationToken ct)
    {
        var fragments = new List<string>(64);
        int collectedChars = 0;
        int rawBudget = maxChars + 2048;

        // 1. Check focused control first for Document/Edit TextPattern or ValuePattern.
        try
        {
            var focused = Uia.AutomationElement.FocusedElement;
            if (focused is not null && !ct.IsCancellationRequested)
            {
                var fCur = focused.Current;
                if (!IsSensitiveElement(fCur))
                {
                    int fPid = fCur.ProcessId;
                    bool sameApp = fPid == expectedPid || IsSameNativeWindow(focused, windowHandle);
                    if (sameApp)
                    {
                        string? direct = TryReadTextPattern(focused, rawBudget) ?? TryReadValuePattern(focused);
                        if (!string.IsNullOrWhiteSpace(direct))
                        {
                            if (scope == ReadTextScope.Document && direct.Length >= 40)
                            {
                                var (docText, docTrunc) = WindowTextReaderHelpers.Assemble([direct], maxChars, redactSecrets);
                                if (!string.IsNullOrWhiteSpace(docText))
                                {
                                    return new WindowTextReadResult(true, docText, "uia-document", docTrunc);
                                }
                            }
                            fragments.Add(direct);
                            collectedChars += direct.Length;
                        }
                    }
                }
            }
        }
        catch
        {
            // Continue with full window walk.
        }

        // 2. Depth-first reading-order walk of the foreground window's UI Automation tree.
        if (collectedChars < rawBudget && !ct.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            int visited = 0;

            try
            {
                var root = Uia.AutomationElement.FromHandle(windowHandle);
                if (root is not null)
                {
                    var walker = Uia.TreeWalker.ControlViewWalker;
                    var stack = new Stack<(Uia.AutomationElement Element, int Depth)>(64);
                    stack.Push((root, 0));

                    while (stack.Count > 0 &&
                           visited < MaxVisitedNodes &&
                           collectedChars < rawBudget &&
                           sw.ElapsedMilliseconds < WalkDeadlineMs &&
                           !ct.IsCancellationRequested)
                    {
                        var (el, depth) = stack.Pop();
                        visited++;

                        Uia.AutomationElement.AutomationElementInformation cur;
                        try
                        {
                            cur = el.Current;
                        }
                        catch
                        {
                            continue;
                        }

                        int typeId = cur.ControlType.Id;
                        if (depth > 0 && SkippedChromeTypes.Contains(typeId))
                        {
                            continue;
                        }

                        if (IsSensitiveElement(cur))
                        {
                            continue;
                        }

                        bool isOffscreen = false;
                        try { isOffscreen = cur.IsOffscreen; } catch { }
                        if (depth > 0 && isOffscreen && !ContainerTypes.Contains(typeId))
                        {
                            continue;
                        }

                        bool skipChildren = false;
                        if (depth > 0 && ReadableTextTypes.Contains(typeId))
                        {
                            if (typeId == Uia.ControlType.Document.Id || typeId == Uia.ControlType.Edit.Id)
                            {
                                string? docOrEditText = TryReadTextPattern(el, rawBudget - collectedChars)
                                                        ?? TryReadValuePattern(el);
                                if (!string.IsNullOrWhiteSpace(docOrEditText))
                                {
                                    fragments.Add(docOrEditText);
                                    collectedChars += docOrEditText.Length;
                                    if (typeId == Uia.ControlType.Document.Id && docOrEditText.Length >= 80)
                                    {
                                        skipChildren = true;
                                    }
                                }
                                else if (!string.IsNullOrWhiteSpace(cur.Name))
                                {
                                    fragments.Add(cur.Name);
                                    collectedChars += cur.Name.Length;
                                }
                            }
                            else
                            {
                                string? name = cur.Name;
                                if (!string.IsNullOrWhiteSpace(name))
                                {
                                    fragments.Add(name);
                                    collectedChars += name.Length;
                                }

                                string? val = TryReadValuePattern(el);
                                if (!string.IsNullOrWhiteSpace(val) &&
                                    !string.Equals(val, name, StringComparison.Ordinal))
                                {
                                    fragments.Add(val);
                                    collectedChars += val.Length;
                                }
                            }
                        }

                        if (!skipChildren && depth < MaxTreeDepth && collectedChars < rawBudget)
                        {
                            var children = new List<Uia.AutomationElement>();
                            try
                            {
                                var child = walker.GetFirstChild(el);
                                int siblingGuard = 0;
                                while (child is not null && siblingGuard < 200 && sw.ElapsedMilliseconds < WalkDeadlineMs)
                                {
                                    children.Add(child);
                                    siblingGuard++;
                                    child = walker.GetNextSibling(child);
                                }
                            }
                            catch
                            {
                            }

                            // Push in reverse order so DFS visits children in natural top-to-bottom reading order.
                            for (int i = children.Count - 1; i >= 0; i--)
                            {
                                stack.Push((children[i], depth + 1));
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (fragments.Count == 0)
        {
            return null;
        }

        var (assembled, truncated) = WindowTextReaderHelpers.Assemble(fragments, maxChars, redactSecrets);
        if (string.IsNullOrWhiteSpace(assembled))
        {
            return null;
        }

        return new WindowTextReadResult(true, assembled, "ui-automation", truncated);
    }

    private async Task<WindowTextReadResult?> TryReadViaCdpAsync(
        int maxChars,
        bool redactSecrets,
        CancellationToken ct)
    {
        try
        {
            int port = Math.Clamp(_getCdpPort?.Invoke() ?? 9222, 1024, 65535);
            int scriptMax = Math.Min(maxChars, SafeCdpPageChars);
            string script = WindowTextReaderHelpers.PageTextScript(scriptMax);
            var res = await _tools.BrowserEvalJsAsync(script, cdpPort: port, ct: ct).ConfigureAwait(false);
            if (!res.Ok || string.IsNullOrWhiteSpace(res.Output))
            {
                return null;
            }

            string? extracted = TryExtractCdpStringValue(res.Output);
            if (string.IsNullOrWhiteSpace(extracted))
            {
                return null;
            }

            var (assembled, truncated) = WindowTextReaderHelpers.Assemble([extracted], maxChars, redactSecrets);
            if (string.IsNullOrWhiteSpace(assembled))
            {
                return null;
            }

            bool wasCapped = truncated || extracted.Length >= scriptMax;
            return new WindowTextReadResult(true, assembled, "browser-cdp", wasCapped);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractCdpStringValue(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                return root.GetString();
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("result", out var r1))
            {
                if (r1.ValueKind == JsonValueKind.Object &&
                    r1.TryGetProperty("result", out var r2) &&
                    r2.ValueKind == JsonValueKind.Object &&
                    r2.TryGetProperty("value", out var v2) &&
                    v2.ValueKind == JsonValueKind.String)
                {
                    return v2.GetString();
                }

                if (r1.ValueKind == JsonValueKind.Object &&
                    r1.TryGetProperty("value", out var v1) &&
                    v1.ValueKind == JsonValueKind.String)
                {
                    return v1.GetString();
                }
            }
        }
        catch
        {
            // Fall through to best-effort extraction if upstream output was clipped at 3000 chars.
        }

        const string marker = "\"value\":\"";
        int idx = rawJson.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            string tail = rawJson[(idx + marker.Length)..];
            int end = tail.LastIndexOf('"');
            if (end > 0) tail = tail[..end];
            return tail
                .Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\r", "\r", StringComparison.Ordinal)
                .Replace("\\t", "\t", StringComparison.Ordinal)
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        return null;
    }

    private static string? TryReadTextPattern(Uia.AutomationElement el, int maxChars)
    {
        try
        {
            if (el.TryGetCurrentPattern(Uia.TextPattern.Pattern, out var pat) && pat is Uia.TextPattern tp)
            {
                int limit = Math.Clamp(maxChars, 128, 32_000);
                string? text = tp.DocumentRange?.GetText(limit);
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? TryReadValuePattern(Uia.AutomationElement el)
    {
        try
        {
            if (el.TryGetCurrentPattern(Uia.ValuePattern.Pattern, out var pat) && pat is Uia.ValuePattern vp)
            {
                string? val = vp.Current.Value;
                return string.IsNullOrWhiteSpace(val) ? null : val;
            }
        }
        catch
        {
        }
        return null;
    }

    private static bool IsSameNativeWindow(Uia.AutomationElement el, IntPtr rootHwnd)
    {
        try
        {
            int native = el.Current.NativeWindowHandle;
            if (native == 0) return false;
            var hwnd = new IntPtr(native);
            if (hwnd == rootHwnd) return true;
            var ancestor = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
            return ancestor == rootHwnd;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSensitiveElement(Uia.AutomationElement.AutomationElementInformation cur)
    {
        try
        {
            if (cur.IsPassword) return true;
        }
        catch
        {
            return true;
        }

        foreach (string? raw in new[] { cur.Name, cur.AutomationId, cur.HelpText })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string low = raw.Trim().ToLowerInvariant();
            foreach (string hint in SensitiveFieldHints)
            {
                if (hint == "pin")
                {
                    if (SafetyGate.ContainsWholePhrase(hint, low)) return true;
                }
                else if (low.Contains(hint, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
