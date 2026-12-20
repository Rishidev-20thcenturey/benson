using System.Text.Json.Nodes;
using Benson.Core.Abstractions;
using Benson.Core.Brain;
using Benson.Core.MCP;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.Vision;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class McpAndVisionTests
{
    private sealed class StubAx : IAccessibilityEngine
    {
        public bool HasPermission => true;
        public bool IsSecureInputEnabled() => false;
        public RunningAppInfo GetFrontmostApp() => new(1234, "Notepad", "notepad.exe");
        public string FocusedWindowHint(int pid) => "Untitled - Notepad";
        public AccessibilitySnapshot CaptureFrontmostSnapshot(int maxElements = 90, int maxDepth = 9, IReadOnlySet<string>? excludedAppNames = null) =>
            new(1234, "Notepad", "notepad.exe", "Untitled", new RectD(0, 0, 800, 600),
                [new AXNodeSnapshot(1, "Button", "Save", null, 10, 10, 60, 24)], []);
        public AXNodeSnapshot? CachedNode(int id) => id == 1 ? new AXNodeSnapshot(1, "Button", "Save", null, 10, 10, 60, 24) : null;
        public HitTestResult? HitTestElement(PointD globalPoint) => new(1234, "Notepad", "notepad.exe", "Button", "Save", new RectD(10, 10, 60, 24));
        public string? ReadSelectedTextIfSafe() => null;
        public bool IsFocusedElementTextInput() => false;
        public string? CachedMenuSummary(int pid) => null;
        public ToolExecResult InvokeMenuItem(string query, int pid) => new(true, "ok");
        public bool BackgroundPress(PointD globalPoint) => false;
        public ToolExecResult Press(int id, bool backgroundOnly = false) => new(true, "pressed");
        public ToolExecResult SetValue(int id, string value, bool backgroundOnly = false) => new(true, "set");
        public AXNodeSnapshot? FindBestMatch(string query, AccessibilitySnapshot? snapshot = null) => null;
        public AXNodeSnapshot? FindBestTextField(string query, AccessibilitySnapshot? snapshot = null) => null;
        public ToolExecResult ArrangeFrontmostWindow(WindowTileLayout layout) => new(true, "tiled");
        public bool FillFrontmostWindowIfCompact(int pid) => false;
        public void ActivateWindow(IntPtr hwnd, string? processName = null) { }
    }

    private sealed class StubInput : IInputInjector
    {
        public event Action? DoubleEscapeAbort { add { } remove { } }
        public event Action? ManualWakeHotkey { add { } remove { } }
        public event Action? HumanMouseOverride { add { } remove { } }
        public event Action<PointD>? CursorGlideFrame { add { } remove { } }
        public event Action? PushToTalkDown { add { } remove { } }
        public event Action? PushToTalkUp { add { } remove { } }
        public event Action<PointD>? UserClickObserved { add { } remove { } }
        public bool IsCurrentlyActing => false;
        public ulong BeginAgentActing() => 1;
        public void EndAgentActing(ulong token) { }
        public void SetAgentActing(bool acting) { }
        public void UpdateHotkeys(CommandBarHotkey commandBar, AbortHotkey abort, PushToTalkTrigger pushToTalk) { }
        public void StartHardwareMonitor() { }
        public void StopHardwareMonitor() { }
        public PointD CurrentMouseLocation() => new(100, 200);
        public Task GlideMouseAsync(PointD target, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickPreservingCursorAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task HoverAsync(PointD point, bool preserveCursor = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task DragAsync(PointD start, PointD end, bool preserveCursor = false, CancellationToken ct = default) => Task.CompletedTask;
        public void Scroll(int dx, int dy, PointD? at = null, bool preserveCursor = false) { }
        public Task ScrollSmoothAsync(int dxPixels, int dyPixels, int steps, PointD? at = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task TypeTextAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task PasteReplacingSelectionAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public void PressKey(string key) { }
        public void PressHotkey(IReadOnlyList<string> keys) { }
        public void PostMediaKey(MediaKeyKind kind, int repeat = 1) { }
        public void ReleaseAllModifiers() { }
        public void Dispose() { }
    }

    private sealed class StubVision : IScreenVisionEngine
    {
        public bool HasPermission => true;
        public void StartLiveBuffer(bool includeSystemAudio = false, int systemAudioSeconds = 90, IReadOnlySet<string>? excludedAppNames = null) { }
        public void StopLiveBuffer() { }
        public void SetActingHighFps(bool high) { }
        public void InvalidateBuffer() { }
        public void UpdateExcludedApps(IReadOnlySet<string> excludedAppNames) { }
        public ulong CurrentRingHash() => 0;
        public ulong CurrentRoiHash(PointD center, int size = 160) => 0;
        public double? RegionLuminance(RectD logicalRect) => 0.5;
        public Task<CapturedFrame> CaptureActiveContextAsync(bool preferActiveWindow = false, int? frontmostPid = null, PointD? cursorGlobalPoint = null, bool privacyShieldEnabled = true, IReadOnlySet<string>? excludedAppNames = null, IReadOnlyList<RectD>? secureFieldGlobalRects = null, int maxWidth = 1280, int jpegQuality = 65, PointD? retinaCropCenter = null, SizeD? retinaCropSize = null, PointD? retryMarkerLogical = null, CancellationToken ct = default) =>
            Task.FromResult(new CapturedFrame([0xFF, 0xD8, 0xFF], new RectD(0, 0, 1920, 1080), new SizeD(1280, 720), 42, 5, false, 0));
        public Task<CapturedFrame> ApplyMasksAndReencodeAsync(CapturedFrame baseFrame, IReadOnlyList<RectD> extraBlockedLogicalRects, IReadOnlyList<SoMBadge>? badges = null, PointD? retryMarkerLogical = null, int jpegQuality = 65, CancellationToken ct = default) => Task.FromResult(baseFrame);
        public Task WaitForScreenSettleAsync(ulong baselineHash, int maxWaitMs = 1500, bool isHover = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task<OcrHit?> FindTextOnScreenAsync(string query, bool privacyShieldEnabled = true, PointD? nearPoint = null, bool accurate = false, CancellationToken ct = default) => Task.FromResult<OcrHit?>(null);
        public short[] SnapshotSystemAudio16k(int? lastSeconds = null) => [];
        public void PurgeSystemAudio() { }
        public void Dispose() { }
    }

    private sealed class StubTools : ISystemToolsEngine
    {
        public string DefaultBrowserName() => "Microsoft Edge";
        public Task<ToolExecResult> OpenAppAsync(string nameOrPath, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "opened"));
        public Task<ToolExecResult> CloseAppAsync(string name, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "closed"));
        public Task<(bool Ok, string Detail, bool ReusedTab)> OpenUrlAsync(string url, bool activateBrowser = true, bool allowTabReuse = true, int? cdpPort = null, CancellationToken ct = default) => Task.FromResult((true, "opened", false));
        public Task<ToolExecResult> CloseBrowserTabAsync(string urlOrHost, bool allowScriptReuse = true, int? cdpPort = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "closed"));
        public string? GetClipboardIfSafe(bool redactSecrets = true) => null;
        public void SetClipboard(string? text) { }
        public bool IsClipboardConcealed() => false;
        public IReadOnlyList<string> GetExplorerSelectedPaths(bool redactSecrets = true) => [];
        public Task<ToolExecResult> RunShellAsync(string command, int timeoutSeconds = 15, bool sanitizedEnvironment = true, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public Task<ToolExecResult> RunScriptAsync(string script, int timeoutSeconds = 8, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public Task<ToolExecResult> SetDarkModeAsync(bool? enable, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public Task<IReadOnlyList<CdpTabInfo>> ListCdpTabsAsync(int port, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CdpTabInfo>>([]);
        public Task<string?> CdpSummaryAsync(int port, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> CaptureCdpInteractiveDomAsync(int port, int maxElements = 40, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<ToolExecResult> BrowserEvalJsAsync(string script, int? cdpPort = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public Task<byte[]?> CdpCaptureScreenshotAsync(int port, string? tabId = null, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> CdpDispatchClickAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CdpInsertTextAsync(int port, string tabId, string text, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CdpDispatchKeyAsync(int port, string tabId, string key, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CdpFocusTabAsync(int port, string tabId, CancellationToken ct = default) => Task.FromResult(true);
        public void OpenFileInDefaultEditor(string path) { }
        public void OpenUrlExternal(string url) { }
        public PermissionStatus CheckPermissions() => new(true, true, true, true);
    }

    [Test]
    public async Task McpServer_InitializeListAndSafetyBlocks()
    {
        var server = new JarvisMcpServer(new StubAx(), new StubInput(), new StubVision(), new StubTools(), new InMemorySecretStore(),
            () => (true, PrivacyAppPolicy.ParseExcludedAppNames(AppSettings.DefaultExcludedApps), false));

        var init = JsonNode.Parse((await server.HandleJsonRpcRequestAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""))!)!;
        Assert.That(init["result"]!["protocolVersion"]!.GetValue<string>(), Is.EqualTo("2024-11-05"));
        Assert.That(init["result"]!["serverInfo"]!["name"]!.GetValue<string>(), Is.EqualTo("benson-windows"));

        var notif = await server.HandleJsonRpcRequestAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.That(notif, Is.Null);

        var list = JsonNode.Parse((await server.HandleJsonRpcRequestAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!)!;
        Assert.That(list["result"]!["tools"]!.AsArray().Count, Is.EqualTo(11));

        var blocked = JsonNode.Parse((await server.HandleJsonRpcRequestAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"jarvis_open_app","arguments":{"app":"1Password"}}}"""))!)!;
        Assert.That(blocked["result"]!["isError"]!.GetValue<bool>(), Is.True);

        var secretUrl = JsonNode.Parse((await server.HandleJsonRpcRequestAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"jarvis_open_url","arguments":{"url":"https://x.com?k=sk-ant-api03-1234567890abcdef1234"}}}"""))!)!;
        Assert.That(secretUrl["result"]!["isError"]!.GetValue<bool>(), Is.True);

        var snippet = JarvisMcpServer.McpConfigSnippet(@"C:\Benson\Benson.exe");
        Assert.That(snippet, Does.Contain("--mcp"));
    }

    [Test]
    public void VisionMath_DHashLuminanceAndCoordMapping()
    {
        int w = 64, h = 64, stride = w * 4;
        var dark = new byte[h * stride];
        var light = new byte[h * stride];
        Array.Fill(light, (byte)255);
        Assert.That(VisionMath.ComputeRegionLuminanceBgra(dark, w, h, stride, new RectI(0, 0, w, h)), Is.LessThan(0.01));
        Assert.That(VisionMath.ComputeRegionLuminanceBgra(light, w, h, stride, new RectI(0, 0, w, h)), Is.GreaterThan(0.99));

        var grad = new byte[h * stride];
        var gradRev = new byte[h * stride];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = (byte)(x * 4);
                byte vr = (byte)(255 - x * 4);
                int idx = y * stride + x * 4;
                grad[idx] = v; grad[idx + 1] = v; grad[idx + 2] = v; grad[idx + 3] = 255;
                gradRev[idx] = vr; gradRev[idx + 1] = vr; gradRev[idx + 2] = vr; gradRev[idx + 3] = 255;
            }
        ulong h1 = VisionMath.ComputeDHashBgra(grad, w, h, stride);
        ulong h2 = VisionMath.ComputeDHashBgra(gradRev, w, h, stride);
        Assert.That(h1, Is.EqualTo(0UL));
        Assert.That(h2, Is.EqualTo(ulong.MaxValue));
        Assert.That(VisionMath.HammingDistance(h1, h2), Is.EqualTo(64));

        var frame = new CapturedFrame([], new RectD(1920, 0, 2560, 1440), new SizeD(1280, 720), h1, 1, false, 0);
        var logical = frame.ToLogicalPoint(640, 360);
        Assert.That(logical.X, Is.EqualTo(3200).Within(0.5));
        Assert.That(logical.Y, Is.EqualTo(720).Within(0.5));
        var back = frame.ToImagePoint(logical.X, logical.Y);
        Assert.That(back.X, Is.EqualTo(640).Within(0.5));
        Assert.That(back.Y, Is.EqualTo(360).Within(0.5));

        var displays = new List<RectD> { new(0, 0, 1920, 1080), new(1920, 0, 2560, 1440) };
        Assert.That(VisionMath.SelectDisplayIndex(displays, null, new PointD(2500, 300)), Is.EqualTo(1));
    }

    [Test]
    public void InputChordParser_PreservesLiteralPlusAndSurrogatePairs()
    {
        var tokens = InputChordParser.ParseChordTokens(["ctrl++"]);
        Assert.That(tokens, Is.EqualTo(new[] { "ctrl", "shift", "=" }));
        var chunks = InputChordParser.Utf16SafeChunks("hello 😀 world", 7);
        Assert.That(string.Concat(chunks), Is.EqualTo("hello 😀 world"));
        foreach (var c in chunks)
            Assert.That(char.IsHighSurrogate(c[^1]), Is.False);
    }

    [Test]
    public void ActionJournal_And_MemoryStore_WorkEndToEnd()
    {
        var entries = new List<ReversibleEntry>
        {
            ReversibleEntry.SwitchedFromApp("code.exe", "VS Code"),
            ReversibleEntry.OpenedUrl("https://github.com"),
            ReversibleEntry.TypedText(12),
            ReversibleEntry.ModifiedClipboard("old1"),
            ReversibleEntry.ModifiedClipboard("old2")
        };
        Assert.That(ActionJournal.Summarize(entries), Is.EqualTo("1 tab, typed text, clipboard"));
        var plan = ActionJournal.RewindPlan(entries);
        Assert.That(plan, Is.EqualTo(new[] { "restore_clipboard:old2", "ctrl_z", "close_tab:https://github.com", "activate_app:code.exe" }));

        var tmp = Path.Combine(Path.GetTempPath(), $"benson-mem-{Guid.NewGuid():N}.md");
        try
        {
            var store = new JarvisMemoryStore(tmp);
            Assert.That(store.LoadPromptSnippet(), Is.Null);
            store.AppendBullet("My key is sk-ant-api03-1234567890abcdef1234");
            var snap = store.LoadPromptSnippet();
            Assert.That(snap, Does.Contain("[REDACTED_SECRET]"));
            Assert.That(snap, Does.Not.Contain("sk-ant"));
            store.Clear();
            Assert.That(store.LoadPromptSnippet(), Is.Null);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
