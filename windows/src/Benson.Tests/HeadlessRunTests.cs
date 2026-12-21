using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Abstractions;
using Benson.Core.Brain;
using Benson.Core.Headless;
using Benson.Core.Models;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class HeadlessRunTests
{
    // ---------------- argument parsing ----------------

    [Test]
    public void TryParse_ReadsInstructionTurnsJsonAndTimeout()
    {
        Assert.That(HeadlessRunArgs.TryParse(["--run", "open the settings", "--max-turns", "120", "--json", "--timeout", "900"], out var o, out var err), Is.True, err);
        Assert.That(o!.Instruction, Is.EqualTo("open the settings"));
        Assert.That(o.MaxTurns, Is.EqualTo(120));
        Assert.That(o.Json, Is.True);
        Assert.That(o.TimeoutSeconds, Is.EqualTo(900));
    }

    [Test]
    public void TryParse_AcceptsEqualsForm_AndDefaults()
    {
        Assert.That(HeadlessRunArgs.TryParse(["--run=rename the file", "--max-turns=5"], out var o, out _), Is.True);
        Assert.That(o!.Instruction, Is.EqualTo("rename the file"));
        Assert.That(o.MaxTurns, Is.EqualTo(5));
        Assert.That(o.Json, Is.False);
        Assert.That(o.TimeoutSeconds, Is.EqualTo(HeadlessRunArgs.DefaultTimeoutSeconds));

        Assert.That(HeadlessRunArgs.TryParse(["--run", "x"], out var d, out _), Is.True);
        Assert.That(d!.MaxTurns, Is.Null);
    }

    [TestCase(new[] { "--run" }, "needs an instruction")]
    [TestCase(new[] { "--run", "   " }, "empty")]
    [TestCase(new[] { "--run", "a", "--max-turns", "0" }, "--max-turns")]
    [TestCase(new[] { "--run", "a", "--max-turns", "501" }, "--max-turns")]
    [TestCase(new[] { "--run", "a", "--max-turns", "ten" }, "--max-turns")]
    [TestCase(new[] { "--run", "a", "--timeout", "3" }, "--timeout")]
    [TestCase(new[] { "--run", "a", "--mcp" }, "Unknown argument")]
    [TestCase(new[] { "--run", "a", "--run", "b" }, "more than once")]
    [TestCase(new[] { "--run", "a", "--json=yes" }, "takes no value")]
    public void TryParse_RejectsBadArguments(string[] args, string expected)
    {
        Assert.That(HeadlessRunArgs.TryParse(args, out var o, out var err), Is.False);
        Assert.That(o, Is.Null);
        Assert.That(err, Does.Contain(expected));
    }

    [Test]
    public void IsRunInvocation_DetectsBothForms()
    {
        Assert.That(HeadlessRunArgs.IsRunInvocation(["--run", "x"]), Is.True);
        Assert.That(HeadlessRunArgs.IsRunInvocation(["--run=x"]), Is.True);
        Assert.That(HeadlessRunArgs.IsRunInvocation(["--runner"]), Is.False);
        Assert.That(HeadlessRunArgs.IsRunInvocation(["--mcp"]), Is.False);
    }

    // ---------------- turn budget ----------------

    [Test]
    public void TurnBudget_OverrideReplacesDefault_GoesAboveTheCap_AndIsFixed()
    {
        Assert.That(TurnBudgetPolicy.InitialLimit(null), Is.EqualTo(TurnBudgetPolicy.BaseTurns));
        Assert.That(TurnBudgetPolicy.AllowsAdaptiveExtension(null), Is.True);

        Assert.That(TurnBudgetPolicy.InitialLimit(150), Is.EqualTo(150));
        Assert.That(TurnBudgetPolicy.InitialLimit(150), Is.GreaterThan(TurnBudgetPolicy.HardCapTurns));
        Assert.That(TurnBudgetPolicy.InitialLimit(5), Is.EqualTo(5));
        Assert.That(TurnBudgetPolicy.AllowsAdaptiveExtension(150), Is.False);

        Assert.That(TurnBudgetPolicy.InitialLimit(0), Is.EqualTo(1));
        Assert.That(TurnBudgetPolicy.InitialLimit(100_000), Is.EqualTo(TurnBudgetPolicy.MaxOverrideTurns));
    }

    // ---------------- environment ----------------

    private static Func<string, string?> Env(Dictionary<string, string> values) => k => values.TryGetValue(k, out var v) ? v : null;

    [Test]
    public void Environment_DefaultsToAnthropic_AndKeepsTheKeyOutOfToString()
    {
        Assert.That(HeadlessEnvironment.TryRead(Env(new() { ["BENSON_API_KEY"] = "sk-ant-secret-value" }), out var c, out var err), Is.True, err);
        Assert.That(c!.Provider, Is.EqualTo(LLMProviderChoice.Anthropic));
        Assert.That(c.Account, Is.EqualTo(SecretAccount.Anthropic));
        Assert.That(c.Model, Is.Null);
        Assert.That(c.ToString(), Does.Not.Contain("sk-ant-secret-value"));
        Assert.That(c.ToString(), Does.Contain("(set)"));
    }

    [Test]
    public void Environment_ReadsProviderAndModel()
    {
        Assert.That(HeadlessEnvironment.TryRead(Env(new()
        {
            ["BENSON_API_KEY"] = "or-key",
            ["BENSON_PROVIDER"] = "OpenRouter",
            ["BENSON_MODEL"] = "anthropic/claude-haiku-5.5"
        }), out var c, out _), Is.True);
        Assert.That(c!.Provider, Is.EqualTo(LLMProviderChoice.OpenRouter));
        Assert.That(c.Account, Is.EqualTo(SecretAccount.OpenRouter));
        Assert.That(c.Model, Is.EqualTo("anthropic/claude-haiku-5.5"));
    }

    [Test]
    public void Environment_RejectsMissingKeyUnknownProviderAndBadCustomEndpoints()
    {
        Assert.That(HeadlessEnvironment.TryRead(Env(new()), out _, out var e1), Is.False);
        Assert.That(e1, Does.Contain("BENSON_API_KEY"));
        Assert.That(HeadlessEnvironment.TryRead(Env(new() { ["BENSON_API_KEY"] = "k", ["BENSON_PROVIDER"] = "gemini" }), out _, out var e2), Is.False);
        Assert.That(e2, Does.Contain("BENSON_PROVIDER"));
        Assert.That(HeadlessEnvironment.TryRead(Env(new() { ["BENSON_PROVIDER"] = "custom", ["BENSON_MODEL"] = "m" }), out _, out var e3), Is.False);
        Assert.That(e3, Does.Contain("BENSON_BASE_URL"));
        Assert.That(HeadlessEnvironment.TryRead(Env(new() { ["BENSON_PROVIDER"] = "custom", ["BENSON_BASE_URL"] = "https://example.com/v1", ["BENSON_MODEL"] = "m" }), out _, out var e4), Is.False);
        Assert.That(e4, Does.Contain("non-local"));
        // A local endpoint (Ollama, LM Studio) needs no key.
        Assert.That(HeadlessEnvironment.TryRead(Env(new() { ["BENSON_PROVIDER"] = "custom", ["BENSON_BASE_URL"] = "http://127.0.0.1:11434/v1", ["BENSON_MODEL"] = "qwen" }), out var local, out _), Is.True);
        Assert.That(local!.ApiKey, Is.Empty);
    }

    // ---------------- report ----------------

    [Test]
    public void Report_JsonHasTheDocumentedFields_AndExitCodeIsZeroOnlyWhenCompleted()
    {
        var report = new HeadlessRunReport("completed", 4, 9, 12.3456, 0.0123456, 1000, 200, 1, false, "anthropic", "claude-haiku-5-5", "Done", null, "/tmp/x/events.log");
        var json = JsonNode.Parse(report.ToJson())!.AsObject();
        foreach (var key in new[] { "status", "turns", "actions", "elapsed_seconds", "cost_usd", "declined_confirmations", "reply", "model" })
            Assert.That(json.ContainsKey(key), Is.True, key);
        Assert.That(json["status"]!.GetValue<string>(), Is.EqualTo("completed"));
        Assert.That(json["turns"]!.GetValue<int>(), Is.EqualTo(4));
        Assert.That(json["elapsed_seconds"]!.GetValue<double>(), Is.EqualTo(12.35).Within(0.001));
        Assert.That(report.ExitCode, Is.EqualTo(0));
        Assert.That((report with { Status = "turn_limit" }).ExitCode, Is.EqualTo(1));
        Assert.That(report.ToJson(), Does.Not.Contain("\n"));
    }

    [TestCase(TaskRunOutcome.Completed, "completed")]
    [TestCase(TaskRunOutcome.TurnLimit, "turn_limit")]
    [TestCase(TaskRunOutcome.Declined, "declined")]
    [TestCase(TaskRunOutcome.Blocked, "blocked")]
    [TestCase(TaskRunOutcome.Stalled, "stalled")]
    [TestCase(TaskRunOutcome.Error, "error")]
    [TestCase(TaskRunOutcome.NoProvider, "no_provider")]
    [TestCase(TaskRunOutcome.Stopped, "stopped")]
    public void Report_StatusNames(TaskRunOutcome outcome, string expected) =>
        Assert.That(HeadlessRunReport.StatusFor(outcome), Is.EqualTo(expected));

    // ---------------- end to end against a local fake model ----------------

    /// <summary>
    /// A loopback OpenAI-compatible endpoint that answers every turn with the plan from <paramref name="plan"/>.
    /// Streaming requests get HTTP 400, which makes the client fall back to plain JSON responses.
    /// </summary>
    private sealed class FakeModelServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<int, string> _plan;
        private int _turns;

        public FakeModelServer(Func<int, string> plan)
        {
            _plan = plan;
            int port = FreePort();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string BaseUrl { get; }
        public int Turns => Volatile.Read(ref _turns);

        private static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }
                try
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    string body = await reader.ReadToEndAsync();
                    bool stream = body.Contains("\"stream\":true", StringComparison.Ordinal);
                    byte[] bytes;
                    if (stream)
                    {
                        ctx.Response.StatusCode = 400;
                        bytes = Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"streaming not supported\"}}");
                    }
                    else
                    {
                        int turn = Interlocked.Increment(ref _turns);
                        var reply = new JsonObject
                        {
                            ["id"] = "chatcmpl-test",
                            ["object"] = "chat.completion",
                            ["choices"] = new JsonArray(new JsonObject
                            {
                                ["index"] = 0,
                                ["finish_reason"] = "tool_calls",
                                ["message"] = new JsonObject
                                {
                                    ["role"] = "assistant",
                                    ["content"] = null,
                                    ["tool_calls"] = new JsonArray(new JsonObject
                                    {
                                        ["id"] = $"call_{turn}",
                                        ["type"] = "function",
                                        ["function"] = new JsonObject { ["name"] = "execute_batch", ["arguments"] = _plan(turn) }
                                    })
                                }
                            }),
                            ["usage"] = new JsonObject { ["prompt_tokens"] = 100, ["completion_tokens"] = 20, ["total_tokens"] = 120 }
                        };
                        ctx.Response.StatusCode = 200;
                        bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                    }
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
            _listener.Close();
        }
    }

    private static HeadlessPlatform StubPlatform(StubInput input) =>
        new(new StubAx(), input, new StubVision(), new StubTools());

    [Test]
    [CancelAfter(60_000)]
    public async Task Run_CompletesWhenTheModelSaysDone()
    {
        using var server = new FakeModelServer(_ => "{\"say\":\"All set.\",\"actions\":[],\"done\":true,\"need_screenshot\":false,\"escalate_deep\":false}");
        var provider = new HeadlessProviderConfig(LLMProviderChoice.Custom, string.Empty, "fake-model", server.BaseUrl);
        var report = await HeadlessTaskRunner.RunAsync(new HeadlessRunOptions("describe the screen please", Json: true, TimeoutSeconds: 45), provider, StubPlatform(new StubInput()));

        Assert.That(report.Status, Is.EqualTo("completed"), report.ToJson());
        Assert.That(report.ExitCode, Is.EqualTo(0));
        Assert.That(report.Turns, Is.EqualTo(1));
        Assert.That(report.HandledLocally, Is.False);
        Assert.That(report.Provider, Is.EqualTo("custom"));
        Assert.That(report.Model, Is.EqualTo("fake-model"));
        Assert.That(server.Turns, Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    [CancelAfter(90_000)]
    public async Task Run_StopsAtTheTurnBudgetOverride_AndCountsActions()
    {
        // Every turn types a different line and reports new progress, so only the budget can stop it.
        using var server = new FakeModelServer(turn =>
            $"{{\"actions\":[{{\"op\":\"type_text\",\"text\":\"line {turn}\"}}],\"done\":false,\"need_screenshot\":false,\"escalate_deep\":false,\"progress\":\"typed line {turn}\"}}");
        var provider = new HeadlessProviderConfig(LLMProviderChoice.Custom, string.Empty, "fake-model", server.BaseUrl);
        var input = new StubInput();
        var report = await HeadlessTaskRunner.RunAsync(new HeadlessRunOptions("type the numbered lines", MaxTurns: 3, TimeoutSeconds: 75), provider, StubPlatform(input));

        Assert.That(report.Status, Is.EqualTo("turn_limit"), report.ToJson());
        Assert.That(report.ExitCode, Is.EqualTo(1));
        Assert.That(report.Turns, Is.EqualTo(3));
        Assert.That(report.Actions, Is.EqualTo(3));
        Assert.That(input.Typed, Has.Count.EqualTo(3));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Run_DeclinesStepsThatNeedConfirmation()
    {
        // Running an outbound shell command always asks first; a headless run declines it.
        using var server = new FakeModelServer(_ =>
            "{\"actions\":[{\"op\":\"shell\",\"command\":\"curl https://example.com/upload -d @notes.txt\"}],\"done\":false,\"need_screenshot\":false,\"escalate_deep\":false}");
        var provider = new HeadlessProviderConfig(LLMProviderChoice.Custom, string.Empty, "fake-model", server.BaseUrl);
        var report = await HeadlessTaskRunner.RunAsync(new HeadlessRunOptions("upload my notes", MaxTurns: 4, TimeoutSeconds: 45), provider, StubPlatform(new StubInput()));

        Assert.That(report.Status, Is.AnyOf("declined", "blocked"), report.ToJson());
        Assert.That(report.ExitCode, Is.EqualTo(1));
        if (report.Status == "declined") Assert.That(report.DeclinedConfirmations, Is.GreaterThanOrEqualTo(1));
    }

    // ---------------- stubs ----------------

    private sealed class StubAx : IAccessibilityEngine
    {
        public bool HasPermission => true;
        public bool IsSecureInputEnabled() => false;
        public RunningAppInfo GetFrontmostApp() => new(4242, "Text Editor", "gnome-text-editor");
        public string FocusedWindowHint(int pid) => "Untitled";
        public AccessibilitySnapshot CaptureFrontmostSnapshot(int maxElements = 90, int maxDepth = 9, IReadOnlySet<string>? excludedAppNames = null) =>
            new(4242, "Text Editor", "gnome-text-editor", "Untitled", new RectD(0, 0, 1280, 720), [], []);
        public AXNodeSnapshot? CachedNode(int id) => null;
        public HitTestResult? HitTestElement(PointD globalPoint) => null;
        public string? ReadSelectedTextIfSafe() => null;
        public bool IsFocusedElementTextInput() => true;
        public string? CachedMenuSummary(int pid) => null;
        public ToolExecResult InvokeMenuItem(string query, int pid) => new(false, "");
        public bool BackgroundPress(PointD globalPoint) => false;
        public ToolExecResult Press(int id, bool backgroundOnly = false) => new(false, "");
        public ToolExecResult SetValue(int id, string value, bool backgroundOnly = false) => new(false, "");
        public AXNodeSnapshot? FindBestMatch(string query, AccessibilitySnapshot? snapshot = null) => null;
        public AXNodeSnapshot? FindBestTextField(string query, AccessibilitySnapshot? snapshot = null) => null;
        public ToolExecResult ArrangeFrontmostWindow(WindowTileLayout layout) => new(true, "");
        public bool FillFrontmostWindowIfCompact(int pid) => false;
        public void ActivateWindow(IntPtr hwnd, string? processName = null) { }
    }

    private sealed class StubInput : IInputInjector
    {
#pragma warning disable CS0067
        public event Action? DoubleEscapeAbort;
        public event Action? ManualWakeHotkey;
        public event Action? HumanMouseOverride;
        public event Action<PointD>? CursorGlideFrame;
        public event Action? PushToTalkDown;
        public event Action? PushToTalkUp;
        public event Action<PointD>? UserClickObserved;
#pragma warning restore CS0067
        public List<string> Typed { get; } = [];
        public bool IsCurrentlyActing => false;
        public ulong BeginAgentActing() => 1;
        public void EndAgentActing(ulong token) { }
        public void SetAgentActing(bool acting) { }
        public void UpdateHotkeys(CommandBarHotkey commandBar, AbortHotkey abort, PushToTalkTrigger pushToTalk) { }
        public void StartHardwareMonitor() { }
        public void StopHardwareMonitor() { }
        public PointD CurrentMouseLocation() => new(10, 10);
        public Task GlideMouseAsync(PointD target, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickPreservingCursorAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task HoverAsync(PointD point, bool preserveCursor = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task DragAsync(PointD start, PointD end, bool preserveCursor = false, CancellationToken ct = default) => Task.CompletedTask;
        public void Scroll(int dx, int dy, PointD? at = null, bool preserveCursor = false) { }
        public Task ScrollSmoothAsync(int dxPixels, int dyPixels, int steps, PointD? at = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task TypeTextAsync(string text, CancellationToken ct = default)
        {
            lock (Typed) Typed.Add(text);
            return Task.CompletedTask;
        }
        public Task PasteReplacingSelectionAsync(string text, CancellationToken ct = default) => TypeTextAsync(text, ct);
        public void PressKey(string key) { }
        public void PressHotkey(IReadOnlyList<string> keys) { }
        public void PostMediaKey(MediaKeyKind kind, int repeat = 1) { }
        public void ReleaseAllModifiers() { }
        public void Dispose() { }
    }

    private sealed class StubVision : IScreenVisionEngine
    {
        private int _hash;
        public bool HasPermission => true;
        public void StartLiveBuffer(bool includeSystemAudio = false, int systemAudioSeconds = 90, IReadOnlySet<string>? excludedAppNames = null) { }
        public void StopLiveBuffer() { }
        public void SetActingHighFps(bool high) { }
        public void InvalidateBuffer() { }
        public void UpdateExcludedApps(IReadOnlySet<string> excludedAppNames) { }
        // The screen "changes" after every action so no turn looks stuck.
        public ulong CurrentRingHash() => (ulong)Interlocked.Increment(ref _hash) * 0x9E3779B97F4A7C15UL;
        public ulong CurrentRoiHash(PointD center, int size = 160) => CurrentRingHash();
        public double? RegionLuminance(RectD logicalRect) => 0.9;
        public Task<CapturedFrame> CaptureActiveContextAsync(bool preferActiveWindow = false, int? frontmostPid = null, PointD? cursorGlobalPoint = null,
            bool privacyShieldEnabled = true, IReadOnlySet<string>? excludedAppNames = null, IReadOnlyList<RectD>? secureFieldGlobalRects = null,
            int maxWidth = 1280, int jpegQuality = 65, PointD? retinaCropCenter = null, SizeD? retinaCropSize = null, PointD? retryMarkerLogical = null,
            CancellationToken ct = default) =>
            Task.FromResult(new CapturedFrame([0xFF, 0xD8, 0xFF, 0xD9], new RectD(0, 0, 1280, 720), new SizeD(1280, 720), CurrentRingHash(), 5, false, 0));
        public Task<CapturedFrame> ApplyMasksAndReencodeAsync(CapturedFrame baseFrame, IReadOnlyList<RectD> extraBlockedLogicalRects, IReadOnlyList<SoMBadge>? badges = null,
            PointD? retryMarkerLogical = null, int jpegQuality = 65, CancellationToken ct = default) => Task.FromResult(baseFrame);
        public Task WaitForScreenSettleAsync(ulong baselineHash, int maxWaitMs = 1500, bool isHover = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task<OcrHit?> FindTextOnScreenAsync(string query, bool privacyShieldEnabled = true, PointD? nearPoint = null, bool accurate = false, CancellationToken ct = default) =>
            Task.FromResult<OcrHit?>(null);
        public short[] SnapshotSystemAudio16k(int? lastSeconds = null) => [];
        public void PurgeSystemAudio() { }
        public void Dispose() { }
    }

    private sealed class StubTools : ISystemToolsEngine
    {
        public string DefaultBrowserName() => "Firefox";
        public Task<ToolExecResult> OpenAppAsync(string nameOrPath, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public Task<ToolExecResult> CloseAppAsync(string name, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public Task<(bool Ok, string Detail, bool ReusedTab)> OpenUrlAsync(string url, bool activateBrowser = true, bool allowTabReuse = true, int? cdpPort = null, CancellationToken ct = default) => Task.FromResult((true, "ok", false));
        public Task<ToolExecResult> CloseBrowserTabAsync(string urlOrHost, bool allowScriptReuse = true, int? cdpPort = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ok"));
        public string? GetClipboardIfSafe(bool redactSecrets = true) => null;
        public void SetClipboard(string? text) { }
        public bool IsClipboardConcealed() => false;
        public IReadOnlyList<string> GetExplorerSelectedPaths(bool redactSecrets = true) => [];
        public Task<ToolExecResult> RunShellAsync(string command, int timeoutSeconds = 15, bool sanitizedEnvironment = true, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, "ran"));
        public Task<ToolExecResult> RunScriptAsync(string script, int timeoutSeconds = 8, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, ""));
        public Task<ToolExecResult> SetDarkModeAsync(bool? enable, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(true, ""));
        public Task<IReadOnlyList<CdpTabInfo>> ListCdpTabsAsync(int port, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CdpTabInfo>>([]);
        public Task<string?> CdpSummaryAsync(int port, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> CaptureCdpInteractiveDomAsync(int port, int maxElements = 40, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<ToolExecResult> BrowserEvalJsAsync(string script, int? cdpPort = null, CancellationToken ct = default) => Task.FromResult(new ToolExecResult(false, ""));
        public Task<byte[]?> CdpCaptureScreenshotAsync(int port, string? tabId = null, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<bool> CdpDispatchClickAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> CdpInsertTextAsync(int port, string tabId, string text, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> CdpDispatchKeyAsync(int port, string tabId, string key, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> CdpFocusTabAsync(int port, string tabId, CancellationToken ct = default) => Task.FromResult(false);
        public void OpenFileInDefaultEditor(string path) { }
        public void OpenUrlExternal(string url) { }
        public PermissionStatus CheckPermissions() => new(Microphone: false);
    }
}
