using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Abstractions;
using Benson.Core.Browser;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;

namespace Benson.Core.MCP;

/// <summary>
/// Zero-dependency native MCP (Model Context Protocol, 2024-11-05) stdio JSON-RPC 2.0 server.
/// Launch via <c>Benson.exe --mcp</c> from Claude Code, Cursor, Codex, or Antigravity
/// to give any coding agent safe, Privacy-Shield-protected native Windows eyes and hands.
/// </summary>
public sealed class JarvisMcpServer
{
    public const string ProtocolVersion = "2024-11-05";
    public static string ServerName => HostPlatform.IsLinux ? "benson-linux" : "benson-windows";

    private static string AxTreeName => HostPlatform.IsLinux ? "AT-SPI accessibility" : "UI Automation";
    public const string FallbackServerVersion = "0.5.8";
    private const int MaxStdioLineBytes = 4 * 1024 * 1024;

    public static readonly TimeSpan DefaultToolCallTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultObserveSettleDelay = TimeSpan.FromMilliseconds(350);

    public static string ServerVersion { get; } = ResolveServerVersion(ReadAssemblyVersion());

    /// <summary>
    /// Tools that mutate the screen and support the optional <c>observe: true</c> post-action desktop context snapshot.
    /// </summary>
    public static readonly HashSet<string> ObservableToolNames = new(StringComparer.Ordinal)
    {
        "benson_click",
        "benson_type",
        "benson_hotkey",
        "benson_scroll",
        "benson_open_app",
        "benson_open_url"
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IAccessibilityEngine _accessibility;
    private readonly IInputInjector _input;
    private readonly IScreenVisionEngine _vision;
    private readonly ISystemToolsEngine _tools;
    private readonly ISecretStore _secrets;
    private readonly Func<(bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground)> _privacyProvider;
    private readonly TimeSpan _toolCallTimeout;
    private readonly TimeSpan _observeSettleDelay;

    public JarvisMcpServer(
        IAccessibilityEngine accessibility,
        IInputInjector input,
        IScreenVisionEngine vision,
        ISystemToolsEngine tools,
        ISecretStore secrets,
        Func<(bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground)>? privacyProvider = null,
        TimeSpan? toolCallTimeout = null,
        TimeSpan? observeSettleDelay = null)
    {
        _accessibility = accessibility;
        _input = input;
        _vision = vision;
        _tools = tools;
        _secrets = secrets;
        _privacyProvider = privacyProvider ?? ReadPrivacySettings;
        _toolCallTimeout = toolCallTimeout ?? DefaultToolCallTimeout;
        _observeSettleDelay = observeSettleDelay ?? DefaultObserveSettleDelay;
    }

    public static string ResolveServerVersion(string? assemblyVersion)
    {
        string trimmed = (assemblyVersion ?? string.Empty).Trim();
        int plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0)
            trimmed = trimmed[..plusIdx].Trim();
        if (trimmed.Length == 0 || trimmed is "0.0.0" or "0.0.0.0")
            return FallbackServerVersion;
        return trimmed;
    }

    private static string? ReadAssemblyVersion()
    {
        var asm = typeof(JarvisMcpServer).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
            return infoVer;
        return asm.GetName().Version?.ToString(3);
    }

    public static string CanonicalToolName(string? name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Equals("observe", StringComparison.Ordinal))
            return "benson_observe";
        if (trimmed.StartsWith("jarvis_", StringComparison.Ordinal))
            return "benson_" + trimmed["jarvis_".Length..];
        return trimmed;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the call requested <c>observe: true</c>, the tool is an acting tool,
    /// and the action succeeded.
    /// </summary>
    public static bool ShouldObserveAfter(string toolName, JsonObject args, JsonObject result)
    {
        if (GetBool(args, "observe") != true)
            return false;
        if (!ObservableToolNames.Contains(CanonicalToolName(toolName)))
            return false;
        return GetBool(result, "isError") != true;
    }

    /// <summary>
    /// Appends a post-action desktop context observation text block onto an MCP tool result.
    /// </summary>
    public static JsonObject AppendingObservation(JsonObject result, string observation)
    {
        var outObj = (JsonObject)result.DeepClone();
        var content = outObj["content"] as JsonArray ?? new JsonArray();
        content.Add(new JsonObject
        {
            ["type"] = "text",
            ["text"] = "AFTER THE ACTION:\n" + observation
        });
        outObj["content"] = content;
        return outObj;
    }

    /// <summary>
    /// Safely converts an untrusted JSON numeric scroll delta into an <see cref="int"/> clamped to <c>[-10000, 10000]</c>.
    /// </summary>
    public static int ClampedScrollDelta(JsonNode? raw, int defaultValue)
    {
        if (raw is not JsonValue v)
            return defaultValue;
        if (v.TryGetValue<bool>(out _))
            return defaultValue;
        if (v.TryGetValue<double>(out double d))
        {
            if (!double.IsFinite(d))
                return defaultValue;
            if (d >= 10_000) return 10_000;
            if (d <= -10_000) return -10_000;
            return (int)Math.Truncate(d);
        }
        return defaultValue;
    }

    public static string McpConfigSnippet(string? executablePath = null)
    {
        var path = executablePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path))
                path = HostPlatform.IsLinux
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "benson")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Benson", "Benson.exe");
        }
        var root = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["benson"] = new JsonObject
                {
                    ["command"] = path,
                    ["args"] = new JsonArray("--mcp")
                }
            }
        };
        return root.ToJsonString(PrettyJson);
    }

    public async Task RunStdioAsync(Stream inputStream, Stream outputStream, CancellationToken ct = default)
    {
        var readBuf = new byte[8192];
        int bufPos = 0;
        int bufLen = 0;
        using var lineBuf = new MemoryStream(1024);

        while (!ct.IsCancellationRequested)
        {
            lineBuf.SetLength(0);
            bool oversized = false;
            bool sawEof = false;

            while (true)
            {
                if (bufPos >= bufLen)
                {
                    bufLen = await inputStream.ReadAsync(readBuf.AsMemory(), ct).ConfigureAwait(false);
                    bufPos = 0;
                    if (bufLen == 0)
                    {
                        sawEof = true;
                        break;
                    }
                }

                int nlIdx = Array.IndexOf(readBuf, (byte)'\n', bufPos, bufLen - bufPos);
                int chunkLen = nlIdx >= 0 ? nlIdx - bufPos : bufLen - bufPos;
                if (lineBuf.Length + chunkLen > MaxStdioLineBytes)
                {
                    oversized = true;
                    break;
                }
                if (chunkLen > 0)
                    lineBuf.Write(readBuf, bufPos, chunkLen);
                if (nlIdx >= 0)
                {
                    bufPos = nlIdx + 1;
                    break;
                }
                bufPos = bufLen;
            }

            if (oversized)
            {
                var err = EncodeError(null, -32600, "Invalid Request: line exceeds 4 MB limit");
                var errBytes = Encoding.UTF8.GetBytes(err + "\n");
                await outputStream.WriteAsync(errBytes, ct).ConfigureAwait(false);
                await outputStream.FlushAsync(ct).ConfigureAwait(false);
                break;
            }
            if (sawEof && lineBuf.Length == 0) break;

            var line = Encoding.UTF8.GetString(lineBuf.GetBuffer(), 0, (int)lineBuf.Length);
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                if (sawEof) break;
                continue;
            }
            var reply = await HandleJsonRpcRequestAsync(trimmed, ct).ConfigureAwait(false);
            if (reply is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(reply + "\n");
                await outputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await outputStream.FlushAsync(ct).ConfigureAwait(false);
            }
            if (sawEof) break;
        }
    }

    public async Task<string?> HandleJsonRpcRequestAsync(string json, CancellationToken ct = default)
    {
        JsonObject? req;
        try
        {
            req = JsonNode.Parse(json) as JsonObject;
        }
        catch
        {
            return EncodeError(null, -32700, "Parse error");
        }
        if (req is null || req["method"] is not JsonValue mv || !mv.TryGetValue<string>(out var method))
            return EncodeError(null, -32700, "Parse error");

        if (!req.ContainsKey("id"))
            return null; // JSON-RPC notification

        var reqId = req["id"]?.DeepClone();
        var argsObj = (req["params"] as JsonObject) ?? new JsonObject();

        switch (method)
        {
            case "initialize":
                return EncodeResult(reqId, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion }
                });

            case "ping":
                return EncodeResult(reqId, new JsonObject());

            case "tools/list":
                return EncodeResult(reqId, new JsonObject { ["tools"] = BuildToolDefinitions() });

            case "tools/call":
            {
                var toolName = GetString(argsObj, "name");
                if (string.IsNullOrEmpty(toolName))
                    return EncodeError(reqId, -32602, "Missing tool name");
                var toolArgs = argsObj["arguments"] as JsonObject ?? new JsonObject();
                var result = await ExecuteToolWithTimeoutAsync(toolName, toolArgs, ct).ConfigureAwait(false);
                return EncodeResult(reqId, result);
            }

            default:
                return EncodeError(reqId, -32601, $"Method not found: {method}");
        }
    }

    private async Task<JsonObject> ExecuteToolWithTimeoutAsync(string toolName, JsonObject toolArgs, CancellationToken ct)
    {
        bool enforceTimeout = _toolCallTimeout > TimeSpan.Zero && _toolCallTimeout != Timeout.InfiniteTimeSpan;
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (enforceTimeout)
            callCts.CancelAfter(_toolCallTimeout);

        try
        {
            var execTask = ExecuteToolWithObserveAsync(toolName, toolArgs, callCts.Token);
            if (enforceTimeout)
            {
                using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var timeoutTask = Task.Delay(_toolCallTimeout, timerCts.Token);
                var winner = await Task.WhenAny(execTask, timeoutTask).ConfigureAwait(false);
                if (winner != execTask)
                {
                    callCts.Cancel();
                    _ = execTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    ct.ThrowIfCancellationRequested();
                    return TextContent($"Tool '{toolName}' timed out after {FormatTimeout(_toolCallTimeout)}", isError: true);
                }
                timerCts.Cancel();
            }

            return await execTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && callCts.IsCancellationRequested)
        {
            return TextContent($"Tool '{toolName}' timed out after {FormatTimeout(_toolCallTimeout)}", isError: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var prefs = NormalizePrivacyPrefs(_privacyProvider());
            string msg = prefs.Enabled ? PrivacyRedactor.RedactText(ex.Message) : ex.Message;
            return TextContent($"Tool '{toolName}' failed: {msg}", isError: true);
        }
    }

    private async Task<JsonObject> ExecuteToolWithObserveAsync(string toolName, JsonObject toolArgs, CancellationToken ct)
    {
        var result = await ExecuteToolAsync(toolName, toolArgs, ct).ConfigureAwait(false);
        if (ShouldObserveAfter(toolName, toolArgs, result))
        {
            if (_observeSettleDelay > TimeSpan.Zero)
                await Task.Delay(_observeSettleDelay, ct).ConfigureAwait(false);
            var prefs = NormalizePrivacyPrefs(_privacyProvider());
            result = AppendingObservation(result, BuildDesktopContextText(60, prefs));
        }
        return result;
    }

    private static string FormatTimeout(TimeSpan timeout) =>
        timeout.TotalSeconds >= 1.0
            ? $"{Math.Round(timeout.TotalSeconds, 1)}s"
            : $"{(int)Math.Max(1, timeout.TotalMilliseconds)}ms";

    private static (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) ReadPrivacySettings()
    {
        var s = SettingsStore.Load();
        var excluded = s.EnablePrivacyShield
            ? PrivacyAppPolicy.ParseExcludedAppNames(s.ExcludedPrivacyApps)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return (s.EnablePrivacyShield, excluded, s.BackgroundModeEnabled);
    }

    private static (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) NormalizePrivacyPrefs(
        (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) raw)
    {
        var excluded = raw.Enabled && raw.ExcludedApps is not null
            ? raw.ExcludedApps
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return (raw.Enabled, excluded, raw.DefaultBackground);
    }

    private static bool IsProtectedOrPrivacyBlocked(
        string? appName,
        string? processOrBundle,
        int pid,
        (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) prefs)
    {
        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(processOrBundle, pid) ||
            PrivacyAppPolicy.IsSystemSecurityOrSelf(appName, pid))
        {
            return true;
        }
        return prefs.Enabled && PrivacyAppPolicy.IsPrivacyBlocked(appName, processOrBundle, prefs.ExcludedApps);
    }

    private string BuildDesktopContextText(
        int maxElements,
        (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) prefs)
    {
        var cursor = _input.CurrentMouseLocation();
        var front = _accessibility.GetFrontmostApp();
        if (IsProtectedOrPrivacyBlocked(front.AppName, front.ProcessName, front.Pid, prefs))
        {
            return $"Cursor: ({(int)cursor.X}, {(int)cursor.Y})\nFrontmost window is protected by Privacy Shield.";
        }

        var snap = _accessibility.CaptureFrontmostSnapshot(maxElements, 9, prefs.ExcludedApps);
        if (IsProtectedOrPrivacyBlocked(snap.AppName, snap.ProcessIdOrBundle, snap.Pid, prefs))
        {
            return $"Cursor: ({(int)cursor.X}, {(int)cursor.Y})\nFrontmost window is protected by Privacy Shield.";
        }

        return $"Cursor: ({(int)cursor.X}, {(int)cursor.Y})\n" + snap.CompactPromptSummary(prefs.Enabled);
    }

    private async Task<JsonObject> CaptureScreenshotResultAsync(
        bool cropWindow,
        (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) prefs,
        string? extraText,
        CancellationToken ct)
    {
        var front = _accessibility.GetFrontmostApp();
        bool frontBlocked = IsProtectedOrPrivacyBlocked(front.AppName, front.ProcessName, front.Pid, prefs);
        if (frontBlocked && cropWindow)
            return TextContent("Blocked by Benson Privacy Shield: focused window is protected", isError: true);

        int frontPid = front.Pid;
        IReadOnlyList<RectD>? secureRects = null;
        if (!frontBlocked)
        {
            var snap = _accessibility.CaptureFrontmostSnapshot(20, 9, prefs.ExcludedApps);
            if (IsProtectedOrPrivacyBlocked(snap.AppName, snap.ProcessIdOrBundle, snap.Pid, prefs))
            {
                if (cropWindow)
                    return TextContent("Blocked by Benson Privacy Shield: focused window is protected", isError: true);
            }
            else
            {
                frontPid = snap.Pid;
                secureRects = snap.SecureFieldRects;
            }
        }

        var cursor = _input.CurrentMouseLocation();
        try
        {
            var frame = await _vision.CaptureActiveContextAsync(
                preferActiveWindow: cropWindow,
                frontmostPid: frontPid,
                cursorGlobalPoint: cursor,
                privacyShieldEnabled: prefs.Enabled,
                excludedAppNames: prefs.ExcludedApps,
                secureFieldGlobalRects: secureRects,
                maxWidth: 1440,
                jpegQuality: 78,
                ct: ct).ConfigureAwait(false);
            var meta = $"Captured {(int)frame.EncodedSize.Width}x{(int)frame.EncodedSize.Height} px " +
                       $"(logical origin=({(int)frame.LogicalBounds.X},{(int)frame.LogicalBounds.Y}) " +
                       $"size={(int)frame.LogicalBounds.Width}x{(int)frame.LogicalBounds.Height}, redacted={frame.RedactedCount})";
            var content = new JsonArray();
            if (!string.IsNullOrEmpty(extraText))
                content.Add(new JsonObject { ["type"] = "text", ["text"] = extraText });
            content.Add(new JsonObject { ["type"] = "text", ["text"] = meta });
            content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(frame.JpegData), ["mimeType"] = "image/jpeg" });
            return new JsonObject { ["content"] = content };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var msg = prefs.Enabled ? PrivacyRedactor.RedactText(ex.Message) : ex.Message;
            return TextContent($"Screenshot failed: {msg}", isError: true);
        }
    }

    private async Task<JsonObject> ExecuteToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        var prefs = NormalizePrivacyPrefs(_privacyProvider());
        switch (CanonicalToolName(name))
        {
            case "benson_desktop_context":
            {
                int maxEl = Math.Clamp(GetInt(args, "max_elements") ?? 60, 5, 120);
                return TextContent(BuildDesktopContextText(maxEl, prefs));
            }

            case "benson_observe":
            {
                int maxEl = Math.Clamp(GetInt(args, "max_elements") ?? 60, 5, 120);
                bool includeScreenshot = GetBool(args, "include_screenshot") ?? false;
                string contextText = BuildDesktopContextText(maxEl, prefs);
                if (!includeScreenshot)
                    return TextContent(contextText);
                bool cropWindow = GetBool(args, "active_window_only") ?? false;
                return await CaptureScreenshotResultAsync(cropWindow, prefs, contextText, ct).ConfigureAwait(false);
            }

            case "benson_screenshot":
            {
                bool cropWindow = GetBool(args, "active_window_only") ?? false;
                return await CaptureScreenshotResultAsync(cropWindow, prefs, extraText: null, ct).ConfigureAwait(false);
            }

            case "benson_click":
            {
                bool bg = GetBool(args, "background") ?? prefs.DefaultBackground;
                bool rightClick = GetBool(args, "right_click") ?? false;
                bool doubleClick = GetBool(args, "double_click") ?? false;
                var front = _accessibility.GetFrontmostApp();

                if (GetInt(args, "ax_id") is { } axId)
                {
                    var cached = _accessibility.CachedNode(axId);
                    if (cached is null)
                        return TextContent($"Blocked: unknown or stale ax_id {axId}", isError: true);
                    var hit = _accessibility.HitTestElement(cached.Center);
                    var nodeTitle = cached.Title ?? string.Empty;
                    var step = new ActionStep { Op = "ax_press", Id = axId, Label = nodeTitle };
                    var risk = SafetyGate.EvaluateRisk(
                        step,
                        front.AppName,
                        front.ProcessName,
                        nodeTitle,
                        hit?.AppName ?? string.Empty,
                        hit?.ProcessName ?? string.Empty,
                        excludedAppNames: prefs.ExcludedApps,
                        webTainted: true,
                        frontmostPid: front.Pid,
                        targetPid: hit?.Pid ?? 0,
                        privacyShieldEnabled: prefs.Enabled);
                    if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);
                    if (hit is not null && !string.IsNullOrEmpty(hit.Title) && !string.Equals(hit.Title, nodeTitle, StringComparison.OrdinalIgnoreCase))
                    {
                        var hitRisk = SafetyGate.EvaluateRisk(
                            step,
                            front.AppName,
                            front.ProcessName,
                            hit.Title,
                            hit.AppName,
                            hit.ProcessName,
                            excludedAppNames: prefs.ExcludedApps,
                            webTainted: true,
                            frontmostPid: front.Pid,
                            targetPid: hit.Pid,
                            privacyShieldEnabled: prefs.Enabled);
                        if (hitRisk is not null) return TextContent($"Blocked by Benson SafetyGate: {hitRisk.Reason}", isError: true);
                    }
                    var res = _accessibility.Press(axId, bg);
                    var outText = prefs.Enabled ? PrivacyRedactor.RedactText(res.Output) : res.Output;
                    return TextContent(outText, isError: !res.Ok);
                }

                var target = GetString(args, "text");
                if (!string.IsNullOrEmpty(target))
                {
                    var step = new ActionStep { Op = "ocr_click", Target = target, Label = target };
                    var risk = SafetyGate.EvaluateRisk(
                        step,
                        front.AppName,
                        front.ProcessName,
                        excludedAppNames: prefs.ExcludedApps,
                        webTainted: true,
                        frontmostPid: front.Pid,
                        targetPid: 0,
                        privacyShieldEnabled: prefs.Enabled);
                    if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);
                    var cursor = _input.CurrentMouseLocation();
                    PointD? hitPt = null;
                    var hit = await _vision.FindTextOnScreenAsync(target, prefs.Enabled, cursor, ct: ct).ConfigureAwait(false);
                    if (hit is not null)
                    {
                        hitPt = hit.Center;
                    }
                    else if (_secrets.Load(SecretAccount.Jev) is { Length: > 0 } jevKey)
                    {
                        if (IsProtectedOrPrivacyBlocked(front.AppName, front.ProcessName, front.Pid, prefs))
                            return TextContent("Blocked by Benson SafetyGate: target app is protected by Privacy Shield", isError: true);
                        try
                        {
                            var snap = _accessibility.CaptureFrontmostSnapshot(20, 9, prefs.ExcludedApps);
                            if (IsProtectedOrPrivacyBlocked(snap.AppName, snap.ProcessIdOrBundle, snap.Pid, prefs))
                                return TextContent("Blocked by Benson SafetyGate: target app is protected by Privacy Shield", isError: true);
                            var frame = await _vision.CaptureActiveContextAsync(
                                preferActiveWindow: false,
                                frontmostPid: snap.Pid,
                                cursorGlobalPoint: cursor,
                                privacyShieldEnabled: prefs.Enabled,
                                excludedAppNames: prefs.ExcludedApps,
                                secureFieldGlobalRects: snap.SecureFieldRects,
                                ct: ct).ConfigureAwait(false);
                            var box = await JevClient.Shared.LocateUIElementBoxAsync(target, frame.JpegData, jevKey, ct).ConfigureAwait(false);
                            if (box is not null)
                                hitPt = frame.ToLogicalPoint(box.NormalizedCenter.X * frame.EncodedSize.Width, box.NormalizedCenter.Y * frame.EncodedSize.Height);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch { }
                    }
                    if (hitPt is null) return TextContent($"Could not locate '{target}' on screen", isError: true);
                    if (hit is not null && !string.IsNullOrWhiteSpace(hit.Text))
                    {
                        var ocrRisk = SafetyGate.EvaluateRisk(
                            new ActionStep { Op = "ocr_click", Target = hit.Text, Label = target },
                            front.AppName,
                            front.ProcessName,
                            targetElementTitle: hit.Text,
                            excludedAppNames: prefs.ExcludedApps,
                            webTainted: true,
                            frontmostPid: front.Pid,
                            targetPid: 0,
                            privacyShieldEnabled: prefs.Enabled);
                        if (ocrRisk is not null) return TextContent($"Blocked by Benson SafetyGate: {ocrRisk.Reason}", isError: true);
                    }
                    return await PerformSafeClickAsync(hitPt.Value, bg, doubleClick, rightClick, prefs, ct).ConfigureAwait(false);
                }

                var x = GetDouble(args, "x");
                var y = GetDouble(args, "y");
                if (x is { } xv && y is { } yv && double.IsFinite(xv) && double.IsFinite(yv))
                    return await PerformSafeClickAsync(new PointD(xv, yv), bg, doubleClick, rightClick, prefs, ct).ConfigureAwait(false);

                return TextContent("Provide `ax_id`, `text`, or numeric `x` and `y`", isError: true);
            }

            case "benson_type":
            {
                var text = GetString(args, "text");
                if (string.IsNullOrEmpty(text)) return TextContent("Missing `text`", isError: true);
                if (_accessibility.IsSecureInputEnabled())
                    return TextContent("Blocked: password field is focused", isError: true);
                var front = _accessibility.GetFrontmostApp();
                var risk = SafetyGate.EvaluateRisk(new ActionStep { Op = "type_text", Text = text }, front.AppName, front.ProcessName, excludedAppNames: prefs.ExcludedApps, webTainted: true, frontmostPid: front.Pid, privacyShieldEnabled: prefs.Enabled);
                if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);
                await _input.TypeTextAsync(text, ct).ConfigureAwait(false);
                return TextContent($"Typed {text.Length} chars");
            }

            case "benson_hotkey":
            {
                var keys = GetStringArray(args, "keys");
                if (keys.Count == 0 && GetString(args, "key") is { Length: > 0 } k) keys.Add(k);
                if (keys.Count == 0) return TextContent("Missing `keys` or `key`", isError: true);
                var front = _accessibility.GetFrontmostApp();
                var risk = SafetyGate.EvaluateRisk(new ActionStep { Op = "hotkey", Keys = keys }, front.AppName, front.ProcessName, excludedAppNames: prefs.ExcludedApps, webTainted: true, frontmostPid: front.Pid, privacyShieldEnabled: prefs.Enabled);
                if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);
                _input.PressHotkey(keys);
                return TextContent($"Pressed {string.Join("+", keys)}");
            }

            case "benson_scroll":
            {
                int dy = ClampedScrollDelta(args["dy"], defaultValue: -6);
                int dx = ClampedScrollDelta(args["dx"], defaultValue: 0);
                PointD? pt = GetDouble(args, "x") is { } sx && GetDouble(args, "y") is { } sy && double.IsFinite(sx) && double.IsFinite(sy)
                    ? new PointD(sx, sy) : null;
                if (pt is { } p && _accessibility.HitTestElement(p) is { } hit)
                {
                    if (IsProtectedOrPrivacyBlocked(hit.AppName, hit.ProcessName, hit.Pid, prefs))
                        return TextContent("Blocked scroll inside protected or Privacy Shield window", isError: true);
                }
                else
                {
                    var front = _accessibility.GetFrontmostApp();
                    if (IsProtectedOrPrivacyBlocked(front.AppName, front.ProcessName, front.Pid, prefs))
                        return TextContent("Blocked scroll inside protected or Privacy Shield app", isError: true);
                }
                _input.Scroll(dx, dy, pt);
                return TextContent($"Scrolled (dx={dx}, dy={dy})");
            }

            case "benson_open_app":
            {
                var app = GetString(args, "app");
                if (string.IsNullOrEmpty(app)) return TextContent("Missing `app`", isError: true);
                var canonical = BrowserUrlHelpers.CanonicalAppName(app);
                var risk = SafetyGate.EvaluateRisk(new ActionStep { Op = "open_app", Target = canonical }, excludedAppNames: prefs.ExcludedApps, webTainted: true, privacyShieldEnabled: prefs.Enabled);
                if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);
                var r = await _tools.OpenAppAsync(canonical, prefs.ExcludedApps, ct).ConfigureAwait(false);
                return TextContent(prefs.Enabled ? PrivacyRedactor.RedactText(r.Output) : r.Output, isError: !r.Ok);
            }

            case "benson_open_url":
            {
                var url = GetString(args, "url");
                if (string.IsNullOrEmpty(url)) return TextContent("Missing `url`", isError: true);
                if (ContainsSecretRawOrUnescaped(url)) return TextContent("Blocked: URL contains a detected secret", isError: true);
                if (!SafetyGate.TryNormalizeHttpUrl(url, out var normUri) || normUri is null || !WebSearchEngine.IsSafePublicHttpUrl(normUri))
                    return TextContent("Blocked: unsafe or non-public URL", isError: true);
                if (ContainsSecretRawOrUnescaped(normUri.AbsoluteUri))
                    return TextContent("Blocked: URL contains a detected secret", isError: true);
                var risk = SafetyGate.EvaluateRisk(new ActionStep { Op = "open_url", Url = normUri.AbsoluteUri }, excludedAppNames: prefs.ExcludedApps, webTainted: true, privacyShieldEnabled: prefs.Enabled);
                if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);
                bool bg = GetBool(args, "background") ?? prefs.DefaultBackground;
                var r = await _tools.OpenUrlAsync(normUri.AbsoluteUri, activateBrowser: !bg, allowTabReuse: true, ct: ct).ConfigureAwait(false);
                return TextContent(r.Detail, isError: !r.Ok);
            }

            case "benson_web_search":
            {
                var q = GetString(args, "query");
                if (string.IsNullOrEmpty(q)) return TextContent("Missing `query`", isError: true);
                if (ContainsSecretRawOrUnescaped(q)) return TextContent("Blocked: query contains a detected secret", isError: true);
                try
                {
                    var res = await WebSearchEngine.Shared.SearchAsync(q, 6, ct).ConfigureAwait(false);
                    return TextContent(prefs.Enabled ? PrivacyRedactor.RedactText(res) : res);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var msg = prefs.Enabled ? PrivacyRedactor.RedactText(ex.Message) : ex.Message;
                    return TextContent($"Search failed: {msg}", isError: true);
                }
            }

            case "benson_fetch_url":
            {
                var url = GetString(args, "url");
                if (string.IsNullOrEmpty(url)) return TextContent("Missing `url`", isError: true);
                if (ContainsSecretRawOrUnescaped(url)) return TextContent("Blocked: URL contains a detected secret", isError: true);
                try
                {
                    var res = await WebSearchEngine.Shared.FetchUrlAsync(url, ct).ConfigureAwait(false);
                    return TextContent(prefs.Enabled ? PrivacyRedactor.RedactText(res) : res);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var msg = prefs.Enabled ? PrivacyRedactor.RedactText(ex.Message) : ex.Message;
                    return TextContent($"Fetch failed: {msg}", isError: true);
                }
            }

            default:
                return TextContent($"Unknown tool: {name}", isError: true);
        }
    }

    private static bool ContainsSecretRawOrUnescaped(string value)
    {
        if (PrivacyRedactor.ContainsSecret(value)) return true;
        var current = value;
        for (int i = 0; i < 3; i++)
        {
            string next;
            try { next = Uri.UnescapeDataString(current); }
            catch { break; }
            if (string.Equals(next, current, StringComparison.Ordinal)) break;
            if (PrivacyRedactor.ContainsSecret(next)) return true;
            current = next;
        }
        return false;
    }

    private async Task<JsonObject> PerformSafeClickAsync(
        PointD pt,
        bool background,
        bool doubleClick,
        bool rightClick,
        (bool Enabled, HashSet<string> ExcludedApps, bool DefaultBackground) prefs,
        CancellationToken ct)
    {
        if (!double.IsFinite(pt.X) || !double.IsFinite(pt.Y))
            return TextContent("Invalid click coordinates", isError: true);
        var hit = _accessibility.HitTestElement(pt);
        var front = _accessibility.GetFrontmostApp();
        var op = rightClick ? "right_click" : (doubleClick ? "double_click" : "click");
        var step = new ActionStep { Op = op, X = pt.X, Y = pt.Y, Label = hit?.Title };
        var risk = SafetyGate.EvaluateRisk(
            step,
            front.AppName,
            front.ProcessName,
            hit?.Title ?? string.Empty,
            hit?.AppName ?? string.Empty,
            hit?.ProcessName ?? string.Empty,
            prefs.ExcludedApps,
            webTainted: true,
            frontmostPid: front.Pid,
            targetPid: hit?.Pid ?? 0,
            privacyShieldEnabled: prefs.Enabled);
        if (risk is not null) return TextContent($"Blocked by Benson SafetyGate: {risk.Reason}", isError: true);

        if (background && !rightClick && !doubleClick)
        {
            if (_accessibility.BackgroundPress(pt))
                return TextContent($"Background-invoked ({(int)pt.X},{(int)pt.Y})");
            await _input.ClickPreservingCursorAsync(pt, false, false, ct).ConfigureAwait(false);
            return TextContent($"Background clicked ({(int)pt.X},{(int)pt.Y}) and restored cursor");
        }
        await _input.ClickAsync(pt, rightClick, doubleClick, ct).ConfigureAwait(false);
        return TextContent($"Clicked ({(int)pt.X},{(int)pt.Y})");
    }

    public static JsonArray BuildToolDefinitions()
    {
        JsonArray baseDefs =
        [
            Tool("benson_observe", $"Observe the current desktop state: frontmost window metadata, live cursor position, Privacy-Shield-redacted {AxTreeName} tree, and an optional screenshot.",
                new JsonObject
                {
                    ["max_elements"] = Prop("integer", $"Max {HostPlatform.AccessibilityApiName} elements to return (default 60)."),
                    ["include_screenshot"] = Prop("boolean", "If true, also capture a Privacy-Shield-redacted JPEG screenshot."),
                    ["active_window_only"] = Prop("boolean", "When include_screenshot is true, crop strictly to the focused window.")
                }),
            Tool("benson_desktop_context", $"Read the frontmost {HostPlatform.OsName} window metadata, live cursor position, and Privacy-Shield-redacted {AxTreeName} tree.",
                new JsonObject { ["max_elements"] = Prop("integer", $"Max {HostPlatform.AccessibilityApiName} elements to return (default 60).") }),
            Tool("benson_screenshot", "Capture the active display (or focused window) as a Privacy-Shield-redacted JPEG image.",
                new JsonObject { ["active_window_only"] = Prop("boolean", "If true, crop strictly to the focused window.") }),
            Tool("benson_click", $"Safely click a {HostPlatform.OsName} UI element by {HostPlatform.AccessibilityApiName} `ax_id`, visible `text` (OCR + Jev icon grounding), or global screen `(x, y)` coordinates. Supports `background: true`.",
                new JsonObject
                {
                    ["ax_id"] = Prop("integer"),
                    ["text"] = Prop("string"),
                    ["x"] = Prop("number"),
                    ["y"] = Prop("number"),
                    ["double_click"] = Prop("boolean"),
                    ["right_click"] = Prop("boolean"),
                    ["background"] = Prop("boolean")
                }),
            Tool("benson_type", "Type text into the currently focused field (automatically blocked in password fields).",
                new JsonObject { ["text"] = Prop("string") }, ["text"]),
            Tool("benson_hotkey", "Press a keyboard shortcut or key (e.g. `keys: [\"ctrl\", \"c\"]` or `key: \"enter\"`).",
                new JsonObject
                {
                    ["keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                    ["key"] = Prop("string")
                }),
            Tool("benson_scroll", "Scroll vertically or horizontally at an optional `(x, y)` point.",
                new JsonObject
                {
                    ["dy"] = Prop("integer"),
                    ["dx"] = Prop("integer"),
                    ["x"] = Prop("number"),
                    ["y"] = Prop("number")
                }),
            Tool("benson_open_app", $"Launch an installed {HostPlatform.OsName} app (blocks hidden privacy apps).",
                new JsonObject { ["app"] = Prop("string") }, ["app"]),
            Tool("benson_open_url", "Open a public HTTP(S) URL in the default browser, reusing an existing tab on the same domain.",
                new JsonObject { ["url"] = Prop("string"), ["background"] = Prop("boolean") }, ["url"]),
            Tool("benson_web_search", "Run a free DuckDuckGo web search without opening browser tabs.",
                new JsonObject { ["query"] = Prop("string") }, ["query"]),
            Tool("benson_fetch_url", "Fetch readable text from a public HTTP(S) webpage (SSRF & DNS hardened).",
                new JsonObject { ["url"] = Prop("string") }, ["url"])
        ];

        // Acting tools advertise an optional `observe` flag to return the post-action desktop context in one round-trip.
        foreach (var node in baseDefs)
        {
            if (node is JsonObject tool &&
                GetString(tool, "name") is { } toolName &&
                ObservableToolNames.Contains(toolName) &&
                tool["inputSchema"] is JsonObject schema)
            {
                var properties = schema["properties"] as JsonObject ?? new JsonObject();
                properties["observe"] = Prop(
                    "boolean",
                    "If true, also return the desktop context (frontmost window and its controls) after the action, saving a second call.");
                schema["properties"] = properties;
            }
        }

        return baseDefs;
    }

    private static JsonObject Tool(string name, string desc, JsonObject props, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required is { Length: > 0 })
        {
            var arr = new JsonArray();
            foreach (var r in required) arr.Add(r);
            schema["required"] = arr;
        }
        return new JsonObject { ["name"] = name, ["description"] = desc, ["inputSchema"] = schema };
    }

    private static JsonObject Prop(string type, string? desc = null)
    {
        var o = new JsonObject { ["type"] = type };
        if (desc is not null) o["description"] = desc;
        return o;
    }

    private static JsonObject TextContent(string text, bool isError = false)
    {
        var o = new JsonObject
        {
            ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } }
        };
        if (isError) o["isError"] = true;
        return o;
    }

    private static string EncodeResult(JsonNode? id, JsonObject result) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(CompactJson);

    private static string EncodeError(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        }.ToJsonString(CompactJson);

    private static string? GetString(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? GetBool(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static int? GetInt(JsonObject o, string key)
    {
        if (o[key] is not JsonValue v || v.TryGetValue<bool>(out _))
            return null;
        if (v.TryGetValue<int>(out int iv))
            return iv;
        if (v.TryGetValue<double>(out double d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
            return (int)d;
        return null;
    }

    private static double? GetDouble(JsonObject o, string key) =>
        o[key] is JsonValue v && !v.TryGetValue<bool>(out _) && v.TryGetValue<double>(out var d) ? d : null;

    private static List<string> GetStringArray(JsonObject o, string key)
    {
        var list = new List<string>();
        if (o[key] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                    list.Add(s);
            }
        }
        return list;
    }
}
