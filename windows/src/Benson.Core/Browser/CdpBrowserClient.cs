using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Browser;

/// <summary>
/// Hardened loopback Chrome DevTools Protocol client shared by the desktop apps: lists page tabs on
/// 127.0.0.1, sends one command per short-lived WebSocket, and caps every response. Only local
/// <c>ws://127.0.0.1:port/</c> debugger URLs are ever contacted.
/// </summary>
public sealed class CdpBrowserClient : IDisposable
{
    public const int MaxCdpJsonBytes = 2 * 1024 * 1024;
    public const int MaxCdpMessageBytes = 8 * 1024 * 1024;

    private readonly HttpClient _http;
    private int _requestSeq;
    private bool _disposed;

    public CdpBrowserClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    public static int ClampPort(int port) => Math.Clamp(port, 1024, 65535);

    public async Task<IReadOnlyList<CdpTabInfo>> ListTabsAsync(int port, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        try
        {
            using var resp = await _http.GetAsync(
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
            return ParseTabList(json);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Parses a <c>/json</c> listing into page tabs with valid IDs.</summary>
    public static IReadOnlyList<CdpTabInfo> ParseTabList(string json)
    {
        try
        {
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

    public async Task<string?> SummaryAsync(int port, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        var tabs = await ListTabsAsync(safePort, ct).ConfigureAwait(false);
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

    public async Task<string?> CaptureInteractiveDomAsync(int port, string? preferredTitle, int maxElements = 40, CancellationToken ct = default)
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

        var (ok, fullJson, _) = await SendCommandAsync(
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

    public async Task<ToolExecResult> EvalJsAsync(string script, int? cdpPort, string? preferredTitle, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(script) || script.Contains('\0'))
        {
            return new ToolExecResult(false, "Blocked empty or NUL-containing script");
        }
        if (cdpPort is not { } port)
        {
            return new ToolExecResult(false, "Browser CDP is disabled in Settings");
        }

        var (ok, fullJson, errOrSummary) = await SendCommandAsync(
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

    public async Task<byte[]?> CaptureScreenshotAsync(int port, string? tabId, string? preferredTitle, CancellationToken ct = default)
    {
        var (ok, fullJson, _) = await SendCommandAsync(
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

    public async Task<bool> DispatchClickAsync(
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

        _ = await SendCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        for (int n = 1; n <= clicks; n++)
        {
            var down = await SendCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = n }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (!down.Ok) return false;
            var up = await SendCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = n }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (!up.Ok) return false;
        }
        return true;
    }

    public async Task<bool> InsertTextAsync(int port, string tabId, string text, CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId) || text is null) return false;
        var res = await SendCommandAsync(port, tabId, null, "Input.insertText", new { text }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        return res.Ok;
    }

    public async Task<bool> DispatchKeyAsync(int port, string tabId, string key, CancellationToken ct = default)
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

        var down = await SendCommandAsync(port, tabId, null, "Input.dispatchKeyEvent", new { type = "keyDown", key = normKey, windowsVirtualKeyCode = vk }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        if (!down.Ok) return false;
        var up = await SendCommandAsync(port, tabId, null, "Input.dispatchKeyEvent", new { type = "keyUp", key = normKey, windowsVirtualKeyCode = vk }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        return up.Ok;
    }

    /// <summary>Asks the browser to bring the tab to the front (it does not raise the browser window).</summary>
    public async Task<bool> ActivateTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;
        try
        {
            using var resp = await _http.GetAsync($"http://127.0.0.1:{safePort}/json/activate/{tabId}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> CloseTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        int safePort = ClampPort(port);
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;
        try
        {
            using var resp = await _http.GetAsync($"http://127.0.0.1:{safePort}/json/close/{tabId}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Ok, string? FullJson, string Summary)> SendCommandAsync(
        int port,
        string? tabId,
        string? preferredTitle,
        string method,
        object parameters,
        TimeSpan timeout,
        CancellationToken ct)
    {
        int safePort = ClampPort(port);
        var tabs = await ListTabsAsync(safePort, ct).ConfigureAwait(false);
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

        int reqId = (Interlocked.Increment(ref _requestSeq) & 0x7FFF_FFFF) % 900_000 + 1;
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

    private static string GetJsonString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? string.Empty) : string.Empty;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
