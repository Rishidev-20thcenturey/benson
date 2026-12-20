using System.Text.Json;
using Benson.Core.Abstractions;
using Benson.Core.Brain;
using Benson.Core.Security;

namespace Benson.Linux.Platform.AtSpi;

/// <summary>
/// read_text on Linux: the selection or the front window's text through AT-SPI, with the loopback browser
/// bridge (CDP) for web pages when it is enabled. Same scopes, redaction and formatting as Windows.
/// </summary>
internal sealed class LinuxWindowTextReader : IWindowTextReader
{
    private const int SafeCdpPageChars = 24_000;

    private readonly LinuxAccessibilityEngine _ax;
    private readonly ISystemToolsEngine _tools;
    private readonly Func<bool> _isCdpEnabled;
    private readonly Func<int> _cdpPort;

    public LinuxWindowTextReader(LinuxAccessibilityEngine ax, ISystemToolsEngine tools, Func<bool> isCdpEnabled, Func<int> cdpPort)
    {
        _ax = ax;
        _tools = tools;
        _isCdpEnabled = isCdpEnabled;
        _cdpPort = cdpPort;
    }

    public async Task<string?> ReadFocusedWindowTextAsync(string? scope, int maxChars, bool privacyShieldEnabled, IReadOnlyCollection<string> excludedApps, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int cap = Math.Clamp(maxChars <= 0 ? WindowTextReaderHelpers.DefaultMaxChars : maxChars, 200, 32_000);
        var parsed = WindowTextReaderHelpers.ParseScope(scope);
        var front = _ax.GetFrontmostApp();
        if (front.Pid <= 0) return null;
        string title = _ax.FocusedWindowHint(front.Pid);
        var excluded = excludedApps as IReadOnlySet<string> ?? new HashSet<string>(excludedApps ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(front.ProcessName, front.Pid)) return null;
        if (privacyShieldEnabled)
        {
            if (PrivacyAppPolicy.IsPrivacyBlocked(front.AppName, front.ProcessName, excluded) ||
                (!string.IsNullOrEmpty(title) && PrivacyAppPolicy.IsPrivacyBlocked(title, front.ProcessName, excluded)))
                return null;
            if (_ax.IsSecureInputEnabled()) return null;
        }
        string appLabel = !string.IsNullOrWhiteSpace(front.AppName) ? front.AppName : front.ProcessName;

        if (parsed == ReadTextScope.Selection)
        {
            string? selected = _ax.ReadSelectedTextIfSafe();
            if (string.IsNullOrWhiteSpace(selected)) return null;
            var (selText, selTrunc) = WindowTextReaderHelpers.Assemble([selected], cap, privacyShieldEnabled);
            return string.IsNullOrWhiteSpace(selText)
                ? null
                : WindowTextReaderHelpers.Formatted(new WindowTextReadResult(true, selText, "selection", selTrunc), appLabel, title, privacyShieldEnabled);
        }

        bool isBrowser = SafetyGate.IsBrowserApp(front.AppName) || SafetyGate.IsBrowserApp(front.ProcessName);
        bool cdpReady = isBrowser && _isCdpEnabled();
        if (parsed == ReadTextScope.Page && cdpReady)
        {
            var viaCdp = await TryReadViaCdpAsync(cap, privacyShieldEnabled, ct).ConfigureAwait(false);
            if (viaCdp is { Ok: true }) return WindowTextReaderHelpers.Formatted(viaCdp, appLabel, title, privacyShieldEnabled);
        }

        string? raw = null;
        try { raw = await _ax.ReadFrontmostDocumentTextAsync(cap + 2048, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { }

        WindowTextReadResult? atspi = null;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var (text, truncated) = WindowTextReaderHelpers.Assemble(raw.Split('\n'), cap, privacyShieldEnabled);
            if (!string.IsNullOrWhiteSpace(text)) atspi = new WindowTextReadResult(true, text, "at-spi", truncated);
        }
        if (atspi is { Text.Length: >= 40 }) return WindowTextReaderHelpers.Formatted(atspi, appLabel, title, privacyShieldEnabled);

        if (cdpReady)
        {
            var viaCdp = await TryReadViaCdpAsync(cap, privacyShieldEnabled, ct).ConfigureAwait(false);
            if (viaCdp is { Ok: true } && viaCdp.Text.Length > (atspi?.Text.Length ?? 0))
                return WindowTextReaderHelpers.Formatted(viaCdp, appLabel, title, privacyShieldEnabled);
        }
        return atspi is not null ? WindowTextReaderHelpers.Formatted(atspi, appLabel, title, privacyShieldEnabled) : null;
    }

    private async Task<WindowTextReadResult?> TryReadViaCdpAsync(int maxChars, bool redact, CancellationToken ct)
    {
        try
        {
            int port = Math.Clamp(_cdpPort(), 1024, 65535);
            int scriptMax = Math.Min(maxChars, SafeCdpPageChars);
            var res = await _tools.BrowserEvalJsAsync(WindowTextReaderHelpers.PageTextScript(scriptMax), cdpPort: port, ct: ct).ConfigureAwait(false);
            if (!res.Ok || string.IsNullOrWhiteSpace(res.Output)) return null;
            string? extracted = ExtractCdpString(res.Output);
            if (string.IsNullOrWhiteSpace(extracted)) return null;
            var (text, truncated) = WindowTextReaderHelpers.Assemble([extracted], maxChars, redact);
            return string.IsNullOrWhiteSpace(text) ? null : new WindowTextReadResult(true, text, "browser-cdp", truncated || extracted.Length >= scriptMax);
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractCdpString(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String) return root.GetString();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var r1) && r1.ValueKind == JsonValueKind.Object)
            {
                if (r1.TryGetProperty("result", out var r2) && r2.ValueKind == JsonValueKind.Object &&
                    r2.TryGetProperty("value", out var v2) && v2.ValueKind == JsonValueKind.String)
                    return v2.GetString();
                if (r1.TryGetProperty("value", out var v1) && v1.ValueKind == JsonValueKind.String)
                    return v1.GetString();
            }
        }
        catch
        {
        }
        return null;
    }
}
