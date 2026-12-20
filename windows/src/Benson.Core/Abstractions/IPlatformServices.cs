using Benson.Core.Models;
using Benson.Core.Vision;

namespace Benson.Core.Abstractions;

public interface IAccessibilityEngine
{
    bool HasPermission { get; }
    bool IsSecureInputEnabled();
    RunningAppInfo GetFrontmostApp();
    string FocusedWindowHint(int pid);
    AccessibilitySnapshot CaptureFrontmostSnapshot(int maxElements = 90, int maxDepth = 9, IReadOnlySet<string>? excludedAppNames = null);
    AXNodeSnapshot? CachedNode(int id);
    HitTestResult? HitTestElement(PointD globalPoint);
    string? ReadSelectedTextIfSafe();
    bool IsFocusedElementTextInput();
    string? CachedMenuSummary(int pid);
    ToolExecResult InvokeMenuItem(string query, int pid);
    bool BackgroundPress(PointD globalPoint);
    ToolExecResult Press(int id, bool backgroundOnly = false);
    ToolExecResult SetValue(int id, string value, bool backgroundOnly = false);
    AXNodeSnapshot? FindBestMatch(string query, AccessibilitySnapshot? snapshot = null);
    AXNodeSnapshot? FindBestTextField(string query, AccessibilitySnapshot? snapshot = null);
    ToolExecResult ArrangeFrontmostWindow(WindowTileLayout layout);
    bool FillFrontmostWindowIfCompact(int pid);
    void ActivateWindow(IntPtr hwnd, string? processName = null);
    PointD? ResolveScrollFallbackPoint(PointD cursor) => null;
    RectD? GetFocusedElementBounds(IReadOnlySet<string>? excludedAppNames = null, bool privacyShieldEnabled = true) => null;
}

public interface IInputInjector : IDisposable
{
    event Action? DoubleEscapeAbort;
    event Action? ManualWakeHotkey;
    event Action? HumanMouseOverride;
    event Action<PointD>? CursorGlideFrame;
    event Action? PushToTalkDown;
    event Action? PushToTalkUp;
    event Action<PointD>? UserClickObserved;

    bool IsCurrentlyActing { get; }
    ulong BeginAgentActing();
    void EndAgentActing(ulong token);
    void SetAgentActing(bool acting);
    void UpdateHotkeys(CommandBarHotkey commandBar, AbortHotkey abort, PushToTalkTrigger pushToTalk);
    void StartHardwareMonitor();
    void StopHardwareMonitor();
    PointD CurrentMouseLocation();

    Task GlideMouseAsync(PointD target, CancellationToken ct = default);
    Task ClickAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default);
    Task ClickPreservingCursorAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default);
    Task HoverAsync(PointD point, bool preserveCursor = false, CancellationToken ct = default);
    Task DragAsync(PointD start, PointD end, bool preserveCursor = false, CancellationToken ct = default);
    void Scroll(int dx, int dy, PointD? at = null, bool preserveCursor = false);
    Task ScrollSmoothAsync(int dxPixels, int dyPixels, int steps, PointD? at = null, CancellationToken ct = default);
    Task ScrollSmoothAsync(int dxPixels, int dyPixels, int steps, PointD? at, bool preserveCursor, CancellationToken ct = default) =>
        ScrollSmoothAsync(dxPixels, dyPixels, steps, at, ct);
    Task TypeTextAsync(string text, CancellationToken ct = default);
    Task PasteReplacingSelectionAsync(string text, CancellationToken ct = default);
    void PressKey(string key);
    void PressHotkey(IReadOnlyList<string> keys);
    void PostMediaKey(MediaKeyKind kind, int repeat = 1);
    void ReleaseAllModifiers();
}

public enum MediaKeyKind
{
    VolumeUp,
    VolumeDown,
    VolumeMute,
    BrightnessUp,
    BrightnessDown,
    PlayPause,
    NextTrack,
    PreviousTrack
}

public sealed record OcrTextTarget(
    string Text,
    RectD LogicalBounds,
    PointD Center,
    float Confidence = 1.0f);

public sealed record AudioInputDeviceInfo(
    string Id,
    string Name,
    bool IsDefault,
    bool IsBluetooth,
    bool IsBuiltIn = false);

public interface IWindowTextReader
{
    Task<string?> ReadFocusedWindowTextAsync(
        string? scope,
        int maxChars,
        bool privacyShieldEnabled,
        IReadOnlyCollection<string> excludedApps,
        CancellationToken ct = default);
}

public interface IAudioInputDeviceProvider
{
    IReadOnlyList<AudioInputDeviceInfo> GetInputDevices();
    AudioInputDeviceInfo? GetDefaultInputDevice() => GetInputDevices().FirstOrDefault(d => d.IsDefault);
    bool IsDefaultOutputBluetooth() => false;
}

public interface IScreenVisionEngine : IDisposable
{
    bool HasPermission { get; }
    void StartLiveBuffer(bool includeSystemAudio = false, int systemAudioSeconds = 90, IReadOnlySet<string>? excludedAppNames = null);
    void StopLiveBuffer();
    void SetActingHighFps(bool high);
    void InvalidateBuffer();
    void UpdateExcludedApps(IReadOnlySet<string> excludedAppNames);
    ulong CurrentRingHash();
    ulong CurrentRoiHash(PointD center, int size = 160);
    double? RegionLuminance(RectD logicalRect);
    Task<CapturedFrame> CaptureActiveContextAsync(
        bool preferActiveWindow = false,
        int? frontmostPid = null,
        PointD? cursorGlobalPoint = null,
        bool privacyShieldEnabled = true,
        IReadOnlySet<string>? excludedAppNames = null,
        IReadOnlyList<RectD>? secureFieldGlobalRects = null,
        int maxWidth = 1280,
        int jpegQuality = 65,
        PointD? retinaCropCenter = null,
        SizeD? retinaCropSize = null,
        PointD? retryMarkerLogical = null,
        CancellationToken ct = default);
    Task<CapturedFrame> ApplyMasksAndReencodeAsync(
        CapturedFrame baseFrame,
        IReadOnlyList<RectD> extraBlockedLogicalRects,
        IReadOnlyList<SoMBadge>? badges = null,
        PointD? retryMarkerLogical = null,
        int jpegQuality = 65,
        CancellationToken ct = default);
    Task WaitForScreenSettleAsync(ulong baselineHash, int maxWaitMs = 1500, bool isHover = false, CancellationToken ct = default);
    Task WaitForScreenSettleAsync(ulong baselineHash, int maxWaitMs, bool isHover, int idleSettleMs, CancellationToken ct = default) =>
        WaitForScreenSettleAsync(baselineHash, maxWaitMs, isHover, ct);
    Task WaitForScrollSettleAsync(int maxWaitMs = 380, CancellationToken ct = default) =>
        Task.Delay(Math.Clamp(maxWaitMs, 0, 140), ct);
    IReadOnlyList<OcrLine>? CachedOcrLinesForFrame(ulong dHash, RectD logicalBounds) => null;
    Task<OcrHit?> FindTextOnScreenAsync(string query, bool privacyShieldEnabled = true, PointD? nearPoint = null, bool accurate = false, CancellationToken ct = default);
    Task<IReadOnlyList<OcrTextTarget>> ExtractOcrTargetsAsync(
        bool privacyShieldEnabled = true,
        bool accurate = false,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OcrTextTarget>>(Array.Empty<OcrTextTarget>());
    short[] SnapshotSystemAudio16k(int? lastSeconds = null);
    void PurgeSystemAudio();
    void ClearScreenHistory() { }
    int ScreenHistoryCount => 0;
    Task<ScreenFilmstrip?> BuildRecentScreenFilmstripAsync(
        double windowSeconds = ScreenHistoryPolicy.MaxAgeSeconds,
        bool privacyShieldEnabled = true,
        IReadOnlySet<string>? excludedAppNames = null,
        CancellationToken ct = default) =>
        Task.FromResult<ScreenFilmstrip?>(null);
}

public interface IScreenRecorderEngine
{
    bool IsRecording { get; }
    int? CountdownSeconds { get; }
    Task<string?> StartRecordingAsync(int countdownSeconds = 0, IReadOnlySet<string>? excludedAppNames = null, Action<int?>? onCountdownTick = null, Action<bool>? onRecordingChanged = null, CancellationToken ct = default);
    Task<string?> StopRecordingAsync();
}

public interface ISystemToolsEngine
{
    string DefaultBrowserName();
    Task<ToolExecResult> OpenAppAsync(string nameOrPath, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default);
    Task<ToolExecResult> CloseAppAsync(string name, IReadOnlySet<string>? excludedAppNames = null, CancellationToken ct = default);
    Task<(bool Ok, string Detail, bool ReusedTab)> OpenUrlAsync(string url, bool activateBrowser = true, bool allowTabReuse = true, int? cdpPort = null, CancellationToken ct = default);
    Task<ToolExecResult> CloseBrowserTabAsync(string urlOrHost, bool allowScriptReuse = true, int? cdpPort = null, CancellationToken ct = default);
    string? GetClipboardIfSafe(bool redactSecrets = true);
    void SetClipboard(string? text);
    bool IsClipboardConcealed();
    IReadOnlyList<string> GetExplorerSelectedPaths(bool redactSecrets = true);
    Task<ToolExecResult> RunShellAsync(string command, int timeoutSeconds = 15, bool sanitizedEnvironment = true, CancellationToken ct = default);
    Task<ToolExecResult> RunScriptAsync(string script, int timeoutSeconds = 8, CancellationToken ct = default);
    Task<ToolExecResult> SetDarkModeAsync(bool? enable, CancellationToken ct = default);
    Task<IReadOnlyList<CdpTabInfo>> ListCdpTabsAsync(int port, CancellationToken ct = default);
    Task<string?> CdpSummaryAsync(int port, CancellationToken ct = default);
    Task<string?> CaptureCdpInteractiveDomAsync(int port, int maxElements = 40, CancellationToken ct = default);
    Task<ToolExecResult> BrowserEvalJsAsync(string script, int? cdpPort = null, CancellationToken ct = default);
    Task<byte[]?> CdpCaptureScreenshotAsync(int port, string? tabId = null, CancellationToken ct = default);
    Task<bool> CdpDispatchClickAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default);
    Task<bool> CdpInsertTextAsync(int port, string tabId, string text, CancellationToken ct = default);
    Task<bool> CdpDispatchKeyAsync(int port, string tabId, string key, CancellationToken ct = default);
    Task<bool> CdpFocusTabAsync(int port, string tabId, CancellationToken ct = default);
    void OpenFileInDefaultEditor(string path);
    void OpenUrlExternal(string url);
    PermissionStatus CheckPermissions();
    Task<string?> ReadFocusedWindowTextAsync(
        string? scope,
        int maxChars,
        bool privacyShieldEnabled,
        IReadOnlyCollection<string> excludedApps,
        CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
}

public interface IAudioCaptureService : IDisposable
{
    event Action<float[], short[]>? AudioFrameCaptured16k;
    bool IsRunning { get; }
    bool IsVoiceProcessingEnabled { get; }
    string? SelectedDeviceId => null;
    bool PreferBuiltInMicOverBluetooth => true;
    void Start();
    void Stop();
    bool SetVoiceProcessingEnabled(bool enabled);
    void ConfigureInputDevice(string? selectedDeviceId, bool preferBuiltInMicOverBluetooth) { }
}

public interface IParakeetStt : IDisposable
{
    bool IsModelDownloaded { get; }
    bool IsLoadedInRam { get; }
    ParakeetModelChoice ActiveModelChoice => ParakeetModelChoice.MultilingualV3;
    void SetActiveModelChoice(ParakeetModelChoice choice) { }
    bool IsModelChoiceDownloaded(ParakeetModelChoice choice) => IsModelDownloaded;
    Task<bool> WarmLoadIfInstalledAsync(CancellationToken ct = default);
    Task<bool> DownloadModelAsync(IProgress<string>? status = null, CancellationToken ct = default);
    Task UnloadFromMemoryAsync();
    void RemoveDownloadedModel();
    Task<string> TranscribePcm16Async(short[] pcm16k, string wakeWord = "benson", CancellationToken ct = default);
}

public interface ISileroVad : IDisposable
{
    bool IsModelCachedOnDisk { get; }
    bool IsReadyForAudioTap { get; }
    VadSnapshot LatestSnapshot { get; }
    void SetEnabled(bool enabled);
    void WarmLoadIfCached();
    Task<bool> DownloadAndLoadAsync(IProgress<string>? status = null, CancellationToken ct = default);
    void PushAudioFloat16k(ReadOnlySpan<float> samples);
    void Reset();
}

public interface ITtsPlayer : IDisposable
{
    bool IsSpeaking { get; }
    bool IsDarianBinaryAvailable(DarianVoiceChoice voice);
    void Speak(string text, DarianVoiceChoice voice, bool allowBargeIn = false, Action<bool>? setMicMuted = null, Func<bool, bool>? setBargeIn = null);
    void Stop();
}

public interface ISoundCuePlayer : IDisposable
{
    void Play(SoundCue cue);
}

public interface IWindowsSpeechEngine : IDisposable
{
    event Action<string, bool>? TranscriptReceived;
    bool IsActive { get; }
    void Start();
    void Stop();
    void FeedAudio16k(ReadOnlySpan<short> pcm16k);
    void ResetBuffer();
    void Flush();
}

public interface IOverlayHost
{
    void CloseSettingsPopover();
    void RecordCommandHistory(string command);
    Task<T> WithStatusPillDodgeAsync<T>(PointD globalPoint, Func<Task<T>> action);
    void SyncStatusPillNow();
    void RunOnUiThread(Action action);
    void ShowSettingsWindow();
    void ToggleCommandBar();
    void RequestQuit();
}
