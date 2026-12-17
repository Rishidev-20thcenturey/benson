using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.State;
using Benson.Core.Vision;

namespace Benson.Core.Brain;

/// <summary>
/// Zero-token local screen watcher:
/// - Polls target display every 1.5s using local dHash + Windows OCR ($0 while waiting)
/// - Auto-expires after 30 minutes or on "cancel watchers" / "stop watching"
/// </summary>
public sealed class LocalWatcherManager : IDisposable
{
    private readonly AppState _appState;
    private readonly IScreenVisionEngine _vision;
    private readonly ISoundCuePlayer _cues;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private LocalWatchSpec? _activeSpec;

    public event Action<string>? TriggeredCommand;
    public event Action<string, bool>? TriggeredCommandWithTrust;

    public LocalWatcherManager(AppState appState, IScreenVisionEngine vision, ISoundCuePlayer cues)
    {
        _appState = appState;
        _vision = vision;
        _cues = cues;
    }

    public bool IsWatching
    {
        get { lock (_lock) return _cts is not null && !_cts.IsCancellationRequested; }
    }

    public void StartWatcher(LocalWatchSpec spec)
    {
        StopWatcher(silent: true);
        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _cts = cts;
            _activeSpec = spec;
        }
        _appState.ActiveWatcherSummary = spec.Label;
        _appState.AppendLog($"Watcher started: {spec.Label}");
        _cues.Play(SoundCue.Wake);

        _ = Task.Run(() => RunLoopAsync(spec, cts.Token), cts.Token);
    }

    public void StopWatcher(bool silent = false)
    {
        CancellationTokenSource? cts;
        bool wasActive;
        lock (_lock)
        {
            cts = _cts;
            wasActive = cts is not null;
            _cts = null;
            _activeSpec = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _appState.ActiveWatcherSummary = null;
        if (wasActive && !silent)
        {
            _cues.Play(SoundCue.Abort);
            _appState.AppendLog("Watcher cancelled.");
        }
    }

    private async Task RunLoopAsync(LocalWatchSpec spec, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        ulong lastHash = 0;
        bool sawMovement = false;
        int stablePolls = 0;

        try
        {
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                if (spec.Trigger == WatchTriggerKind.OcrKeyword && !string.IsNullOrWhiteSpace(spec.Keyword))
                {
                    var hit = await _vision.FindTextOnScreenAsync(spec.Keyword, _appState.EnablePrivacyShield, ct: ct).ConfigureAwait(false);
                    if (hit is not null)
                    {
                        Fire(spec, $"Detected \"{spec.Keyword}\" on screen.");
                        return;
                    }
                }
                else
                {
                    ulong hash = _vision.CurrentRingHash();
                    if (hash == 0)
                    {
                        var frame = await _vision.CaptureActiveContextAsync(
                            maxWidth: 480,
                            jpegQuality: 45,
                            privacyShieldEnabled: _appState.EnablePrivacyShield,
                            excludedAppNames: _appState.ExcludedAppNameSet(),
                            ct: ct).ConfigureAwait(false);
                        hash = frame.DHash;
                    }
                    if (hash == 0) continue;
                    if (lastHash == 0)
                    {
                        lastHash = hash;
                        continue;
                    }
                    int dist = VisionMath.HammingDistance(lastHash, hash);
                    lastHash = hash;
                    if (dist > 3)
                    {
                        sawMovement = true;
                        stablePolls = 0;
                    }
                    else if (sawMovement)
                    {
                        stablePolls++;
                        if (stablePolls >= 3)
                        {
                            Fire(spec, $"Looks finished: {spec.Label}.");
                            return;
                        }
                    }
                }
            }

            if (!ct.IsCancellationRequested)
            {
                StopWatcher(silent: true);
                _appState.AppendLog($"Watcher expired after 30 min: {spec.Label}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _appState.AppendLog($"Watcher error: {ex.Message}");
            StopWatcher(silent: true);
        }
    }

    private void Fire(LocalWatchSpec spec, string message)
    {
        StopWatcher(silent: true);
        _cues.Play(SoundCue.Done);
        _appState.AppendLog($"Watcher fired: {spec.Label}");
        if (!string.IsNullOrWhiteSpace(spec.FollowUpCommand))
        {
            var trustedHandler = TriggeredCommandWithTrust;
            if (trustedHandler is not null)
                trustedHandler(spec.FollowUpCommand, spec.FromUntrustedPlan);
            else
                TriggeredCommand?.Invoke(spec.FollowUpCommand);
        }
        else
            _appState.ShowReply(message, autoHideAfter: 6.0);
    }

    public void Dispose() => StopWatcher(silent: true);
}
