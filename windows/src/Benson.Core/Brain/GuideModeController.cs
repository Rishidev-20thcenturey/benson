using System.ComponentModel;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.State;
using Benson.Core.Vision;

namespace Benson.Core.Brain;

public sealed record GuideStepItem(Guid Id, RectD Rect, string Label)
{
    public PointD Center => Rect.Center;
}

/// <summary>
/// Interactive "Guide Me" HUD Mode Controller:
/// - Lights up Step k/N on the HUD overlay
/// - Auto-advances on user click inside target (inset -36px, 0.35s debounce) or local dHash transition (&gt;=14 bits for 2 ticks after 1.2s)
/// </summary>
public sealed class GuideModeController : INotifyPropertyChanged, IDisposable
{
    private readonly AppState _appState;
    private readonly IScreenVisionEngine _vision;
    private readonly ISoundCuePlayer _cues;
    private readonly IOverlayHost _overlay;
    private readonly object _lock = new();
    private List<GuideStepItem> _activeSteps = [];
    private int _currentStepIndex;
    private DateTimeOffset _lastAdvanceAt;
    private CancellationTokenSource? _monitorCts;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? StateChanged;

    public GuideModeController(AppState appState, IScreenVisionEngine vision, ISoundCuePlayer cues, IOverlayHost overlay)
    {
        _appState = appState;
        _vision = vision;
        _cues = cues;
        _overlay = overlay;
    }

    public IReadOnlyList<GuideStepItem> ActiveSteps
    {
        get { lock (_lock) return [.. _activeSteps]; }
    }

    public int CurrentStepIndex
    {
        get { lock (_lock) return _currentStepIndex; }
    }

    public bool IsActive
    {
        get { lock (_lock) return _activeSteps.Count > 0 && _currentStepIndex < _activeSteps.Count; }
    }

    public GuideStepItem? CurrentStep
    {
        get { lock (_lock) return (_activeSteps.Count > 0 && _currentStepIndex < _activeSteps.Count) ? _activeSteps[_currentStepIndex] : null; }
    }

    public string StepProgressLabel
    {
        get { lock (_lock) return IsActive ? $"{_currentStepIndex + 1}/{_activeSteps.Count}" : string.Empty; }
    }

    public void Start(IReadOnlyList<GuideStepItem> steps)
    {
        if (steps.Count == 0)
        {
            Stop();
            return;
        }
        lock (_lock)
        {
            CancelMonitorLocked();
            _activeSteps = steps.ToList();
            _currentStepIndex = 0;
            _lastAdvanceAt = DateTimeOffset.UtcNow;
        }
        _cues.Play(SoundCue.Wake);
        _appState.AppendLog($"Guide Mode started ({steps.Count} step{(steps.Count == 1 ? "" : "s")})");
        NotifyChanged();
        StartLocalTransitionWatch();
    }

    public void AdvanceStep()
    {
        bool complete = false;
        lock (_lock)
        {
            if (_activeSteps.Count == 0 || _currentStepIndex >= _activeSteps.Count) return;
            _lastAdvanceAt = DateTimeOffset.UtcNow;
            if (_currentStepIndex + 1 < _activeSteps.Count)
                _currentStepIndex++;
            else
                complete = true;
        }
        if (complete)
        {
            Stop(completed: true);
        }
        else
        {
            _cues.Play(SoundCue.Wake);
            NotifyChanged();
            StartLocalTransitionWatch();
        }
    }

    public void Stop(bool completed = false)
    {
        bool wasActive;
        lock (_lock)
        {
            CancelMonitorLocked();
            wasActive = _activeSteps.Count > 0;
            _activeSteps.Clear();
            _currentStepIndex = 0;
        }
        NotifyChanged();
        if (wasActive)
        {
            _cues.Play(completed ? SoundCue.Done : SoundCue.Abort);
            if (completed) _appState.ShowReply("All guide steps complete.", autoHideAfter: 2.8);
        }
    }

    public void HandleUserClick(PointD globalPoint)
    {
        GuideStepItem? step;
        DateTimeOffset last;
        lock (_lock)
        {
            if (_activeSteps.Count == 0 || _currentStepIndex >= _activeSteps.Count) return;
            step = _activeSteps[_currentStepIndex];
            last = _lastAdvanceAt;
        }
        if ((DateTimeOffset.UtcNow - last).TotalSeconds <= 0.35) return;
        if (step.Rect.InsetBy(-36, -36).Contains(globalPoint))
            AdvanceStep();
    }

    private void StartLocalTransitionWatch()
    {
        ulong baseline = _vision.CurrentRingHash();
        if (baseline == 0) return;
        CancellationTokenSource cts;
        int watchedIndex;
        lock (_lock)
        {
            CancelMonitorLocked();
            cts = new CancellationTokenSource();
            _monitorCts = cts;
            watchedIndex = _currentStepIndex;
        }
        _ = Task.Run(async () =>
        {
            int significantTicks = 0;
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(550, cts.Token).ConfigureAwait(false);
                    if (!IsActive || CurrentStepIndex != watchedIndex) return;
                    ulong nowHash = _vision.CurrentRingHash();
                    if (nowHash == 0) continue;
                    int dist = VisionMath.HammingDistance(nowHash, baseline);
                    if (dist >= 14)
                    {
                        significantTicks++;
                        if (significantTicks >= 2 && (DateTimeOffset.UtcNow - _lastAdvanceAt).TotalSeconds > 1.2)
                        {
                            AdvanceStep();
                            return;
                        }
                    }
                    else
                    {
                        significantTicks = 0;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, cts.Token);
    }

    private void CancelMonitorLocked()
    {
        if (_monitorCts is not null)
        {
            try { _monitorCts.Cancel(); } catch { }
            _monitorCts.Dispose();
            _monitorCts = null;
        }
    }

    private void NotifyChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveSteps)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentStepIndex)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentStep)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StepProgressLabel)));
        StateChanged?.Invoke();
        _overlay.SyncStatusPillNow();
    }

    public void Dispose()
    {
        lock (_lock) CancelMonitorLocked();
    }
}
