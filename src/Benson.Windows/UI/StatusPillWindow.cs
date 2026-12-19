using System.ComponentModel;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.State;
using Wpf = System.Windows;
using WpfAnim = System.Windows.Media.Animation;
using WpfControls = System.Windows.Controls;
using WpfEffects = System.Windows.Media.Effects;
using WpfInput = System.Windows.Input;
using WpfMedia = System.Windows.Media;
using WpfShapes = System.Windows.Shapes;
using WpfThreading = System.Windows.Threading;

namespace Benson.Windows.UI;

/// <summary>
/// Top-center non-activating floating status pill:
/// - Luminous 5-lobe rotating blue glass orb (paused when hidden for 0% idle GPU)
/// - Frosted dark narrating pill + white circular [■] stop button
/// - Interactive Guide Mode pill (Step k/N, Next, Done)
/// - Undo chip (↩ Undo · summary)
/// - Clickable Background Browser Mini-PiP card (192×100)
/// - SafetyGate confirmation popover (width 344) with Cancel / This session / Confirm
/// - 220 ms hide debounce, live StealthOnScreenShare exclusion, and temporary click dodge
/// </summary>
public sealed class StatusPillWindow : Wpf.Window, IDisposable
{
    public const double PillWindowWidth = 368.0;

    private readonly AppState _appState;
    private readonly GuideModeController _guide;
    private readonly Func<bool> _hasRunningTask;
    private readonly Action _onEmergencyStop;
    private readonly Action _onStopRecording;
    private readonly Action _onUndoLastTask;
    private readonly Action<string?> _onFocusPipTab;
    private readonly Action<bool, bool> _onResolveConfirmation;
    private readonly Action? _onResumeFromPause;

    private readonly WpfThreading.DispatcherTimer _hideDebounceTimer;
    private readonly WpfThreading.DispatcherTimer _openMicTimer;

    // Visual containers
    private readonly WpfControls.StackPanel _rootStack;
    private readonly WpfControls.Grid _orbHost;
    private readonly WpfShapes.Ellipse _orbGlow;
    private readonly WpfControls.Grid _orbLobesHost;
    private readonly WpfShapes.Ellipse[] _orbLobes = new WpfShapes.Ellipse[5];
    private readonly WpfShapes.Ellipse _orbCore;
    private readonly WpfMedia.RotateTransform _orbitRotate;
    private readonly WpfMedia.ScaleTransform _breatheScale;
    private readonly WpfShapes.Path _waveformEmblem;
    private readonly WpfShapes.Path _pointerEmblem;

    private readonly WpfControls.Border _statusPill;
    private readonly WpfShapes.Ellipse _recDot;
    private readonly WpfControls.TextBlock _statusText;
    private readonly WpfControls.Button _resumeButton;
    private readonly WpfControls.Button _stopButton;
    private readonly WpfControls.Button _dismissErrorButton;

    private readonly WpfControls.Border _openMicPill;
    private readonly WpfControls.Border _openMicProgressFill;
    private const double OpenMicBarMaxWidth = 148.0;

    private readonly WpfControls.Border _guidePill;
    private readonly WpfControls.TextBlock _guideStepText;

    private readonly WpfControls.Button _undoChipButton;
    private readonly WpfControls.TextBlock _undoDotText;
    private readonly WpfControls.TextBlock _undoSummaryText;

    private readonly WpfControls.Button _pipCardButton;
    private readonly WpfControls.TextBlock _pipTitleText;
    private readonly WpfControls.Image _pipImage;

    private readonly WpfControls.Border _confirmCard;
    private readonly WpfControls.TextBlock _confirmSummaryText;
    private readonly WpfControls.TextBlock _confirmReasonText;
    private readonly WpfControls.Border _confirmPreviewBorder;
    private readonly WpfControls.TextBlock _confirmPreviewText;
    private readonly WpfControls.Button _confirmSessionBtn;
    private readonly WpfControls.TextBlock _confirmVoiceHint;

    private static readonly TimeSpan ConfirmationClickCooldown = TimeSpan.FromMilliseconds(300);

    private bool _isOrbAnimating;
    private int _dodgeDepth;
    private RectD _dodgedFrame;
    private PendingConfirmation? _lastConfirmation;
    private DateTime _confirmShownAtUtc;
    private bool _disposed;
    private string _lastOrbPaletteKey = string.Empty;
    private byte[]? _lastPipBytes;
    private string? _activePipTabId;

    public StatusPillWindow(
        AppState appState,
        GuideModeController guide,
        Func<bool> hasRunningTask,
        Action onEmergencyStop,
        Action onStopRecording,
        Action onUndoLastTask,
        Action<string?> onFocusPipTab,
        Action<bool, bool> onResolveConfirmation,
        Action? onResumeFromPause = null)
    {
        _appState = appState;
        _guide = guide;
        _hasRunningTask = hasRunningTask;
        _onEmergencyStop = onEmergencyStop;
        _onStopRecording = onStopRecording;
        _onUndoLastTask = onUndoLastTask;
        _onFocusPipTab = onFocusPipTab;
        _onResolveConfirmation = onResolveConfirmation;
        _onResumeFromPause = onResumeFromPause;

        Title = "Benson Status";
        Width = PillWindowWidth;
        SizeToContent = Wpf.SizeToContent.Height;
        AllowsTransparency = true;
        WindowStyle = Wpf.WindowStyle.None;
        Background = WpfHelpers.TransparentBrush;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = Wpf.ResizeMode.NoResize;
        Focusable = false;

        WpfHelpers.ApplyOverlayWindowStyles(this, clickThrough: false, noActivate: true);
        WpfHelpers.SetStealthExcludeFromCapture(this, _appState.StealthOnScreenShare);

        // 1. Orb
        (_orbHost, _orbGlow, _orbLobesHost, _orbCore, _orbitRotate, _breatheScale, _waveformEmblem, _pointerEmblem) = BuildOrb();

        // 2. Narrating status pill (active, paused with Resume/Stop, or error with dismiss X)
        (_statusPill, _recDot, _statusText, _resumeButton, _stopButton, _dismissErrorButton) = BuildStatusPill();

        // 2b. Dimmed open-mic indicator pill with draining countdown bar
        (_openMicPill, _openMicProgressFill) = BuildOpenMicPill();

        // 3. Guide mode pill
        (_guidePill, _guideStepText) = BuildGuidePill();

        // 4. Undo chip
        (_undoChipButton, _undoDotText, _undoSummaryText) = BuildUndoChip();

        // 5. Mini-PiP card
        (_pipCardButton, _pipTitleText, _pipImage) = BuildPipCard();

        // 6. Confirm popover card
        (_confirmCard, _confirmSummaryText, _confirmReasonText, _confirmPreviewBorder, _confirmPreviewText, _confirmSessionBtn, _confirmVoiceHint) = BuildConfirmCard();

        _rootStack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            Margin = new Wpf.Thickness(10, 4, 10, 14)
        };
        _rootStack.Children.Add(_orbHost);
        _rootStack.Children.Add(_statusPill);
        _rootStack.Children.Add(_openMicPill);
        _rootStack.Children.Add(_guidePill);
        _rootStack.Children.Add(_undoChipButton);
        _rootStack.Children.Add(_confirmCard);
        _rootStack.Children.Add(_pipCardButton);

        Content = _rootStack;

        _hideDebounceTimer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _hideDebounceTimer.Tick += (_, _) =>
        {
            _hideDebounceTimer.Stop();
            if (_disposed) return;
            if (!IsActiveState())
            {
                _openMicTimer.Stop();
                SetOrbAnimating(false);
                if (IsVisible) Hide();
            }
        };

        _openMicTimer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _openMicTimer.Tick += (_, _) => UpdateOpenMicCountdownBar();

        _appState.PropertyChanged += OnAppStatePropertyChanged;
        _guide.StateChanged += OnGuideStateChanged;

        // Pre-warm HWND for 0 ms wake reveal while keeping window hidden
        PositionOnPrimaryTopCenter();
        WpfHelpers.EnsureWindowHandle(this);
        SyncOnUiThread();
    }

    public void SyncNow()
    {
        if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess())
            SyncOnUiThread();
        else
            Dispatcher.BeginInvoke(SyncOnUiThread);
    }

    public void HideImmediately()
    {
        if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        void DoHide()
        {
            _hideDebounceTimer.Stop();
            _openMicTimer.Stop();
            _dodgeDepth = 0;
            _lastConfirmation = null;
            WpfHelpers.ApplyOverlayWindowStyles(this, clickThrough: false, noActivate: true);
            SetOrbAnimating(false);
            if (IsVisible) Hide();
        }
        if (Dispatcher.CheckAccess()) DoHide();
        else Dispatcher.BeginInvoke(DoHide);
    }

    protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_disposed)
            WpfHelpers.SetStealthExcludeFromCapture(this, _appState.StealthOnScreenShare);
    }

    public async Task<T> WithTemporaryDodgeAsync<T>(PointD globalPoint, Func<Task<T>> action)
    {
        if (_disposed)
            return await action().ConfigureAwait(false);

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            if (_appState.PendingConfirmation is not null)
                throw new InvalidOperationException("Blocked click on active confirmation dialog");
            return await action().ConfigureAwait(false);
        }

        (bool blocked, bool dodged) = await Dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
                return (false, false);

            double scale = WpfHelpers.GetDpiScale(this);
            if (_appState.PendingConfirmation is not null)
            {
                double confirmPad = Math.Max(12.0, 12.0 * scale);
                if (IsVisible)
                {
                    var confirmFrame = WpfHelpers.GetWindowPhysicalBounds(this);
                    if (confirmFrame.InsetBy(-confirmPad, -confirmPad).Contains(globalPoint))
                        return (true, false);
                }
                else if (_dodgeDepth > 0 && _dodgedFrame.InsetBy(-confirmPad, -confirmPad).Contains(globalPoint))
                {
                    return (true, false);
                }
                return (false, false);
            }

            if (!IsVisible && _dodgeDepth == 0)
                return (false, false);

            var frame = _dodgeDepth > 0 ? _dodgedFrame : WpfHelpers.GetWindowPhysicalBounds(this);
            double pad = 36.0 * scale;
            if (!frame.InsetBy(-pad, -pad).Contains(globalPoint))
                return (false, false);

            if (_dodgeDepth == 0)
            {
                _dodgedFrame = frame;
                WpfHelpers.ApplyOverlayWindowStyles(this, clickThrough: true, noActivate: true);
                Hide();
            }
            _dodgeDepth++;
            return (false, true);
        });

        if (blocked)
            throw new InvalidOperationException("Blocked click on active confirmation dialog");

        if (!dodged)
            return await action().ConfigureAwait(false);

        try
        {
            await Task.Delay(25).ConfigureAwait(false);
            return await action().ConfigureAwait(false);
        }
        finally
        {
            if (!_disposed && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed) return;
                    if (_dodgeDepth > 0) _dodgeDepth--;
                    if (_dodgeDepth == 0)
                    {
                        WpfHelpers.ApplyOverlayWindowStyles(this, clickThrough: false, noActivate: true);
                        if (IsActiveState()) SyncOnUiThread();
                    }
                });
            }
        }
    }

    private void OnAppStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.Phase):
            case nameof(AppState.PendingConfirmation):
            case nameof(AppState.CanUndoLastTask):
            case nameof(AppState.LastTaskUndoSummary):
            case nameof(AppState.BackgroundPipThumbnail):
            case nameof(AppState.BackgroundPipTabTitle):
            case nameof(AppState.BackgroundPipTabId):
            case nameof(AppState.IsScreenRecording):
            case nameof(AppState.ScreenRecordingCountdown):
            case nameof(AppState.LiveStatusText):
            case nameof(AppState.ErrorPillLabel):
            case nameof(AppState.PausedByUserTakeover):
            case nameof(AppState.IsSessionAwake):
            case nameof(AppState.IsWakeListeningEnabled):
            case nameof(AppState.ListeningEnabled):
            case nameof(AppState.IsListeningPausedForLock):
            case nameof(AppState.OpenSessionDeadline):
            case nameof(AppState.OpenSessionDuration):
            case nameof(AppState.StatusPillPlacement):
            case nameof(AppState.StealthOnScreenShare):
            case nameof(AppState.RequireVoiceConfirmation):
                SyncNow();
                break;
        }
    }

    private void OnGuideStateChanged() => SyncNow();

    private bool IsActiveState()
    {
        bool hasBlocking = StatusPillPolicy.HasBlockingPillContent(
            _appState.Phase,
            _appState.PendingConfirmation is not null,
            _appState.IsScreenRecording,
            _appState.ScreenRecordingCountdown,
            _appState.CanUndoLastTask,
            _appState.ErrorPillLabel,
            _appState.PausedByUserTakeover,
            _guide.IsActive);

        if (hasBlocking) return true;

        return StatusPillPolicy.ShowsOpenMicIndicator(
            _appState.Phase,
            _appState.IsSessionAwake,
            _appState.IsWakeListeningEnabled,
            _appState.IsListeningPausedForLock,
            hasOtherPillContent: false);
    }

    private void SyncOnUiThread()
    {
        if (_disposed) return;

        WpfHelpers.SetStealthExcludeFromCapture(this, _appState.StealthOnScreenShare);

        if (!IsActiveState())
        {
            _lastConfirmation = null;
            _openMicTimer.Stop();
            if (IsVisible && !_hideDebounceTimer.IsEnabled)
                _hideDebounceTimer.Start();
            else if (!IsVisible)
                SetOrbAnimating(false);
            return;
        }

        _hideDebounceTimer.Stop();
        bool wasConfirmVisible = IsVisible && _confirmCard.Visibility == Wpf.Visibility.Visible;

        var phase = _appState.Phase;
        var pending = _appState.PendingConfirmation;
        var isRec = _appState.IsScreenRecording;
        var countdown = _appState.ScreenRecordingCountdown;
        var isRecActive = isRec || (countdown ?? 0) > 0;
        var guideActive = _guide.IsActive;
        var canUndo = _appState.CanUndoLastTask;
        var errorLabel = _appState.ErrorPillLabel;
        var pausedByUser = _appState.PausedByUserTakeover;

        bool hasBlocking = StatusPillPolicy.HasBlockingPillContent(
            phase,
            pending is not null,
            isRec,
            countdown,
            canUndo,
            errorLabel,
            pausedByUser,
            guideActive);

        bool isUndoChipOnly = StatusPillPolicy.ShowsUndoChipOnly(
            phase,
            canUndo,
            pending is not null,
            isRec,
            countdown,
            guideActive,
            errorLabel,
            pausedByUser);

        bool isOpenMicOnly = StatusPillPolicy.ShowsOpenMicIndicator(
            phase,
            _appState.IsSessionAwake,
            _appState.IsWakeListeningEnabled,
            _appState.IsListeningPausedForLock,
            hasBlocking);

        bool isPausedState = !isRecActive &&
                             pending is null &&
                             (phase == JarvisPhase.Paused || (pausedByUser && phase is JarvisPhase.Sleeping or JarvisPhase.Acting));

        bool isErrorState = !isRecActive &&
                            pending is null &&
                            !isPausedState &&
                            (phase == JarvisPhase.Error || (!string.IsNullOrWhiteSpace(errorLabel) && phase == JarvisPhase.Sleeping));

        bool showOrb = !isUndoChipOnly && !isOpenMicOnly;

        // Orb
        _orbHost.Visibility = showOrb ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        if (showOrb)
        {
            var effectiveOrbPhase = isPausedState
                ? JarvisPhase.Paused
                : (isErrorState ? JarvisPhase.Error : phase);
            UpdateOrbAppearance(effectiveOrbPhase, isRecActive);
            bool showWave = effectiveOrbPhase == JarvisPhase.Listening && !isRecActive;
            _waveformEmblem.Visibility = showWave ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _pointerEmblem.Visibility = showWave ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
        }

        // Open-mic dimmed indicator
        if (isOpenMicOnly)
        {
            _openMicPill.Visibility = Wpf.Visibility.Visible;
            UpdateOpenMicCountdownBar();
            if (!_openMicTimer.IsEnabled) _openMicTimer.Start();
        }
        else
        {
            _openMicPill.Visibility = Wpf.Visibility.Collapsed;
            _openMicTimer.Stop();
        }

        // Undo chip
        if (isUndoChipOnly)
        {
            _undoChipButton.Visibility = Wpf.Visibility.Visible;
            var summary = _appState.LastTaskUndoSummary;
            bool hasSummary = !string.IsNullOrWhiteSpace(summary);
            _undoDotText.Visibility = hasSummary ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _undoSummaryText.Visibility = hasSummary ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _undoSummaryText.Text = summary;
        }
        else
        {
            _undoChipButton.Visibility = Wpf.Visibility.Collapsed;
        }

        // Confirm / Guide / Status pill
        if (isUndoChipOnly || isOpenMicOnly)
        {
            _confirmCard.Visibility = Wpf.Visibility.Collapsed;
            _guidePill.Visibility = Wpf.Visibility.Collapsed;
            _statusPill.Visibility = Wpf.Visibility.Collapsed;
        }
        else if (pending is not null)
        {
            _confirmCard.Visibility = Wpf.Visibility.Visible;
            _guidePill.Visibility = Wpf.Visibility.Collapsed;
            _statusPill.Visibility = Wpf.Visibility.Collapsed;

            _confirmSummaryText.Text = pending.Summary;
            bool hasReason = !string.IsNullOrWhiteSpace(pending.Reason);
            _confirmReasonText.Visibility = hasReason ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _confirmReasonText.Text = pending.Reason;

            bool hasPreview = !string.IsNullOrWhiteSpace(pending.CommandPreview);
            _confirmPreviewBorder.Visibility = hasPreview ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _confirmPreviewText.Text = pending.CommandPreview;

            _confirmSessionBtn.Visibility = pending.AllowSessionRemember ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _confirmVoiceHint.Visibility = _appState.RequireVoiceConfirmation ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        }
        else if (guideActive && phase == JarvisPhase.Sleeping && !isRecActive && !isPausedState && !isErrorState)
        {
            _confirmCard.Visibility = Wpf.Visibility.Collapsed;
            _guidePill.Visibility = Wpf.Visibility.Visible;
            _statusPill.Visibility = Wpf.Visibility.Collapsed;
            _guideStepText.Text = $"Step {_guide.StepProgressLabel}";
        }
        else
        {
            _confirmCard.Visibility = Wpf.Visibility.Collapsed;
            _guidePill.Visibility = Wpf.Visibility.Collapsed;
            _statusPill.Visibility = Wpf.Visibility.Visible;
            _recDot.Visibility = isRecActive ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _statusText.Text = ResolveStatusTitle(phase, isRec, countdown, guideActive, errorLabel, pausedByUser);

            if (isErrorState)
            {
                _statusPill.BorderBrush = WpfHelpers.HexBrush("#66FF5A5F");
                _statusText.Foreground = WpfHelpers.HexBrush("#FFFFB4B7");
                _resumeButton.Visibility = Wpf.Visibility.Collapsed;
                _stopButton.Visibility = Wpf.Visibility.Collapsed;
                _dismissErrorButton.Visibility = Wpf.Visibility.Visible;
            }
            else if (isPausedState)
            {
                _statusPill.BorderBrush = WpfHelpers.HexBrush("#66FFB340");
                _statusText.Foreground = WpfHelpers.WhiteBrush;
                _resumeButton.Visibility = _onResumeFromPause is not null ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
                _stopButton.Visibility = Wpf.Visibility.Visible;
                _stopButton.ToolTip = "Cancel paused task";
                _dismissErrorButton.Visibility = Wpf.Visibility.Collapsed;
            }
            else
            {
                _statusPill.BorderBrush = WpfHelpers.HexBrush("#33FFFFFF");
                _statusText.Foreground = WpfHelpers.WhiteBrush;
                _resumeButton.Visibility = Wpf.Visibility.Collapsed;
                _stopButton.Visibility = Wpf.Visibility.Visible;
                _stopButton.ToolTip = isRecActive ? "Stop screen recording" : "Stop Benson immediately";
                _dismissErrorButton.Visibility = Wpf.Visibility.Collapsed;
            }
        }

        // Background Mini-PiP card
        var pipBytes = _appState.BackgroundPipThumbnail;
        if (!isUndoChipOnly && !isOpenMicOnly && !isErrorState && pending is null && pipBytes is { Length: > 0 })
        {
            if (!ReferenceEquals(pipBytes, _lastPipBytes))
            {
                _lastPipBytes = pipBytes;
                _pipImage.Source = WpfHelpers.DecodeImageFromBytes(pipBytes);
            }
            var title = _appState.BackgroundPipTabTitle;
            _pipTitleText.Text = string.IsNullOrWhiteSpace(title) ? "Background Tab" : title;
            _activePipTabId = _appState.BackgroundPipTabId;
            _pipCardButton.Visibility = _pipImage.Source is not null ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        }
        else
        {
            _pipCardButton.Visibility = Wpf.Visibility.Collapsed;
        }

        PositionOnPrimaryTopCenter();

        if (!IsVisible && _dodgeDepth == 0)
        {
            Show();
            WpfHelpers.SetStealthExcludeFromCapture(this, _appState.StealthOnScreenShare);
            Topmost = true;
        }

        bool isConfirmVisible = IsVisible && _confirmCard.Visibility == Wpf.Visibility.Visible && pending is not null && !isUndoChipOnly;
        if (isConfirmVisible)
        {
            if (!wasConfirmVisible || !ReferenceEquals(pending, _lastConfirmation))
            {
                _lastConfirmation = pending;
                _confirmShownAtUtc = DateTime.UtcNow;
            }
        }
        else if (pending is null || isUndoChipOnly)
        {
            _lastConfirmation = null;
        }

        SetOrbAnimating(IsVisible && _dodgeDepth == 0 && showOrb && !isErrorState && !isPausedState);
    }

    private string ResolveStatusTitle(
        JarvisPhase phase,
        bool isRec,
        int? countdown,
        bool guideActive,
        string? errorLabel,
        bool pausedByUser) =>
        StatusPillPolicy.ResolvedStatusTitle(
            phase,
            _appState.LiveStatusText,
            isRec,
            countdown,
            guideActive,
            _guide.StepProgressLabel,
            liveStatusTarget: string.Empty,
            errorLabel: errorLabel,
            pausedByUserTakeover: pausedByUser);

    private void PositionOnPrimaryTopCenter()
    {
        var primary = WpfHelpers.GetPrimaryScreenDipBounds();
        var placement = StatusPillPolicy.ParsePlacement(_appState.StatusPillPlacement);
        double targetLeft = StatusPillPolicy.PanelOriginX(placement, primary, PillWindowWidth, margin: 8.0);
        double targetTop = primary.Y + 6.0;
        if (Math.Abs(Left - targetLeft) > 0.5) Left = targetLeft;
        if (Math.Abs(Top - targetTop) > 0.5) Top = targetTop;
    }

    private void UpdateOpenMicCountdownBar()
    {
        if (_disposed || _openMicPill.Visibility != Wpf.Visibility.Visible)
        {
            _openMicTimer.Stop();
            return;
        }

        double fraction = 1.0;
        if (_appState.OpenSessionDeadline is { } deadline && _appState.OpenSessionDuration > 0.1)
        {
            double remaining = (deadline - DateTimeOffset.UtcNow).TotalSeconds;
            fraction = Math.Clamp(remaining / _appState.OpenSessionDuration, 0.0, 1.0);
        }
        _openMicProgressFill.Width = Math.Max(0.0, OpenMicBarMaxWidth * fraction);
    }

    private void UpdateOrbAppearance(JarvisPhase phase, bool isRecActive)
    {
        string key = isRecActive ? "rec" : phase.ToString();
        if (_lastOrbPaletteKey == key) return;
        _lastOrbPaletteKey = key;

        (WpfMedia.Color outer, WpfMedia.Color core, WpfMedia.Color rim) = isRecActive
            ? (WpfHelpers.RgbF(1.0, 0.36, 0.38), WpfHelpers.RgbF(0.90, 0.16, 0.22), WpfHelpers.RgbF(1.0, 0.80, 0.82))
            : phase switch
            {
                JarvisPhase.Listening => (WpfHelpers.RgbF(0.36, 0.78, 1.0), WpfHelpers.RgbF(0.16, 0.56, 0.98), WpfHelpers.RgbF(0.78, 0.94, 1.0)),
                JarvisPhase.Thinking => (WpfHelpers.RgbF(0.48, 0.70, 1.0), WpfHelpers.RgbF(0.34, 0.52, 0.98), WpfHelpers.RgbF(0.84, 0.90, 1.0)),
                JarvisPhase.Acting => (WpfHelpers.RgbF(0.34, 0.76, 1.0), WpfHelpers.RgbF(0.14, 0.54, 0.98), WpfHelpers.RgbF(0.80, 0.95, 1.0)),
                JarvisPhase.Confirming or JarvisPhase.Paused => (WpfHelpers.RgbF(1.0, 0.72, 0.32), WpfHelpers.RgbF(0.95, 0.52, 0.14), WpfHelpers.RgbF(1.0, 0.92, 0.76)),
                JarvisPhase.Error => (WpfHelpers.RgbF(1.0, 0.36, 0.38), WpfHelpers.RgbF(0.88, 0.18, 0.22), WpfHelpers.RgbF(1.0, 0.80, 0.82)),
                _ => (WpfHelpers.RgbF(0.40, 0.76, 1.0), WpfHelpers.RgbF(0.20, 0.55, 0.96), WpfHelpers.RgbF(0.82, 0.94, 1.0))
            };

        _orbGlow.Fill = WpfHelpers.BrushOf(outer, 0.38);

        var lobeGrad = new WpfMedia.RadialGradientBrush
        {
            Center = new Wpf.Point(0.5, 0.5),
            GradientOrigin = new Wpf.Point(0.5, 0.5),
            RadiusX = 0.68,
            RadiusY = 0.68
        };
        lobeGrad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.Rgba(rim.R, rim.G, rim.B, 0.92), 0.1));
        lobeGrad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.Rgba(outer.R, outer.G, outer.B, 0.88), 0.55));
        lobeGrad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.Rgba(core.R, core.G, core.B, 0.75), 1.0));
        WpfHelpers.Freeze(lobeGrad);

        for (int i = 0; i < _orbLobes.Length; i++)
            _orbLobes[i].Fill = lobeGrad;

        var coreGrad = new WpfMedia.RadialGradientBrush
        {
            Center = new Wpf.Point(0.32, 0.28),
            GradientOrigin = new Wpf.Point(0.26, 0.22),
            RadiusX = 0.78,
            RadiusY = 0.78
        };
        coreGrad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.Rgba(rim.R, rim.G, rim.B, 0.95), 0.08));
        coreGrad.GradientStops.Add(new WpfMedia.GradientStop(WpfHelpers.Rgba(outer.R, outer.G, outer.B, 0.92), 0.52));
        coreGrad.GradientStops.Add(new WpfMedia.GradientStop(core, 1.0));
        WpfHelpers.Freeze(coreGrad);
        _orbCore.Fill = coreGrad;

        _orbLobesHost.Effect = WpfHelpers.MakeShadow(blurRadius: 12, shadowDepth: 3, opacity: 0.35, color: core);
    }

    private void SetOrbAnimating(bool active)
    {
        if (active == _isOrbAnimating) return;
        _isOrbAnimating = active;
        if (active)
        {
            var rotateAnim = new WpfAnim.DoubleAnimation(0, 360, new Wpf.Duration(TimeSpan.FromSeconds(9.0)))
            {
                RepeatBehavior = WpfAnim.RepeatBehavior.Forever
            };
            _orbitRotate.BeginAnimation(WpfMedia.RotateTransform.AngleProperty, rotateAnim);

            var ease = new WpfAnim.SineEase { EasingMode = WpfAnim.EasingMode.EaseInOut };
            var scaleXAnim = new WpfAnim.DoubleAnimation(1.0, 1.06, new Wpf.Duration(TimeSpan.FromSeconds(1.5)))
            {
                AutoReverse = true,
                RepeatBehavior = WpfAnim.RepeatBehavior.Forever,
                EasingFunction = ease
            };
            var scaleYAnim = new WpfAnim.DoubleAnimation(1.0, 1.06, new Wpf.Duration(TimeSpan.FromSeconds(1.5)))
            {
                AutoReverse = true,
                RepeatBehavior = WpfAnim.RepeatBehavior.Forever,
                EasingFunction = ease
            };
            _breatheScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleXProperty, scaleXAnim);
            _breatheScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleYProperty, scaleYAnim);
        }
        else
        {
            _orbitRotate.BeginAnimation(WpfMedia.RotateTransform.AngleProperty, null);
            _orbitRotate.Angle = 0;
            _breatheScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleXProperty, null);
            _breatheScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleYProperty, null);
            _breatheScale.ScaleX = 1.0;
            _breatheScale.ScaleY = 1.0;
        }
    }

    // MARK: - Subtree Builders

    private (WpfControls.Grid, WpfShapes.Ellipse, WpfControls.Grid, WpfShapes.Ellipse,
        WpfMedia.RotateTransform, WpfMedia.ScaleTransform, WpfShapes.Path, WpfShapes.Path) BuildOrb()
    {
        var host = new WpfControls.Grid
        {
            Width = 52,
            Height = 46,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            Margin = new Wpf.Thickness(0, 0, 0, 3),
            IsHitTestVisible = false
        };

        var glow = new WpfShapes.Ellipse
        {
            Width = 48,
            Height = 48,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Effect = WpfHelpers.Freeze(new WpfEffects.BlurEffect { Radius = 12, RenderingBias = WpfEffects.RenderingBias.Performance })
        };
        host.Children.Add(glow);

        var orbitRotate = new WpfMedia.RotateTransform(0);
        var breatheScale = new WpfMedia.ScaleTransform(1.0, 1.0);
        var txGroup = new WpfMedia.TransformGroup();
        txGroup.Children.Add(orbitRotate);
        txGroup.Children.Add(breatheScale);

        var lobesHost = new WpfControls.Grid
        {
            Width = 48,
            Height = 48,
            RenderTransformOrigin = new Wpf.Point(0.5, 0.5),
            RenderTransform = txGroup,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        for (int i = 0; i < 5; i++)
        {
            double rad = i * (360.0 / 5.0) * Math.PI / 180.0;
            var lobe = new WpfShapes.Ellipse
            {
                Width = 24,
                Height = 24,
                HorizontalAlignment = Wpf.HorizontalAlignment.Center,
                VerticalAlignment = Wpf.VerticalAlignment.Center,
                RenderTransform = new WpfMedia.TranslateTransform(Math.Cos(rad) * 6.5, Math.Sin(rad) * 6.5)
            };
            _orbLobes[i] = lobe;
            lobesHost.Children.Add(lobe);
        }

        var core = new WpfShapes.Ellipse
        {
            Width = 30,
            Height = 30,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        lobesHost.Children.Add(core);
        host.Children.Add(lobesHost);

        // Waveform emblem (5 vertical rounded bars centered in 14×14)
        var waveGeom = new WpfMedia.GeometryGroup();
        double[] barXs = [1.5, 4.25, 7.0, 9.75, 12.5];
        double[] barHs = [4.5, 9.0, 12.0, 8.0, 4.0];
        for (int i = 0; i < barXs.Length; i++)
        {
            double y = (14.0 - barHs[i]) * 0.5;
            waveGeom.Children.Add(new WpfMedia.RectangleGeometry(new Wpf.Rect(barXs[i] - 0.85, y, 1.7, barHs[i]), 0.85, 0.85));
        }
        WpfHelpers.Freeze(waveGeom);

        var waveform = new WpfShapes.Path
        {
            Data = waveGeom,
            Width = 14,
            Height = 14,
            Fill = WpfHelpers.HexBrush("#FF14243D"),
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Effect = WpfHelpers.MakeShadow(blurRadius: 3, shadowDepth: 0.5, opacity: 0.45, color: WpfMedia.Colors.White)
        };

        // Sleek tilted pointer emblem matching OrbPointerEmblem
        var ptrFig = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(2.5, 1.8), IsClosed = true };
        ptrFig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(13.4, 6.4), true));
        ptrFig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(8.6, 8.5), true));
        ptrFig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(6.2, 13.4), true));
        var ptrGeom = new WpfMedia.PathGeometry([ptrFig]);
        WpfHelpers.Freeze(ptrGeom);

        var pointer = new WpfShapes.Path
        {
            Data = ptrGeom,
            Width = 14,
            Height = 14,
            Fill = WpfHelpers.HexBrush("#FF142947"),
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Visibility = Wpf.Visibility.Collapsed,
            Effect = WpfHelpers.MakeShadow(blurRadius: 3, shadowDepth: 0.5, opacity: 0.45, color: WpfMedia.Colors.White)
        };

        host.Children.Add(waveform);
        host.Children.Add(pointer);
        return (host, glow, lobesHost, core, orbitRotate, breatheScale, waveform, pointer);
    }

    private (WpfControls.Border, WpfShapes.Ellipse, WpfControls.TextBlock, WpfControls.Button, WpfControls.Button, WpfControls.Button) BuildStatusPill()
    {
        var row = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Horizontal,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        var recDot = new WpfShapes.Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = WpfHelpers.RgbF(1.0, 0.30, 0.30) is var rc ? WpfHelpers.BrushOf(rc) : WpfHelpers.AccentRedBrush,
            Margin = new Wpf.Thickness(0, 0, 7, 0),
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Visibility = Wpf.Visibility.Collapsed
        };

        var label = new WpfControls.TextBlock
        {
            Text = "Listening",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 12.5,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = WpfHelpers.WhiteBrush,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            MaxWidth = 220,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(0, 0, 8, 0)
        };

        var resumeBtn = WpfHelpers.MakeModernButton(
            content: "Resume",
            onClick: () => _onResumeFromPause?.Invoke(),
            cornerRadius: 10,
            padding: new Wpf.Thickness(9, 2.5, 9, 2.5),
            background: WpfHelpers.WhiteBrush,
            hoverBackground: WpfHelpers.HexBrush("#E8FFFFFF"),
            pressedBackground: WpfHelpers.HexBrush("#D0FFFFFF"),
            foreground: WpfHelpers.BlackBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            borderThickness: 0,
            fontSize: 11,
            fontWeight: Wpf.FontWeights.SemiBold,
            toolTip: "Resume Benson where it left off",
            focusable: false);
        resumeBtn.Margin = new Wpf.Thickness(0, 0, 6, 0);
        resumeBtn.Visibility = Wpf.Visibility.Collapsed;

        var stopSquare = new WpfControls.Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new Wpf.CornerRadius(2),
            Background = WpfHelpers.HexBrush("#FF14171F"),
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        var stopBtn = WpfHelpers.MakeModernButton(
            content: stopSquare,
            onClick: () =>
            {
                bool rec = _appState.IsScreenRecording || (_appState.ScreenRecordingCountdown ?? 0) > 0;
                if (rec && !_hasRunningTask())
                    _onStopRecording();
                else
                    _onEmergencyStop();
            },
            cornerRadius: 9.5,
            padding: new Wpf.Thickness(0),
            background: WpfHelpers.HexBrush("#F0FFFFFF"),
            hoverBackground: WpfHelpers.WhiteBrush,
            pressedBackground: WpfHelpers.HexBrush("#D8FFFFFF"),
            borderBrush: WpfHelpers.TransparentBrush,
            borderThickness: 0,
            toolTip: "Stop Benson immediately",
            focusable: false);
        stopBtn.Width = 19;
        stopBtn.Height = 19;

        var dismissBtn = WpfHelpers.MakeModernButton(
            content: "\u00D7",
            onClick: () => _appState.DismissErrorPill(),
            cornerRadius: 9.5,
            padding: new Wpf.Thickness(0, 0, 0, 1),
            background: WpfHelpers.HexBrush("#28FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#42FFFFFF"),
            pressedBackground: WpfHelpers.HexBrush("#58FFFFFF"),
            foreground: WpfHelpers.WhiteBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            borderThickness: 0,
            fontSize: 12.5,
            fontWeight: Wpf.FontWeights.Bold,
            toolTip: "Dismiss error",
            focusable: false);
        dismissBtn.Width = 19;
        dismissBtn.Height = 19;
        dismissBtn.Visibility = Wpf.Visibility.Collapsed;

        row.Children.Add(recDot);
        row.Children.Add(label);
        row.Children.Add(resumeBtn);
        row.Children.Add(stopBtn);
        row.Children.Add(dismissBtn);

        var pill = WpfHelpers.MakeRoundedBorder(
            child: row,
            cornerRadius: 16,
            background: WpfHelpers.HexBrush("#E6111318"),
            borderBrush: WpfHelpers.HexBrush("#33FFFFFF"),
            borderThickness: 0.9,
            padding: new Wpf.Thickness(12, 4.5, 5.5, 4.5),
            effect: WpfHelpers.MakeShadow(blurRadius: 14, shadowDepth: 4, opacity: 0.32));
        pill.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        pill.MaxWidth = 340;
        return (pill, recDot, label, resumeBtn, stopBtn, dismissBtn);
    }

    private (WpfControls.Border, WpfControls.Border) BuildOpenMicPill()
    {
        var stack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        };

        var header = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Horizontal,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        };

        var dot = new WpfShapes.Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = WpfHelpers.HexBrush("#9963B3FF"),
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(0, 0, 6, 0)
        };

        var text = new WpfControls.TextBlock
        {
            Text = "Listening for follow-ups",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 11,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.HexBrush("#9EFFFFFF"),
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        header.Children.Add(dot);
        header.Children.Add(text);

        var progressFill = new WpfControls.Border
        {
            Height = 2.5,
            Width = OpenMicBarMaxWidth,
            CornerRadius = new Wpf.CornerRadius(1.25),
            Background = WpfHelpers.HexBrush("#9963B3FF"),
            HorizontalAlignment = Wpf.HorizontalAlignment.Left
        };

        var progressTrack = new WpfControls.Border
        {
            Width = OpenMicBarMaxWidth,
            Height = 2.5,
            CornerRadius = new Wpf.CornerRadius(1.25),
            Background = WpfHelpers.HexBrush("#24FFFFFF"),
            Margin = new Wpf.Thickness(0, 4, 0, 0),
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            Child = progressFill
        };

        stack.Children.Add(header);
        stack.Children.Add(progressTrack);

        var pill = WpfHelpers.MakeRoundedBorder(
            child: stack,
            cornerRadius: 14,
            background: WpfHelpers.HexBrush("#CC111318"),
            borderBrush: WpfHelpers.HexBrush("#22FFFFFF"),
            borderThickness: 0.8,
            padding: new Wpf.Thickness(12, 5.5, 12, 6),
            effect: WpfHelpers.MakeShadow(blurRadius: 10, shadowDepth: 3, opacity: 0.26));
        pill.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        pill.Opacity = 0.82;
        pill.Visibility = Wpf.Visibility.Collapsed;
        return (pill, progressFill);
    }

    private (WpfControls.Border, WpfControls.TextBlock) BuildGuidePill()
    {
        var row = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Horizontal,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        var stepText = new WpfControls.TextBlock
        {
            Text = "Step 1/1",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 12.5,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = WpfHelpers.HexBrush("#FF63B3FF"),
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(0, 0, 8, 0)
        };

        var nextBtn = WpfHelpers.MakeModernButton(
            content: "Next",
            onClick: () => _guide.AdvanceStep(),
            cornerRadius: 11,
            padding: new Wpf.Thickness(10, 3.5, 10, 3.5),
            background: WpfHelpers.WhiteBrush,
            hoverBackground: WpfHelpers.HexBrush("#E8FFFFFF"),
            pressedBackground: WpfHelpers.HexBrush("#D0FFFFFF"),
            foreground: WpfHelpers.BlackBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 11.5,
            focusable: false);
        nextBtn.Margin = new Wpf.Thickness(0, 0, 6, 0);

        var doneBtn = WpfHelpers.MakeModernButton(
            content: "Done",
            onClick: () => _guide.Stop(completed: false),
            cornerRadius: 11,
            padding: new Wpf.Thickness(10, 3.5, 10, 3.5),
            background: WpfHelpers.HexBrush("#24FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#38FFFFFF"),
            foreground: WpfHelpers.HexBrush("#DCFFFFFF"),
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 11.5,
            focusable: false);

        row.Children.Add(stepText);
        row.Children.Add(nextBtn);
        row.Children.Add(doneBtn);

        var pill = WpfHelpers.MakeRoundedBorder(
            child: row,
            cornerRadius: 18,
            background: WpfHelpers.HexBrush("#E614171F"),
            borderBrush: WpfHelpers.HexBrush("#24FFFFFF"),
            borderThickness: 0.9,
            padding: new Wpf.Thickness(12, 6, 12, 6),
            effect: WpfHelpers.MakeShadow(blurRadius: 14, shadowDepth: 5, opacity: 0.30));
        pill.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        pill.Visibility = Wpf.Visibility.Collapsed;
        return (pill, stepText);
    }

    private (WpfControls.Button, WpfControls.TextBlock, WpfControls.TextBlock) BuildUndoChip()
    {
        var row = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Horizontal,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        row.Children.Add(new WpfControls.TextBlock
        {
            Text = "\u21A9 Undo",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 12.5,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = WpfHelpers.WhiteBrush
        });
        var dot = new WpfControls.TextBlock
        {
            Text = "\u00B7",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 12.5,
            Foreground = WpfHelpers.HexBrush("#73FFFFFF"),
            Margin = new Wpf.Thickness(6, 0, 6, 0)
        };
        var summary = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.UiFont,
            FontSize = 11.5,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.HexBrush("#B8FFFFFF"),
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            MaxWidth = 180
        };
        row.Children.Add(dot);
        row.Children.Add(summary);

        var btn = WpfHelpers.MakeModernButton(
            content: row,
            onClick: () => _onUndoLastTask(),
            cornerRadius: 16,
            padding: new Wpf.Thickness(13, 7, 13, 7),
            background: WpfHelpers.BlackBrush,
            hoverBackground: WpfHelpers.HexBrush("#FF1A1D24"),
            pressedBackground: WpfHelpers.HexBrush("#FF262A34"),
            borderBrush: WpfHelpers.HexBrush("#24FFFFFF"),
            borderThickness: 0.8,
            toolTip: "Rewind Benson's last reversible actions",
            focusable: false);
        btn.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        btn.MaxWidth = 290;
        btn.Effect = WpfHelpers.MakeShadow(blurRadius: 12, shadowDepth: 4, opacity: 0.34);
        btn.Visibility = Wpf.Visibility.Collapsed;
        return (btn, dot, summary);
    }

    private (WpfControls.Button, WpfControls.TextBlock, WpfControls.Image) BuildPipCard()
    {
        var inner = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical,
            Width = 192
        };

        var headerGrid = new WpfControls.Grid
        {
            Background = WpfHelpers.BlackBrush
        };
        headerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });

        var dot = new WpfShapes.Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = WpfHelpers.HexBrush("#FF5CE08A"),
            Margin = new Wpf.Thickness(8, 0, 5, 0),
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        var title = new WpfControls.TextBlock
        {
            Text = "Background Tab",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 10.5,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = WpfHelpers.HexBrush("#E0FFFFFF"),
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(0, 4, 4, 4)
        };
        var arrow = new WpfControls.TextBlock
        {
            Text = "\u2197",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 10,
            FontWeight = Wpf.FontWeights.Bold,
            Foreground = WpfHelpers.HexBrush("#99FFFFFF"),
            Margin = new Wpf.Thickness(0, 0, 8, 0),
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        WpfControls.Grid.SetColumn(dot, 0);
        WpfControls.Grid.SetColumn(title, 1);
        WpfControls.Grid.SetColumn(arrow, 2);
        headerGrid.Children.Add(dot);
        headerGrid.Children.Add(title);
        headerGrid.Children.Add(arrow);

        var img = new WpfControls.Image
        {
            Width = 192,
            Height = 100,
            Stretch = WpfMedia.Stretch.UniformToFill
        };
        WpfMedia.RenderOptions.SetBitmapScalingMode(img, WpfMedia.BitmapScalingMode.HighQuality);

        inner.Children.Add(headerGrid);
        inner.Children.Add(img);

        var clipBorder = new WpfControls.Border
        {
            Width = 192,
            CornerRadius = new Wpf.CornerRadius(12),
            Background = WpfHelpers.BlackBrush,
            ClipToBounds = true,
            Child = inner
        };
        clipBorder.Clip = WpfHelpers.Freeze(new WpfMedia.RectangleGeometry(new Wpf.Rect(0, 0, 192, 122), 12, 12));

        var btn = WpfHelpers.MakeModernButton(
            content: clipBorder,
            onClick: () => _onFocusPipTab(_activePipTabId),
            cornerRadius: 12,
            padding: new Wpf.Thickness(0),
            background: WpfHelpers.BlackBrush,
            hoverBackground: WpfHelpers.HexBrush("#FF181A20"),
            borderBrush: WpfHelpers.HexBrush("#29FFFFFF"),
            borderThickness: 0.9,
            toolTip: "Click to focus background browser tab",
            focusable: false);
        btn.HorizontalAlignment = Wpf.HorizontalAlignment.Center;
        btn.Margin = new Wpf.Thickness(0, 5, 0, 0);
        btn.Effect = WpfHelpers.MakeShadow(blurRadius: 14, shadowDepth: 6, opacity: 0.36);
        btn.Visibility = Wpf.Visibility.Collapsed;
        return (btn, title, img);
    }

    private (WpfControls.Border, WpfControls.TextBlock, WpfControls.TextBlock, WpfControls.Border, WpfControls.TextBlock, WpfControls.Button, WpfControls.TextBlock) BuildConfirmCard()
    {
        var stack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical
        };

        // Header row: 28x28 amber shield badge + summary & reason
        var headerGrid = new WpfControls.Grid();
        headerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });

        var shieldGeom = WpfHelpers.Freeze(WpfMedia.Geometry.Parse("M 7,1 L 13,3.2 V 7.4 C 13,11.1 10.4,13.9 7,15 C 3.6,13.9 1,11.1 1,7.4 V 3.2 Z"));
        var shieldIcon = new WpfShapes.Path
        {
            Data = shieldGeom,
            Width = 13,
            Height = 14,
            Stretch = WpfMedia.Stretch.Uniform,
            Fill = WpfHelpers.BrushOf(WpfMedia.Color.FromRgb(255, 199, 92)),
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        var shieldBadge = new WpfControls.Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new Wpf.CornerRadius(14),
            Background = WpfHelpers.BrushOf(WpfMedia.Color.FromRgb(255, 189, 77), 0.16),
            BorderBrush = WpfHelpers.BrushOf(WpfMedia.Color.FromRgb(255, 199, 92), 0.28),
            BorderThickness = new Wpf.Thickness(0.75),
            VerticalAlignment = Wpf.VerticalAlignment.Top,
            Margin = new Wpf.Thickness(0, 1, 10, 0),
            Child = shieldIcon
        };
        WpfControls.Grid.SetColumn(shieldBadge, 0);

        var titleStack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        var summary = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.UiFont,
            FontSize = 13,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = WpfHelpers.WhiteBrush,
            TextWrapping = Wpf.TextWrapping.Wrap,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            MaxHeight = 38
        };

        var reason = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.UiFont,
            FontSize = 11.2,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.HexBrush("#FFD078"),
            TextWrapping = Wpf.TextWrapping.Wrap,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            MaxHeight = 34,
            Margin = new Wpf.Thickness(0, 2.5, 0, 0)
        };
        titleStack.Children.Add(summary);
        titleStack.Children.Add(reason);
        WpfControls.Grid.SetColumn(titleStack, 1);

        headerGrid.Children.Add(shieldBadge);
        headerGrid.Children.Add(titleStack);

        var previewText = new WpfControls.TextBlock
        {
            FontFamily = WpfHelpers.MonoFont,
            FontSize = 10.5,
            Foreground = WpfHelpers.HexBrush("#D6FFFFFF"),
            TextWrapping = Wpf.TextWrapping.Wrap,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            MaxHeight = 52
        };
        var previewBorder = new WpfControls.Border
        {
            CornerRadius = new Wpf.CornerRadius(8),
            Background = WpfHelpers.HexBrush("#0FFFFFFF"),
            BorderBrush = WpfHelpers.HexBrush("#17FFFFFF"),
            BorderThickness = new Wpf.Thickness(0.75),
            Padding = new Wpf.Thickness(9, 6, 9, 6),
            Margin = new Wpf.Thickness(0, 9, 0, 0),
            Child = previewText
        };

        var divider = new WpfControls.Border
        {
            Height = 0.75,
            Background = WpfHelpers.HexBrush("#17FFFFFF"),
            Margin = new Wpf.Thickness(0, 10, 0, 9)
        };

        var btnGrid = new WpfControls.Grid();
        btnGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        btnGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        btnGrid.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });

        var cancelBtn = WpfHelpers.MakeModernButton(
            content: "Cancel",
            onClick: () => _onResolveConfirmation(false, false),
            cornerRadius: 13,
            padding: new Wpf.Thickness(12, 5, 12, 5),
            background: WpfHelpers.HexBrush("#14FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#24FFFFFF"),
            foreground: WpfHelpers.HexBrush("#D9FFFFFF"),
            borderBrush: WpfHelpers.HexBrush("#1AFFFFFF"),
            borderThickness: 0.75,
            fontSize: 11.5,
            focusable: false);
        WpfControls.Grid.SetColumn(cancelBtn, 0);

        var rightBtns = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Horizontal,
            HorizontalAlignment = Wpf.HorizontalAlignment.Right
        };

        var sessionBtn = WpfHelpers.MakeModernButton(
            content: "This session",
            onClick: () =>
            {
                if (CanAcceptConfirmationApproval())
                    _onResolveConfirmation(true, true);
            },
            cornerRadius: 13,
            padding: new Wpf.Thickness(11, 5, 11, 5),
            background: WpfHelpers.HexBrush("#1C63B3FF"),
            hoverBackground: WpfHelpers.HexBrush("#3063B3FF"),
            foreground: WpfHelpers.HexBrush("#FF94D2FF"),
            borderBrush: WpfHelpers.HexBrush("#3363B3FF"),
            borderThickness: 0.75,
            fontSize: 11,
            focusable: false);
        sessionBtn.Margin = new Wpf.Thickness(0, 0, 6, 0);

        var confirmBtn = WpfHelpers.MakeModernButton(
            content: "Confirm",
            onClick: () =>
            {
                if (CanAcceptConfirmationApproval())
                    _onResolveConfirmation(true, false);
            },
            cornerRadius: 13,
            padding: new Wpf.Thickness(14, 5, 14, 5),
            background: WpfHelpers.HexBrush("#F5FFFFFF"),
            hoverBackground: WpfHelpers.WhiteBrush,
            pressedBackground: WpfHelpers.HexBrush("#FFDCE0E6"),
            foreground: WpfHelpers.HexBrush("#FF0F1217"),
            borderBrush: WpfHelpers.TransparentBrush,
            borderThickness: 0,
            fontSize: 11.5,
            focusable: false);
        confirmBtn.FontWeight = Wpf.FontWeights.SemiBold;

        rightBtns.Children.Add(sessionBtn);
        rightBtns.Children.Add(confirmBtn);
        WpfControls.Grid.SetColumn(rightBtns, 2);

        btnGrid.Children.Add(cancelBtn);
        btnGrid.Children.Add(rightBtns);

        var voiceHint = new WpfControls.TextBlock
        {
            Text = "Or say \"confirm\" or \"cancel\"",
            FontFamily = WpfHelpers.UiFont,
            FontSize = 10,
            Foreground = WpfHelpers.HexBrush("#6EFFFFFF"),
            Margin = new Wpf.Thickness(0, 8, 0, 0),
            HorizontalAlignment = Wpf.HorizontalAlignment.Center
        };

        stack.Children.Add(headerGrid);
        stack.Children.Add(previewBorder);
        stack.Children.Add(divider);
        stack.Children.Add(btnGrid);
        stack.Children.Add(voiceHint);

        var cardBg = new WpfMedia.LinearGradientBrush(
            WpfHelpers.Rgba(23, 26, 33, 0.94),
            WpfHelpers.Rgba(13, 15, 20, 0.96),
            new Wpf.Point(0, 0),
            new Wpf.Point(0, 1));
        WpfHelpers.Freeze(cardBg);

        var cardBorder = new WpfMedia.LinearGradientBrush(
            WpfHelpers.Rgba(255, 255, 255, 0.22),
            WpfHelpers.Rgba(255, 255, 255, 0.08),
            new Wpf.Point(0, 0),
            new Wpf.Point(0, 1));
        WpfHelpers.Freeze(cardBorder);

        var card = new WpfControls.Border
        {
            CornerRadius = new Wpf.CornerRadius(20),
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Wpf.Thickness(0.9),
            Padding = new Wpf.Thickness(15, 13, 15, 12),
            Width = 344,
            HorizontalAlignment = Wpf.HorizontalAlignment.Center,
            Visibility = Wpf.Visibility.Collapsed,
            Effect = WpfHelpers.MakeShadow(blurRadius: 20, shadowDepth: 8, opacity: 0.44),
            Child = stack
        };
        return (card, summary, reason, previewBorder, previewText, sessionBtn, voiceHint);
    }

    private bool CanAcceptConfirmationApproval() =>
        _appState.PendingConfirmation is not null &&
        _lastConfirmation is not null &&
        DateTime.UtcNow - _confirmShownAtUtc >= ConfirmationClickCooldown;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _appState.PropertyChanged -= OnAppStatePropertyChanged;
        _guide.StateChanged -= OnGuideStateChanged;
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            void Cleanup()
            {
                _hideDebounceTimer.Stop();
                _openMicTimer.Stop();
                SetOrbAnimating(false);
                try { Close(); } catch { }
            }
            if (Dispatcher.CheckAccess()) Cleanup();
            else Dispatcher.BeginInvoke(Cleanup);
        }
    }
}
