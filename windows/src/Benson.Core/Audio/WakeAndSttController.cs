using System.ComponentModel;
using System.Diagnostics;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;
using Benson.Core.State;

namespace Benson.Core.Audio;

/// <summary>
/// Full wake-word, open-session, VAD-gated Earlybird streaming, endpointing, live-scroll,
/// live-dictation, push-to-talk smart dictation, and hybrid Parakeet/OpenAI/Groq refinement controller.
/// </summary>
public sealed class WakeAndSttController : IDisposable
{
    private const int PreRollSamplesOnset = 9_600;       // 600 ms at 16 kHz
    private const int EarlybirdPreRollSamples = 8_800;   // 550 ms at 16 kHz
    private const int EarlybirdTrailingSamples = 7_200;  // 450 ms at 16 kHz
    private const int MaxGeminiAudioSamples = 160_000;   // 10 s at 16 kHz
    private const int MinSpeechClipSamples = 3_200;      // 200 ms at 16 kHz
    private const double EarlybirdIdleResetSeconds = 1.6;
    private const double OpenSessionIdleSleepSeconds = 60.0;
    private const double ConfirmationArmDelaySeconds = 0.35;
    private const double StopListeningCompletionWindowSeconds = 4.5;
    private const double ScrollFlowWindowSeconds = 10.0;

    private readonly AppState _appState;
    private readonly ISecretStore _secrets;
    private readonly IAudioCaptureService _capture;
    private readonly EarlybirdLocalStt _earlybird;
    private readonly IParakeetStt _parakeet;
    private readonly ISileroVad _silero;
    private readonly IWindowsSpeechEngine _windowsSpeech;
    private readonly ISoundCuePlayer _cues;
    private readonly Func<bool> _hasRunningTask;

    private readonly object _audioLock = new();
    private readonly object _stateLock = new();

    // Audio-thread state (guarded by _audioLock)
    private readonly PowerOfTwoPcmRingBuffer _ring = new(PowerOfTwoPcmRingBuffer.DefaultCapacity);
    private readonly HighPassFilter85Hz _hpf = new();
    private readonly RmsHysteresisVad _vad = new();
    private float[] _hpFloatScratch = new float[4096];
    private short[] _hpInt16Scratch = new short[4096];
    private bool _isMutedForTts;
    private bool _isCommandActiveGate;
    private bool _usingEarlybirdGate;
    private bool _earlybirdGateOpen;
    private int _earlybirdTrailingLeft;
    private long _lastEarlybirdFedCursor;
    private bool _emittedIdleResetForSilence;
    private long _commandStartCursor;
    private long _lastSpeechOnsetCursor;
    private long _muteEndCursor;
    private double _lastMeterUpdateAt = double.NegativeInfinity;
    private double _lastVoiceMeterUpdateAt = double.NegativeInfinity;
    private float _lastEmittedVoiceLevel;
    private double _lastResumeNotifyAt = double.NegativeInfinity;

    // Controller state (guarded by _stateLock)
    private bool _disposed;
    private bool _isRunning;
    private bool _usingEarlybird;
    private int _sessionGeneration;
    private ulong _earlybirdStreamGeneration;
    private EarlybirdUpdate? _latestEarlybirdUpdate;
    private bool _isCommandActive;
    private bool _isCommittingCommand;
    private Guid _activeRefineId = Guid.NewGuid();
    private bool _isSteeringCapture;
    private bool _capturedViaWakeWord;
    private bool _capturedViaManualTrigger;
    private bool _capturedViaPushToTalk;
    private PushToTalkMode _pttModeAtCapture = PushToTalkMode.Command;
    private bool _isTtsBargeInActive;
    private bool _voiceProcessingEnabled;
    private bool _pendingDisableVoiceProcessing;
    private double _lastEmergencyStopAt = double.NegativeInfinity;
    private bool _hasFiredSpeculativeTarget;
    private bool _hasFiredSpeculativeDraft;
    private bool _hasFiredPerceptionWarmup;
    private bool _hasSentEndAudioFlush;
    private string _baselineTextBeforeCapture = string.Empty;
    private string _latestCommandText = string.Empty;
    private string _lastNormalizedCommand = string.Empty;
    private double _lastCommandChangedAt = double.NegativeInfinity;
    private int _lastProcessedTranscriptLength;
    private double _confirmationArmedAt = double.NegativeInfinity;
    private byte[]? _lastCommittedWavData;

    // Live streaming dictation state
    private bool _isLiveDictating;
    private bool _liveDictationDeclined;
    private string[] _liveDictatedWords = [];
    private bool _liveDictationPrefixTyped;

    // Live partial scrolling & 10-second Scroll Flow state
    private int _liveScrolledStepCount;
    private bool _isLiveScrollingPure;
    private ScrollDirection? _lastLiveScrollDirection;
    private double _lastLiveScrollAt = double.NegativeInfinity;

    // Timers / in-flight refinement tasks
    private CancellationTokenSource? _silenceTimerCts;
    private CancellationTokenSource? _cloudRefineCts;
    private CancellationTokenSource? _steeringRefineCts;
    private CancellationTokenSource? _idleSleepTimerCts;
    private CancellationTokenSource? _bareWakeTimerCts;
    private string? _pendingBareWakeKey;
    private double _lastOwnCommandHandedOffAt;
    private bool _hasReportedMicFailure;
    private string? _lastMicFailureDetail;
    private bool _hasActiveCloudRefine;

    // Optional hooks for host TTS coordination, live dictation acceptance, media gating, and STT context
    public Func<bool>? IsTtsSpeaking { get; set; }
    public Action? StopTtsRequested { get; set; }
    public Func<string?, bool>? LiveDictationAcceptCheck { get; set; }
    public Func<RunningAppInfo>? GetFrontmostApp { get; set; }
    public Func<string?>? GetMemorySnippet { get; set; }
    public Func<bool>? IsOpenMicHeldForMedia { get; set; }
    public VoicePowerPolicy? PowerPolicyOverride { get; set; }

    public string? LastMicFailureDetail
    {
        get
        {
            lock (_stateLock) return _lastMicFailureDetail;
        }
    }

    public event Action<string, bool>? CommandCommitted;
    public event Action<string, bool>? SteeringNoteReceived;
    public event Action? EmergencyStopRequested;
    public event Action? SleepRequested;
    public event Action<bool>? ConfirmationResolved;
    public event Action? WakeDetected;
    public event Action<SpeculativeTarget>? SpeculativeTargetDetected;
    public event Action<string>? PerceptionWarmupRequested;
    public event Action<string, bool>? SpeculativeDraftRequested;
    public event Action? SpeculativeDraftCancelled;
    public event Action<LiveScrollCommand>? LiveScrollDetected;
    public event Action<string?>? LiveDictationStarted;
    public event Action<string>? LiveDictationDelta;
    public event Action? LiveDictationFinished;
    public event Action<string>? SmartDictationCommitted;
    public event Action? SessionSlept;
    public event Action? SpeechOnsetPrewarm;
    public event Action<string>? MicFailureReported;
    public event Action? MicFailureCleared;

    public WakeAndSttController(
        AppState appState,
        ISecretStore secrets,
        IAudioCaptureService capture,
        EarlybirdLocalStt earlybird,
        IParakeetStt parakeet,
        ISileroVad silero,
        IWindowsSpeechEngine windowsSpeech,
        ISoundCuePlayer cues,
        Func<bool> hasRunningTask)
    {
        _appState = appState ?? throw new ArgumentNullException(nameof(appState));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _earlybird = earlybird ?? throw new ArgumentNullException(nameof(earlybird));
        _parakeet = parakeet ?? throw new ArgumentNullException(nameof(parakeet));
        _silero = silero ?? throw new ArgumentNullException(nameof(silero));
        _windowsSpeech = windowsSpeech ?? throw new ArgumentNullException(nameof(windowsSpeech));
        _cues = cues ?? throw new ArgumentNullException(nameof(cues));
        _hasRunningTask = hasRunningTask ?? throw new ArgumentNullException(nameof(hasRunningTask));
    }

    private static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private bool IsInScrollFlowLocked(double now) =>
        _lastLiveScrollDirection.HasValue && (now - _lastLiveScrollAt) < ScrollFlowWindowSeconds;

    private void SetCommandActiveLocked(bool active)
    {
        _isCommandActive = active;
        lock (_audioLock)
        {
            _isCommandActiveGate = active;
        }
        _earlybird.SetCommandActive(active);
        SyncEarlybirdGuessGateLocked();
        _earlybird.SetDormantWakeBias(ComputeDormantWakeBiasPhraseLocked());
    }

    private VoicePowerPolicy CurrentPowerPolicy() => PowerPolicyOverride ?? VoicePowerPolicy.Current;

    private string? ComputeDormantWakeBiasPhraseLocked()
    {
        if (!_isRunning || _disposed || _isCommandActive || _isCommittingCommand || _appState.IsSessionAwake)
            return null;
        var word = (_appState.WakeWord ?? string.Empty).Trim();
        if (word.Length == 0) return null;
        var bias = VoiceTurnPolicy.WakeBiasPhrase(word);
        return bias.Length > 0 ? bias : null;
    }

    private void SyncDormantWakeBias()
    {
        string? phrase;
        lock (_stateLock)
        {
            phrase = ComputeDormantWakeBiasPhraseLocked();
        }
        _earlybird.SetDormantWakeBias(phrase);
    }

    private bool WantsLiveVoiceMeter() =>
        _appState.Phase == JarvisPhase.Listening ||
        (_appState.IsSessionAwake && _appState.IsWakeListeningEnabled && !_appState.IsListeningPausedForLock);

    private void ResetVoiceMeter()
    {
        lock (_audioLock)
        {
            _lastVoiceMeterUpdateAt = double.NegativeInfinity;
            _lastEmittedVoiceLevel = 0f;
        }
        _appState.VoiceMeter.Reset();
    }

    private void OnAppStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.IsSessionAwake) or nameof(AppState.WakeWord))
        {
            SyncDormantWakeBias();
        }
        else if (e.PropertyName is nameof(AppState.ReplyText) or nameof(AppState.IsReplyStreaming))
        {
            SyncShortAnswerWindowFromAppState();
        }

        if (e.PropertyName is nameof(AppState.Phase)
            or nameof(AppState.IsSessionAwake)
            or nameof(AppState.IsWakeListeningEnabled)
            or nameof(AppState.IsListeningPausedForLock))
        {
            if (!WantsLiveVoiceMeter())
            {
                ResetVoiceMeter();
            }
        }
    }

    private void SyncShortAnswerWindowFromAppState()
    {
        var reply = _appState.ReplyText;
        if (string.IsNullOrEmpty(reply))
        {
            ShortAnswerWindow.Close();
        }
        else if (!_appState.IsReplyStreaming)
        {
            NotifyReplyShown(reply);
        }
    }

    /// <summary>
    /// Opens <see cref="ShortAnswerWindow"/> when a shown reply invites a short answer
    /// (ignoring URL query strings), or closes it otherwise.
    /// </summary>
    public void NotifyReplyShown(string? replyText, double? durationSeconds = null)
    {
        if (ShortAnswerWindow.ReplyInvitesAnswer(replyText))
        {
            ShortAnswerWindow.Open(durationSeconds ?? 20.0);
        }
        else
        {
            ShortAnswerWindow.Close();
        }
    }

    /// <summary>
    /// Closes <see cref="ShortAnswerWindow"/> when a reply card is dismissed.
    /// </summary>
    public void NotifyReplyDismissed() => ShortAnswerWindow.Close();

    /// <summary>
    /// Updates the preferred input microphone and Bluetooth preference on the underlying capture service.
    /// </summary>
    public void ConfigureInputDevice(string? selectedDeviceId, bool preferBuiltInMicOverBluetooth)
    {
        var normalized = string.IsNullOrWhiteSpace(selectedDeviceId) ? null : selectedDeviceId.Trim();
        _capture.ConfigureInputDevice(normalized, preferBuiltInMicOverBluetooth);
    }

    /// <summary>
    /// Applies the persisted input-device settings from <see cref="AppState.SnapshotSettings"/> and
    /// restarts capture cleanly when listening is active.
    /// </summary>
    public void ApplyInputDevicePreferenceChange()
    {
        var settings = _appState.SnapshotSettings();
        ConfigureInputDevice(settings.SelectedAudioInputDeviceId, settings.PreferBuiltInMicOverBluetooth);
    }

    /// <summary>
    /// Reports a microphone startup or capture failure once per episode so the UI can inform the user
    /// instead of silently staying deaf.
    /// </summary>
    public void ReportMicFailure(string detail)
    {
        var message = string.IsNullOrWhiteSpace(detail)
            ? "The microphone could not start. Another app may be holding it, or no input device is connected."
            : detail.Trim();

        bool shouldNotify;
        lock (_stateLock)
        {
            _lastMicFailureDetail = message;
            shouldNotify = !_hasReportedMicFailure;
            _hasReportedMicFailure = true;
        }

        if (!shouldNotify) return;

        var fullMessage = $"Benson can't hear you. {message}";
        _appState.AppendLog(fullMessage);
        if (_appState.EnableChimes)
        {
            try { _cues.Play(SoundCue.Abort); } catch { }
        }
        MicFailureReported?.Invoke(fullMessage);
    }

    /// <summary>
    /// Clears the active microphone failure state once capture is healthy again.
    /// </summary>
    public void ClearMicFailure()
    {
        bool hadFailure;
        lock (_stateLock)
        {
            hadFailure = _hasReportedMicFailure || _lastMicFailureDetail is not null;
            _hasReportedMicFailure = false;
            _lastMicFailureDetail = null;
        }

        if (hadFailure)
        {
            MicFailureCleared?.Invoke();
        }
    }

    /// <summary>
    /// Tears down and restarts microphone capture (the Retry action after a mic failure).
    /// </summary>
    public void RetryMicrophone()
    {
        lock (_stateLock)
        {
            _hasReportedMicFailure = false;
        }
        Stop();
        if (_appState.IsWakeListeningEnabled)
        {
            Start();
        }
        else
        {
            ClearMicFailure();
        }
    }

    /// <summary>
    /// Ends the open-mic session immediately when awake and idle.
    /// </summary>
    public void EndOpenSessionNow()
    {
        if (!_appState.IsSessionAwake || _hasRunningTask()) return;
        lock (_stateLock)
        {
            CancelAndDispose(ref _idleSleepTimerCts);
        }
        SleepRequested?.Invoke();
    }

    private void SyncEarlybirdGuessGateLocked()
    {
        bool enabled = _isCommandActive && !_isSteeringCapture && !_isLiveDictating && !_hasFiredSpeculativeTarget;
        _earlybird.SetGuessEnabled(enabled);
    }

    private void SetUsingEarlybirdLocked(bool enabled)
    {
        _usingEarlybird = enabled;
        lock (_audioLock)
        {
            _usingEarlybirdGate = enabled;
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
            _emittedIdleResetForSilence = false;
            if (enabled)
            {
                _lastEarlybirdFedCursor = _ring.WriteCursor;
            }
            long committed = _ring.MarkCommandCommitted();
            if (_lastSpeechOnsetCursor < committed)
            {
                _lastSpeechOnsetCursor = committed;
            }
        }
    }

    public void Start()
    {
        bool startEarlybird;
        ulong ebGen = 0;
        lock (_stateLock)
        {
            if (_disposed || _isRunning) return;
            _isRunning = true;
            startEarlybird = _appState.SttMode.UsesEarlybirdTriggerWhenAvailable() &&
                             (_earlybird.IsLoadedInRam || EarlybirdLocalStt.IsAvailableOnDisk());
            SetUsingEarlybirdLocked(startEarlybird);
            if (startEarlybird)
            {
                ebGen = ++_earlybirdStreamGeneration;
            }
        }

        lock (_audioLock)
        {
            _hpf.Reset();
            _vad.ResetAll();
            _lastMeterUpdateAt = double.NegativeInfinity;
            _lastVoiceMeterUpdateAt = double.NegativeInfinity;
            _lastEmittedVoiceLevel = 0f;
            _lastResumeNotifyAt = double.NegativeInfinity;
            _lastEarlybirdFedCursor = _ring.WriteCursor;
            long committed = _ring.MarkCommandCommitted();
            _lastSpeechOnsetCursor = Math.Max(_muteEndCursor, committed);
            _emittedIdleResetForSilence = false;
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
        }

        _silero.SetEnabled(_appState.UseSileroVad);
        if (_appState.UseSileroVad) _silero.WarmLoadIfCached();

        _appState.PropertyChanged -= OnAppStatePropertyChanged;
        _appState.PropertyChanged += OnAppStatePropertyChanged;
        SyncDormantWakeBias();

        _capture.AudioFrameCaptured16k -= OnAudioFrameCaptured16k;
        _capture.AudioFrameCaptured16k += OnAudioFrameCaptured16k;
        _windowsSpeech.TranscriptReceived -= OnWindowsTranscriptReceived;
        _windowsSpeech.TranscriptReceived += OnWindowsTranscriptReceived;

        try
        {
            var settings = _appState.SnapshotSettings();
            _capture.ConfigureInputDevice(settings.SelectedAudioInputDeviceId, settings.PreferBuiltInMicOverBluetooth);

            if (startEarlybird)
            {
                if (_earlybird.StartStream(ebGen, update => OnEarlybirdUpdate(update, ebGen)))
                {
                    var hybridNote = _appState.SttMode.IsCloud()
                        ? $" + {_appState.SttMode.ShortLabel()} cloud refine"
                        : (_parakeet.IsModelDownloaded ? " + Parakeet parallel refine" : string.Empty);
                    _appState.AppendLog($"Speech engine: Earlybird-29M (-90ms stream{hybridNote})");
                }
                else
                {
                    lock (_stateLock) SetUsingEarlybirdLocked(false);
                    _appState.AppendLog("Earlybird unavailable; falling back to Windows Speech");
                    _windowsSpeech.Start();
                }
            }
            else
            {
                _windowsSpeech.Start();
                _appState.AppendLog($"Wake listener active (\"{_appState.WakeWord}\", Windows Speech + local VAD)");
            }

            _capture.Start();
            ClearMicFailure();
        }
        catch (Exception ex)
        {
            ReportMicFailure(
                string.IsNullOrWhiteSpace(ex.Message)
                    ? "The microphone could not start. Another app may be holding it, or no input device is connected."
                    : $"The microphone could not start ({ex.Message}).");
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        bool disableVp;
        bool shouldSetSleeping = false;
        lock (_stateLock)
        {
            _isRunning = false;
            SetUsingEarlybirdLocked(false);
            _latestEarlybirdUpdate = null;
            _sessionGeneration++;
            _earlybirdStreamGeneration++;
            CancelAndDispose(ref _silenceTimerCts);
            CancelAndDispose(ref _cloudRefineCts);
            CancelAndDispose(ref _steeringRefineCts);
            CancelAndDispose(ref _idleSleepTimerCts);
            CancelPendingBareWakeLocked();
            _hasActiveCloudRefine = false;
            _activeRefineId = Guid.NewGuid();
            _isCommittingCommand = false;
            ResetCaptureFieldsLocked();
            _isTtsBargeInActive = false;
            _pendingDisableVoiceProcessing = false;
            disableVp = _voiceProcessingEnabled;
            _voiceProcessingEnabled = false;
            _lastLiveScrollDirection = null;
            _lastLiveScrollAt = double.NegativeInfinity;
            _lastProcessedTranscriptLength = 0;
            _lastCommittedWavData = null;
        }

        lock (_audioLock)
        {
            _vad.ResetAll();
            _hpf.Reset();
            _lastSpeechOnsetCursor = Math.Max(_muteEndCursor, _ring.LastCommittedCursor);
            _isMutedForTts = false;
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
            _emittedIdleResetForSilence = false;
            _lastVoiceMeterUpdateAt = double.NegativeInfinity;
            _lastEmittedVoiceLevel = 0f;
            _lastResumeNotifyAt = double.NegativeInfinity;
        }

        _appState.PropertyChanged -= OnAppStatePropertyChanged;
        _earlybird.SetDormantWakeBias(null);
        _capture.AudioFrameCaptured16k -= OnAudioFrameCaptured16k;
        _windowsSpeech.TranscriptReceived -= OnWindowsTranscriptReceived;

        if (disableVp)
        {
            try { _capture.SetVoiceProcessingEnabled(false); } catch { }
        }

        try { _earlybird.StopAndSuppress(); } catch { }
        try { _windowsSpeech.Stop(); } catch { }
        try { _capture.Stop(); } catch { }

        _appState.PopoverMetrics.UpdateMicLevelIfVisible(0f);
        _appState.VoiceMeter.Reset();
        if (_appState.Phase == JarvisPhase.Listening)
        {
            shouldSetSleeping = true;
        }
        if (shouldSetSleeping)
        {
            _appState.Phase = JarvisPhase.Sleeping;
        }
    }

    public void SyncSttMode()
    {
        bool startEarlybird = false;
        bool stopEarlybird = false;
        ulong ebGen = 0;
        lock (_stateLock)
        {
            if (!_isRunning) return;
            bool wantsEarlybird = _appState.SttMode.UsesEarlybirdTriggerWhenAvailable() &&
                                  (_earlybird.IsLoadedInRam || EarlybirdLocalStt.IsAvailableOnDisk());
            if (wantsEarlybird && !_usingEarlybird)
            {
                SetUsingEarlybirdLocked(true);
                ebGen = ++_earlybirdStreamGeneration;
                startEarlybird = true;
            }
            else if (!wantsEarlybird && _usingEarlybird)
            {
                SetUsingEarlybirdLocked(false);
                _latestEarlybirdUpdate = null;
                _earlybirdStreamGeneration++;
                stopEarlybird = true;
            }
        }

        if (startEarlybird)
        {
            _windowsSpeech.Stop();
            if (!_earlybird.StartStream(ebGen, update => OnEarlybirdUpdate(update, ebGen)))
            {
                lock (_stateLock) SetUsingEarlybirdLocked(false);
                _windowsSpeech.Start();
            }
            else
            {
                SyncDormantWakeBias();
            }
        }
        else if (stopEarlybird)
        {
            _earlybird.StopAndSuppress();
            _ = _earlybird.UnloadFromMemoryAsync();
            _windowsSpeech.Start();
        }
    }

    public void TriggerManualListen()
    {
        _appState.IsSessionAwake = true;
        ResetOpenSessionIdleTimer();

        bool running;
        lock (_stateLock) running = _isRunning;
        if (!running) Start();
        else BeginRecognitionSession();

        MarkFreshManualStart(0.20);
        List<Action> events;
        lock (_stateLock)
        {
            events = ActivateCommandCaptureLocked(
                initialCommand: string.Empty,
                asSteering: false,
                viaWakeWord: false,
                manualTrigger: true,
                baseline: string.Empty);
        }
        DispatchEvents(events);
    }

    public void BeginPushToTalkCapture()
    {
        lock (_stateLock)
        {
            if (_capturedViaPushToTalk) return;
        }

        var mode = _appState.PushToTalkMode;
        if (IsTtsSpeaking?.Invoke() == true)
        {
            StopTtsRequested?.Invoke();
        }

        _appState.IsSessionAwake = true;
        ResetOpenSessionIdleTimer();

        bool running;
        lock (_stateLock) running = _isRunning;
        if (!running) Start();
        else BeginRecognitionSession();

        MarkFreshManualStart(0.20);
        List<Action> events;
        lock (_stateLock)
        {
            _capturedViaPushToTalk = true;
            _pttModeAtCapture = mode;
            events = ActivateCommandCaptureLocked(
                initialCommand: string.Empty,
                asSteering: false,
                viaWakeWord: false,
                manualTrigger: true,
                baseline: string.Empty);
            CancelAndDispose(ref _silenceTimerCts);
        }

        _appState.LiveStatusText = mode == PushToTalkMode.SmartDictation ? "Dictating" : "Listening";
        DispatchEvents(events);
    }

    public void EndPushToTalkCapture()
    {
        lock (_stateLock)
        {
            if (!_capturedViaPushToTalk) return;
            if (!_isCommandActive)
            {
                _capturedViaPushToTalk = false;
                return;
            }
            int graceMs = (_latestCommandText.Length > 0 || _usingEarlybird) ? 140 : 180;
            ResetSilenceCommitTimerLocked(graceMs, allowWhilePtt: true);
        }
    }

    public void SetOutputSpeechMuted(bool muted)
    {
        lock (_audioLock)
        {
            _isMutedForTts = muted;
            _vad.Reset();
            _lastResumeNotifyAt = double.NegativeInfinity;
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
            if (!muted)
            {
                _hpf.Reset();
                long cursor = _ring.MarkCommandCommitted();
                _muteEndCursor = cursor;
                _lastSpeechOnsetCursor = cursor;
                _lastEarlybirdFedCursor = cursor;
                _emittedIdleResetForSilence = false;
            }
            else
            {
                _lastSpeechOnsetCursor = Math.Max(_muteEndCursor, _ring.LastCommittedCursor);
                _lastVoiceMeterUpdateAt = double.NegativeInfinity;
                _lastEmittedVoiceLevel = 0f;
            }
        }

        if (muted)
        {
            _appState.PopoverMetrics.UpdateMicLevelIfVisible(0f);
            _appState.VoiceMeter.Reset();
            return;
        }

        _silero.Reset();
        bool usingEb;
        lock (_stateLock)
        {
            usingEb = _usingEarlybird;
            _latestEarlybirdUpdate = null;
            _lastProcessedTranscriptLength = 0;
        }
        if (usingEb)
        {
            _earlybird.ResetStream();
            ResetEarlybirdGate();
        }
        else
        {
            _windowsSpeech.ResetBuffer();
        }
    }

    public bool SetTtsBargeInActive(bool active)
    {
        if (active)
        {
            bool running;
            bool alreadyEnabled;
            lock (_stateLock)
            {
                running = _isRunning;
                alreadyEnabled = _voiceProcessingEnabled;
                if (!running) return false;
                _pendingDisableVoiceProcessing = false;
            }

            if (!alreadyEnabled)
            {
                bool enabled = false;
                try { enabled = _capture.SetVoiceProcessingEnabled(true); } catch { }
                if (!enabled)
                {
                    _appState.AppendLog("TTS barge-in AEC unavailable; muting mic during speech");
                    return false;
                }
                lock (_stateLock) _voiceProcessingEnabled = true;
            }

            bool usingEb;
            lock (_stateLock)
            {
                _isTtsBargeInActive = true;
                usingEb = _usingEarlybird;
                _latestEarlybirdUpdate = null;
                _lastProcessedTranscriptLength = 0;
            }

            _silero.Reset();
            if (usingEb)
            {
                _earlybird.ResetStream();
                ResetEarlybirdGate();
            }
            else
            {
                _windowsSpeech.ResetBuffer();
            }
            return true;
        }
        else
        {
            bool disableNow = false;
            bool shouldReset = false;
            bool usingEb = false;
            lock (_stateLock)
            {
                _isTtsBargeInActive = false;
                if (_voiceProcessingEnabled)
                {
                    if (_isCommandActive)
                    {
                        _pendingDisableVoiceProcessing = true;
                    }
                    else
                    {
                        _pendingDisableVoiceProcessing = false;
                        _voiceProcessingEnabled = false;
                        disableNow = true;
                    }
                }
                if (!_isCommandActive)
                {
                    shouldReset = true;
                    usingEb = _usingEarlybird;
                    _latestEarlybirdUpdate = null;
                    _lastProcessedTranscriptLength = 0;
                }
            }

            if (disableNow)
            {
                try { _capture.SetVoiceProcessingEnabled(false); } catch { }
            }
            if (shouldReset)
            {
                _silero.Reset();
                if (usingEb)
                {
                    _earlybird.ResetStream();
                    ResetEarlybirdGate();
                }
                else
                {
                    _windowsSpeech.ResetBuffer();
                }
            }
            return false;
        }
    }

    public void ResetForConfirmation()
    {
        bool running;
        lock (_stateLock)
        {
            _confirmationArmedAt = NowSeconds() + ConfirmationArmDelaySeconds;
            running = _isRunning;
        }
        if (running)
        {
            BeginRecognitionSession();
        }
    }

    public void MarkEmergencyStop()
    {
        lock (_stateLock)
        {
            _lastEmergencyStopAt = NowSeconds();
            CancelAndDispose(ref _cloudRefineCts);
            CancelAndDispose(ref _steeringRefineCts);
            _hasActiveCloudRefine = false;
            _activeRefineId = Guid.NewGuid();
            _isCommittingCommand = false;
        }
    }

    public void CancelPendingCaptureForExternalCommand()
    {
        bool resetSession = false;
        lock (_stateLock)
        {
            CancelAndDispose(ref _silenceTimerCts);
            CancelAndDispose(ref _cloudRefineCts);
            CancelPendingBareWakeLocked();
            _hasActiveCloudRefine = false;
            _activeRefineId = Guid.NewGuid();
            _isCommittingCommand = false;
            _lastCommittedWavData = null;
            if (_isCommandActive)
            {
                SetCommandActiveLocked(false);
                _isSteeringCapture = false;
                _latestCommandText = string.Empty;
                _lastNormalizedCommand = string.Empty;
                _hasSentEndAudioFlush = false;
                resetSession = _isRunning;
            }
        }
        MarkCommandCommitted();
        if (resetSession) BeginRecognitionSession();
    }

    public void ResetTranscriptBufferForIdle()
    {
        bool disableVp = false;
        bool shouldReset = false;
        bool usingEb = false;
        lock (_stateLock)
        {
            if (!_isCommandActive)
            {
                if (_pendingDisableVoiceProcessing && _voiceProcessingEnabled)
                {
                    _pendingDisableVoiceProcessing = false;
                    _voiceProcessingEnabled = false;
                    disableVp = true;
                }
                shouldReset = true;
                usingEb = _usingEarlybird;
                _latestEarlybirdUpdate = null;
                _lastProcessedTranscriptLength = 0;
            }
        }

        if (disableVp)
        {
            try { _capture.SetVoiceProcessingEnabled(false); } catch { }
        }
        if (shouldReset)
        {
            _silero.Reset();
            if (usingEb)
            {
                _earlybird.ResetStream();
                ResetEarlybirdGate();
            }
            else if (_isRunning)
            {
                _windowsSpeech.ResetBuffer();
            }
            lock (_audioLock)
            {
                _vad.Reset();
                long committed = _ring.MarkCommandCommitted();
                _lastSpeechOnsetCursor = Math.Max(_muteEndCursor, committed);
                _lastResumeNotifyAt = double.NegativeInfinity;
            }
        }

        if (_appState.IsSessionAwake)
        {
            ResetOpenSessionIdleTimer();
        }
    }

    public void ResetOpenSessionIdleTimer()
    {
        int idleSeconds = CurrentPowerPolicy().OpenSessionIdleSeconds(
            VoiceLexicon.Active.Endpoint.OpenSessionIdleSeconds);
        if (idleSeconds <= 0) idleSeconds = (int)OpenSessionIdleSleepSeconds;

        CancellationToken token;
        lock (_stateLock)
        {
            if (_disposed) return;
            CancelAndDispose(ref _idleSleepTimerCts);
            var cts = new CancellationTokenSource();
            _idleSleepTimerCts = cts;
            token = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(idleSeconds), token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;
                    if (!_appState.IsSessionAwake) return;

                    bool commandActive;
                    lock (_stateLock)
                    {
                        if (_disposed) return;
                        commandActive = _isCommandActive;
                    }

                    if ((_appState.Phase is JarvisPhase.Sleeping or JarvisPhase.Error) &&
                        !commandActive &&
                        !_hasRunningTask() &&
                        _appState.ReplyText is null)
                    {
                        _appState.IsSessionAwake = false;
                        if (_appState.Phase == JarvisPhase.Error)
                        {
                            _appState.Phase = JarvisPhase.Sleeping;
                        }
                        ResetVoiceMeter();
                        ShortAnswerWindow.Close();
                        _appState.AppendLog($"Open session auto-slept after {idleSeconds}s idle");
                        SessionSlept?.Invoke();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    public void ForceSleep()
    {
        bool running;
        lock (_stateLock)
        {
            CancelAndDispose(ref _silenceTimerCts);
            CancelAndDispose(ref _idleSleepTimerCts);
            CancelPendingBareWakeLocked();
            CancelAndDispose(ref _cloudRefineCts);
            CancelAndDispose(ref _steeringRefineCts);
            _hasActiveCloudRefine = false;
            _activeRefineId = Guid.NewGuid();
            _isCommittingCommand = false;
            ResetCaptureFieldsLocked();
            _lastLiveScrollDirection = null;
            _lastLiveScrollAt = double.NegativeInfinity;
            _lastCommittedWavData = null;
            running = _isRunning;
        }

        MarkCommandCommitted();
        _appState.IsSessionAwake = false;
        if (!_hasRunningTask() || _appState.Phase is JarvisPhase.Listening or JarvisPhase.Error)
        {
            _appState.Phase = JarvisPhase.Sleeping;
            if (!_appState.IsScreenRecording && (_appState.ScreenRecordingCountdown ?? 0) == 0)
            {
                _appState.LiveStatusText = string.Empty;
            }
        }
        ResetVoiceMeter();

        if (running) BeginRecognitionSession();
        SessionSlept?.Invoke();
    }

    public byte[]? ConsumeLatestCommandWav()
    {
        lock (_stateLock)
        {
            var data = _lastCommittedWavData;
            _lastCommittedWavData = null;
            return data;
        }
    }

    /// <summary>
    /// Public entry point for deterministic unit testing of transcript routing, endpointing,
    /// confirmation guard, barge-in, sleep, stop, and Earlybird guess speculation.
    /// </summary>
    public void HandleTranscriptForTest(string text, bool isFinal, EarlybirdUpdate? ebUpdate = null)
    {
        string effectiveText = text ?? string.Empty;
        if (ebUpdate is not null)
        {
            lock (_stateLock)
            {
                _latestEarlybirdUpdate = ebUpdate;
            }
            if (effectiveText.Length == 0 && !string.IsNullOrEmpty(ebUpdate.Text))
            {
                effectiveText = ebUpdate.Text;
            }
        }

        if (effectiveText.Length > 0)
        {
            HandleTranscriptInternal(effectiveText, isFinal);
        }

        if (ebUpdate is { Guess.Count: > 0 })
        {
            TryEmitEarlybirdGuessSpeculativeTarget(ebUpdate);
        }

        if (isFinal)
        {
            bool shouldCommit;
            lock (_stateLock)
            {
                shouldCommit = _isCommandActive && _latestCommandText.Length > 0 && !_capturedViaPushToTalk;
            }
            if (shouldCommit)
            {
                CommitCommand();
            }
        }
    }

    private void OnAudioFrameCaptured16k(float[] samples, short[] pcm16k) =>
        HandleAudioFrame16k(samples, pcm16k);

    public void HandleAudioFrame16k(float[] samples, short[] pcm16k)
    {
        samples ??= [];
        pcm16k ??= [];
        if (samples.Length == 0 && pcm16k.Length == 0) return;

        bool muted;
        bool usingEb;
        lock (_audioLock)
        {
            muted = _isMutedForTts;
            usingEb = _usingEarlybirdGate;
        }
        if (muted) return;

        if (!usingEb && pcm16k.Length > 0)
        {
            bool running;
            lock (_stateLock) running = _isRunning;
            if (running)
            {
                _windowsSpeech.FeedAudio16k(pcm16k);
            }
        }

        float? emitLevel = null;
        float? emitVoiceLevel = null;
        int? emitSilenceMs = null;
        bool emitResumed = false;
        short[]? emitEarlybirdChunk = null;
        bool emitEarlybirdIdleReset = false;

        double now = NowSeconds();
        bool useSilero = _appState.UseSileroVad;
        bool wantsVoiceMeter = WantsLiveVoiceMeter();

        lock (_audioLock)
        {
            int count = samples.Length > 0 ? samples.Length : pcm16k.Length;
            if (_hpFloatScratch.Length < count)
            {
                _hpFloatScratch = new float[count];
                _hpInt16Scratch = new short[count];
            }

            var fSpan = _hpFloatScratch.AsSpan(0, count);
            if (samples.Length > 0)
            {
                samples.AsSpan(0, count).CopyTo(fSpan);
            }
            else
            {
                const float inv = 1.0f / 32768.0f;
                for (int i = 0; i < count; i++) fSpan[i] = pcm16k[i] * inv;
            }

            _hpf.ProcessInPlace(fSpan);

            float rms = PcmRingBuffer.ComputeRms(fSpan);

            if (useSilero && _silero.IsReadyForAudioTap)
            {
                _silero.PushAudioFloat16k(fSpan);
            }

            var iSpan = _hpInt16Scratch.AsSpan(0, count);
            for (int i = 0; i < count; i++)
            {
                float scaled = Math.Clamp(MathF.Round(fSpan[i] * 32768.0f, MidpointRounding.AwayFromZero), -32768.0f, 32767.0f);
                iSpan[i] = (short)scaled;
            }
            _ring.Append(iSpan);

            long totalWritten = _ring.WriteCursor;

            if (_appState.PopoverMetrics.IsVisibleForAudioTap && (now - _lastMeterUpdateAt) >= 0.08)
            {
                _lastMeterUpdateAt = now;
                emitLevel = Math.Min(1.0f, rms * 10.0f);
            }

            if (wantsVoiceMeter)
            {
                if ((now - _lastVoiceMeterUpdateAt) >= 0.055)
                {
                    _lastVoiceMeterUpdateAt = now;
                    float raw = Math.Min(1.0f, rms * 10.0f);
                    float clean = raw < VoiceMeterState.NoiseFloor ? 0f : raw;
                    if (clean > 0f || _lastEmittedVoiceLevel > 0f)
                    {
                        _lastEmittedVoiceLevel = clean;
                        emitVoiceLevel = clean;
                    }
                }
            }
            else if (_lastEmittedVoiceLevel > 0f)
            {
                _lastEmittedVoiceLevel = 0f;
                emitVoiceLevel = 0f;
            }

            bool wasSpeechActive = _vad.IsSpeechActive;
            VadSnapshot? sileroSnap = useSilero ? _silero.LatestSnapshot : null;
            var vadRes = _vad.Update(rms, sileroSnap, now);

            if (_vad.IsFrameSpeech)
            {
                if (vadRes.SpeechOnset)
                {
                    long floorCursor = Math.Max(_muteEndCursor, _ring.LastCommittedCursor);
                    _lastSpeechOnsetCursor = Math.Max(floorCursor, totalWritten - PreRollSamplesOnset);
                }
                if (_isCommandActiveGate && wasSpeechActive && _vad.LastSilentGapSeconds >= 0.16 && (now - _lastResumeNotifyAt) >= 0.15)
                {
                    _lastResumeNotifyAt = now;
                    emitResumed = true;
                }
                _emittedIdleResetForSilence = false;

                if (_usingEarlybirdGate)
                {
                    long chunkStart;
                    if (!_earlybirdGateOpen)
                    {
                        _earlybirdGateOpen = true;
                        _earlybirdTrailingLeft = EarlybirdTrailingSamples;
                        chunkStart = Math.Max(_lastEarlybirdFedCursor, totalWritten - count - EarlybirdPreRollSamples);
                    }
                    else
                    {
                        _earlybirdTrailingLeft = EarlybirdTrailingSamples;
                        chunkStart = Math.Max(_lastEarlybirdFedCursor, totalWritten - count);
                    }
                    if (totalWritten > chunkStart)
                    {
                        emitEarlybirdChunk = _ring.ReadRange(chunkStart, totalWritten, _muteEndCursor);
                        _lastEarlybirdFedCursor = totalWritten;
                    }
                }
            }
            else
            {
                if (vadRes.IsActive && _isCommandActiveGate && vadRes.SilenceDurationMs >= 180.0)
                {
                    emitSilenceMs = (int)vadRes.SilenceDurationMs;
                }

                if (_usingEarlybirdGate)
                {
                    if (_isCommandActiveGate)
                    {
                        long chunkStart = Math.Max(_lastEarlybirdFedCursor, totalWritten - count);
                        if (totalWritten > chunkStart)
                        {
                            emitEarlybirdChunk = _ring.ReadRange(chunkStart, totalWritten, _muteEndCursor);
                            _lastEarlybirdFedCursor = totalWritten;
                        }
                        _earlybirdGateOpen = true;
                        _earlybirdTrailingLeft = EarlybirdTrailingSamples;
                    }
                    else if (_earlybirdGateOpen)
                    {
                        if (_earlybirdTrailingLeft > 0)
                        {
                            int take = Math.Min(count, _earlybirdTrailingLeft);
                            long chunkStart = Math.Max(_lastEarlybirdFedCursor, totalWritten - count);
                            long chunkEnd = Math.Min(totalWritten, chunkStart + take);
                            if (chunkEnd > chunkStart)
                            {
                                emitEarlybirdChunk = _ring.ReadRange(chunkStart, chunkEnd, _muteEndCursor);
                                _lastEarlybirdFedCursor = chunkEnd;
                            }
                            _earlybirdTrailingLeft = Math.Max(0, _earlybirdTrailingLeft - take);
                            if (_earlybirdTrailingLeft == 0)
                            {
                                _earlybirdGateOpen = false;
                            }
                        }
                        else
                        {
                            _earlybirdGateOpen = false;
                        }
                    }
                    else if (!_emittedIdleResetForSilence && _vad.HasSpeech && (now - _vad.LastSpeechAtSeconds) >= EarlybirdIdleResetSeconds)
                    {
                        _emittedIdleResetForSilence = true;
                        emitEarlybirdIdleReset = true;
                    }
                }
            }
        }

        if (emitEarlybirdChunk is { Length: > 0 })
        {
            _earlybird.FeedPcm16(emitEarlybirdChunk);
        }
        if (emitEarlybirdIdleReset)
        {
            HandleEarlybirdIdleSilence();
        }
        if (emitLevel is { } lvl)
        {
            _appState.PopoverMetrics.UpdateMicLevelIfVisible(lvl);
        }
        if (emitVoiceLevel is { } vLvl)
        {
            _appState.VoiceMeter.Update(vLvl);
        }
        if (emitResumed)
        {
            HandleSpeechResumed();
        }
        else if (emitSilenceMs is { } ms)
        {
            HandleAcousticSilence(ms);
        }
    }

    private void OnWindowsTranscriptReceived(string text, bool isFinal)
    {
        lock (_stateLock)
        {
            if (!_isRunning || _usingEarlybird) return;
        }

        if (!string.IsNullOrEmpty(text))
        {
            HandleTranscriptInternal(text, isFinal);
        }

        if (isFinal)
        {
            bool shouldCommit;
            lock (_stateLock)
            {
                shouldCommit = _isCommandActive && _latestCommandText.Length > 0 && !_capturedViaPushToTalk;
            }
            if (shouldCommit)
            {
                CommitCommand();
            }
        }
    }

    private void OnEarlybirdUpdate(EarlybirdUpdate update, ulong expectedGen)
    {
        lock (_stateLock)
        {
            if (!_isRunning || !_usingEarlybird || _earlybirdStreamGeneration != expectedGen || _isCommittingCommand)
                return;
            _latestEarlybirdUpdate = update;
        }

        if (!string.IsNullOrEmpty(update.Text))
        {
            HandleTranscriptInternal(update.Text, isFinal: false);
        }

        if (update.Guess.Count > 0)
        {
            TryEmitEarlybirdGuessSpeculativeTarget(update);
        }
    }

    private void TryEmitEarlybirdGuessSpeculativeTarget(EarlybirdUpdate update)
    {
        SpeculativeTarget? emitted = null;
        lock (_stateLock)
        {
            if (!_isCommandActive || _isSteeringCapture || _isLiveDictating || _hasFiredSpeculativeTarget || _latestCommandText.Length == 0 ||
                !VoiceCommandParsers.IsEarlybirdConfidentForSpeculativePreOpen(update))
                return;

            var confident = new List<string>(update.Guess.Count);
            foreach (var g in update.Guess)
            {
                if (g.Confidence < 0.85f) break;
                if (!string.IsNullOrWhiteSpace(g.Text)) confident.Add(g.Text);
            }
            if (confident.Count == 0) return;

            var predicted = _latestCommandText + " " + string.Join(' ', confident);
            var target = VoiceCommandParsers.ExtractSpeculativeTarget(predicted);
            if (target is not null)
            {
                _hasFiredSpeculativeTarget = true;
                SyncEarlybirdGuessGateLocked();
                emitted = target;
            }
        }

        if (emitted is not null)
        {
            SpeculativeTargetDetected?.Invoke(emitted);
        }
    }

    private void HandleSpeechResumed()
    {
        bool cancelDraft = false;
        lock (_stateLock)
        {
            _hasFiredPerceptionWarmup = false;
            if (_hasFiredSpeculativeDraft)
            {
                _hasFiredSpeculativeDraft = false;
                cancelDraft = true;
            }
            if (_isCommandActive && _hasSentEndAudioFlush)
            {
                _hasSentEndAudioFlush = false;
                _lastCommandChangedAt = NowSeconds();
                int waitMs = VoiceEndpointPolicy.FallbackSilenceMs(_latestCommandText);
                ResetSilenceCommitTimerLocked(waitMs);
            }
        }

        if (cancelDraft)
        {
            SpeculativeDraftCancelled?.Invoke();
        }
    }

    private void HandleEarlybirdIdleSilence()
    {
        lock (_stateLock)
        {
            if (!_isRunning || !_usingEarlybird || _isCommandActive || _appState.Phase == JarvisPhase.Confirming)
                return;
        }
        if (!ResetEarlybirdGateIfIdle())
            return;
        lock (_stateLock)
        {
            if (!_isRunning || !_usingEarlybird || _isCommandActive || _appState.Phase == JarvisPhase.Confirming)
                return;
            _latestEarlybirdUpdate = null;
            _lastProcessedTranscriptLength = 0;
        }
        _earlybird.ResetStream();
    }

    private void HandleAcousticSilence(int silenceMs)
    {
        string? warmupPartial = null;
        (string Partial, bool FromOpen)? draftRequest = null;
        bool commitNow = false;
        bool flushWindows = false;

        lock (_stateLock)
        {
            if (!_isCommandActive || _capturedViaPushToTalk || _latestCommandText.Length == 0)
                return;

            double now = NowSeconds();
            int sinceTextMs = (int)((now - _lastCommandChangedAt) * 1000.0);
            var lex = VoiceLexicon.Active;
            var endpointCfg = lex.Endpoint;
            var engineCfg = _usingEarlybird ? endpointCfg.Earlybird : endpointCfg.Apple;
            bool isTrailing = VoiceEndpointPolicy.HasTrailingContinuationWord(_latestCommandText, lex);
            int wordCount = _latestCommandText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

            // 0. Turn-1 perception warmup
            if (!_isSteeringCapture && !_isLiveDictating && !_isLiveScrollingPure && !_hasFiredPerceptionWarmup &&
                !isTrailing && silenceMs >= endpointCfg.PerceptionWarmupMs && sinceTextMs >= 120 && wordCount >= 3 &&
                !WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(_latestCommandText))
            {
                _hasFiredPerceptionWarmup = true;
                warmupPartial = _latestCommandText;
            }

            // 1. Speculative draft (skipped when power-constrained)
            if (ShouldUseSpeculativeDraftForModeLocked() &&
                !CurrentPowerPolicy().IsConstrained &&
                !_isSteeringCapture && !_isLiveDictating && !_isLiveScrollingPure && !_hasFiredSpeculativeDraft &&
                !isTrailing &&
                wordCount >= 4 &&
                silenceMs >= engineCfg.SpeculativeDraftMs && sinceTextMs >= 130 &&
                !WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(_latestCommandText) &&
                !VoiceTurnPolicy.IsDirectSleepCommand(_latestCommandText, _appState.WakeWord, lex) &&
                VoiceCommandParsers.ParseLiveScroll(_latestCommandText)?.IsPureScroll != true &&
                VoiceCommandParsers.ParseLiveDictation(_latestCommandText) is null)
            {
                _hasFiredSpeculativeDraft = true;
                bool fromOpen = !_capturedViaWakeWord && !_capturedViaManualTrigger && _appState.IsSessionAwake;
                draftRequest = (_latestCommandText, fromOpen);
            }

            // 2. Prosodic acoustic VAD endpointing table (from shared VoiceLexicon + VoiceEndpointPolicy)
            int targetSilenceMs = VoiceEndpointPolicy.TargetSilenceMs(
                _latestCommandText,
                new VoiceEndpointPolicy.Context(
                    UsingEarlybird: _usingEarlybird,
                    IsSteering: _isSteeringCapture,
                    IsLiveDictating: _isLiveDictating,
                    IsPureLiveScroll: _isLiveScrollingPure && _liveScrolledStepCount > 0),
                lex);

            int minSinceTextMs = (_isLiveScrollingPure && _liveScrolledStepCount > 0) ? 80 : engineCfg.MinSinceTextMs;
            if (silenceMs >= targetSilenceMs && sinceTextMs >= minSinceTextMs && !_hasSentEndAudioFlush)
            {
                _hasSentEndAudioFlush = true;
                if ((_isLiveScrollingPure && _liveScrolledStepCount > 0) ||
                    _usingEarlybird ||
                    (!_isSteeringCapture && !_isLiveDictating && ResolveRefinementBackend(_latestCommandText) is not null))
                {
                    commitNow = true;
                }
                else
                {
                    flushWindows = true;
                    ResetSilenceCommitTimerLocked(150);
                }
            }
        }

        if (warmupPartial is not null) PerceptionWarmupRequested?.Invoke(warmupPartial);
        if (draftRequest is { } dr) SpeculativeDraftRequested?.Invoke(dr.Partial, dr.FromOpen);
        if (flushWindows) _windowsSpeech.Flush();
        if (commitNow) CommitCommand();
    }

    private void HandleTranscriptInternal(string fullText, bool isFinal)
    {
        var lower = fullText.ToLowerInvariant();
        var previewWords = fullText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var preview = previewWords.Length <= 8
            ? string.Join(' ', previewWords)
            : string.Join(' ', previewWords[^8..]);
        _appState.PopoverMetrics.UpdateHeardPreviewIfVisible(preview);

        var wakeWord = _appState.WakeWord;
        double now = NowSeconds();
        var events = new List<Action>();
        bool shouldResetSession = false;
        bool shouldCommit = false;
        bool shouldResetIdleTimer = false;
        bool playWakeChime = false;
        bool hideReply = false;
        bool setListeningPhase = false;

        lock (_stateLock)
        {
            if (lower.Length < _lastProcessedTranscriptLength)
            {
                _lastProcessedTranscriptLength = 0;
            }
            string tailText = lower.Length > _lastProcessedTranscriptLength
                ? lower[_lastProcessedTranscriptLength..].Trim()
                : string.Empty;

            var lex = VoiceLexicon.Active;

            // 1. Highest priority: verbal confirmation gate (with 350 ms arming delay)
            if (_appState.Phase == JarvisPhase.Confirming)
            {
                if (now < _confirmationArmedAt)
                {
                    _lastProcessedTranscriptLength = lower.Length;
                    return;
                }
                if (VoiceTurnPolicy.MatchesAnyPhrase(tailText, lex.DenyWords))
                {
                    _lastProcessedTranscriptLength = _isRunning ? lower.Length : 0;
                    events.Add(() => ConfirmationResolved?.Invoke(false));
                    shouldResetSession = _isRunning;
                    goto Dispatch;
                }
                if (VoiceTurnPolicy.MatchesAnyPhrase(tailText, lex.ConfirmWords))
                {
                    _lastProcessedTranscriptLength = _isRunning ? lower.Length : 0;
                    events.Add(() => ConfirmationResolved?.Invoke(true));
                    shouldResetSession = _isRunning;
                    goto Dispatch;
                }
                return;
            }

            // 1.2 TTS barge-in (only on explicit "stop" or direct wake word while TTS is speaking)
            if (_isTtsBargeInActive && (IsTtsSpeaking?.Invoke() ?? true) && tailText.Length > 0)
            {
                bool bargeStop = VoiceTurnPolicy.IsExplicitStopIntent(tailText, wakeWord, lex);
                bool bargeWake = VoiceTurnPolicy.ExtractAfterWakeWord(fullText, wakeWord, requireDirectAddress: true, lexicon: lex) is not null;
                if (bargeStop || bargeWake)
                {
                    events.Add(() => StopTtsRequested?.Invoke());
                    if (bargeStop)
                    {
                        _lastProcessedTranscriptLength = lower.Length;
                        if (_appState.Phase is JarvisPhase.Acting or JarvisPhase.Thinking || _hasRunningTask())
                        {
                            _lastEmergencyStopAt = now;
                            events.Add(() => EmergencyStopRequested?.Invoke());
                        }
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }
                }
            }

            // 1.5 Explicit multi-word sleep phrases (checked before stop words so "stop listening" sleeps)
            if (!_isLiveDictating && _appState.IsSessionAwake && tailText.Length > 0)
            {
                var cleanTail = WakeWordMatcher.TrimWhitespaceAndPunctuation(tailText);
                bool completingStopListening = (now - _lastEmergencyStopAt) < StopListeningCompletionWindowSeconds && cleanTail == "listening";
                if (!WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText) &&
                    (VoiceTurnPolicy.MatchesUnambiguousSleepPhrase(tailText, lex) || completingStopListening))
                {
                    _lastProcessedTranscriptLength = _isRunning ? lower.Length : 0;
                    _lastLiveScrollDirection = null;
                    _lastLiveScrollAt = double.NegativeInfinity;
                    events.Add(() => SleepRequested?.Invoke());
                    shouldResetSession = _isRunning;
                    goto Dispatch;
                }
            }

            // 2. Standalone / utterance-final STOP / ABORT while actively working
            if (!_isLiveDictating && (_appState.Phase is JarvisPhase.Acting or JarvisPhase.Thinking))
            {
                if (VoiceTurnPolicy.IsExplicitStopIntent(tailText, wakeWord, lex))
                {
                    _lastProcessedTranscriptLength = _isRunning ? lower.Length : 0;
                    _lastEmergencyStopAt = now;
                    events.Add(() => EmergencyStopRequested?.Invoke());
                    shouldResetSession = _isRunning;
                    goto Dispatch;
                }
            }

            // 3. Already capturing an utterance
            if (_isCommandActive)
            {
                if (!_isSteeringCapture &&
                    !_capturedViaWakeWord &&
                    !_capturedViaManualTrigger &&
                    !WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText))
                {
                    var promotedAfter = VoiceTurnPolicy.ExtractAfterWakeWord(fullText, wakeWord, requireDirectAddress: true, lexicon: lex);
                    bool trailingBareWakeOnCommand = promotedAfter is not null &&
                        promotedAfter.Length == 0 &&
                        _latestCommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 2;
                    if (promotedAfter is not null && !trailingBareWakeOnCommand)
                    {
                        _capturedViaWakeWord = true;
                        hideReply = true;
                        setListeningPhase = true;
                        events.Add(() => WakeDetected?.Invoke());
                        if (promotedAfter.Length == 0)
                        {
                            _latestCommandText = string.Empty;
                            _lastNormalizedCommand = string.Empty;
                            _lastCommandChangedAt = now;
                            playWakeChime = true;
                            ResetSilenceCommitTimerLocked(Math.Max(500, lex.Endpoint.EmptyWakeListenMs));
                            goto Dispatch;
                        }
                    }
                }

                var cmd = VoiceTurnPolicy.ExtractActiveCommand(fullText, wakeWord, _capturedViaWakeWord, _baselineTextBeforeCapture, lex);
                if (cmd.Length > 0)
                {
                    if (!WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText) &&
                        VoiceTurnPolicy.MatchesUnambiguousSleepPhrase(cmd, lex))
                    {
                        events.Add(() => SleepRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }
                    if (_isSteeringCapture && VoiceTurnPolicy.IsExplicitStopIntent(cmd, wakeWord, lex))
                    {
                        _lastEmergencyStopAt = now;
                        events.Add(() => EmergencyStopRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }

                    var normalized = WakeWordMatcher.NormalizeForTimerComparison(cmd);
                    bool contentChanged = !string.Equals(normalized, _lastNormalizedCommand, StringComparison.Ordinal);
                    _latestCommandText = cmd;

                    if (!_isSteeringCapture &&
                        !_capturedViaWakeWord &&
                        !_capturedViaManualTrigger &&
                        _appState.Phase == JarvisPhase.Sleeping &&
                        !_hasRunningTask() &&
                        !VoiceTurnPolicy.IsTrivialOpenSessionNoise(cmd, wakeWord, lexicon: lex) &&
                        OpenMicAddressee.ShouldShowListeningOrb(cmd, lexicon: lex))
                    {
                        setListeningPhase = true;
                    }

                    if (contentChanged)
                    {
                        _lastNormalizedCommand = normalized;
                        _lastCommandChangedAt = now;
                        if (!isFinal)
                        {
                            _hasSentEndAudioFlush = false;
                            if (_hasFiredSpeculativeDraft)
                            {
                                _hasFiredSpeculativeDraft = false;
                                events.Add(() => SpeculativeDraftCancelled?.Invoke());
                            }
                        }
                    }

                    if (!_isSteeringCapture && !_liveDictationDeclined)
                    {
                        ProcessLiveDictationPartialLocked(cmd, isFinal, events);
                    }

                    if (!_isSteeringCapture && !_isLiveDictating)
                    {
                        if (ProcessLiveScrollPartialLocked(cmd, fullText, now, events))
                        {
                            shouldResetIdleTimer = true;
                        }
                    }

                    if (!_isSteeringCapture && !_isLiveDictating && !_isLiveScrollingPure && !_hasFiredSpeculativeTarget &&
                        VoiceCommandParsers.IsEarlybirdConfidentForSpeculativePreOpen(_latestEarlybirdUpdate))
                    {
                        var target = VoiceCommandParsers.ExtractSpeculativeTarget(cmd);
                        if (target is not null)
                        {
                            _hasFiredSpeculativeTarget = true;
                            SyncEarlybirdGuessGateLocked();
                            events.Add(() => SpeculativeTargetDetected?.Invoke(target));
                        }
                    }

                    if (contentChanged && !isFinal && !_capturedViaPushToTalk)
                    {
                        ResetSilenceCommitTimerLocked(VoiceEndpointPolicy.FallbackSilenceMs(cmd, lex));
                    }
                }

                if (isFinal && !_capturedViaPushToTalk && _latestCommandText.Length > 0)
                {
                    shouldCommit = true;
                }
                goto Dispatch;
            }

            // 4. Wake-word detection (while dormant, only direct address wakes Benson; mentions never do)
            DormantWakeDecision wakeDecision;
            if (_appState.IsSessionAwake)
            {
                var afterDirect = VoiceTurnPolicy.ExtractAfterWakeWord(fullText, wakeWord, requireDirectAddress: true, lexicon: lex);
                wakeDecision = afterDirect is not null ? DormantWakeDecision.Direct(afterDirect) : DormantWakeDecision.None;
            }
            else
            {
                wakeDecision = VoiceTurnPolicy.ClassifyDormantWake(fullText, wakeWord, lex);
            }

            if (wakeDecision.IsAmbiguousBare)
            {
                if (!WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText))
                {
                    ScheduleBareWakeIfQuietLocked(fullText, lex);
                }
                return;
            }
            CancelPendingBareWakeLocked();

            if (wakeDecision.IsDirect)
            {
                var afterWake = wakeDecision.Command;
                if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText))
                {
                    if (!_appState.IsSessionAwake)
                    {
                        _lastProcessedTranscriptLength = lower.Length;
                        return;
                    }
                }
                else
                {
                    bool isMidTask = _hasRunningTask();
                    if (VoiceTurnPolicy.IsDirectSleepCommand(afterWake, wakeWord, lex))
                    {
                        events.Add(() => SleepRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }
                    if (isMidTask && VoiceTurnPolicy.IsExplicitStopIntent(afterWake, wakeWord, lex))
                    {
                        _lastEmergencyStopAt = now;
                        events.Add(() => EmergencyStopRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }
                    _appState.IsSessionAwake = true;
                    shouldResetIdleTimer = true;
                    events.Add(() => WakeDetected?.Invoke());
                    events.AddRange(ActivateCommandCaptureLocked(
                        initialCommand: afterWake,
                        asSteering: isMidTask,
                        viaWakeWord: true,
                        manualTrigger: false,
                        baseline: fullText));
                    goto Dispatch;
                }
            }

            // 5. Open-session follow-up or mid-task steering
            var cleanOpenTail = WakeWordMatcher.TrimWhitespaceAndPunctuation(tailText);
            bool allowShortScrollCue = IsInScrollFlowLocked(now) && cleanOpenTail == "up";
            bool allowShortAnswer = ShortAnswerWindow.IsOpenNow && ShortAnswerWindow.IsShortAnswer(cleanOpenTail, lex);
            bool ttsSpeaking = _isTtsBargeInActive && (IsTtsSpeaking?.Invoke() ?? true);
            bool heldForMedia = _appState.SnapshotSettings().RequireWakeWordDuringMedia && (IsOpenMicHeldForMedia?.Invoke() ?? false);
            if (_appState.IsSessionAwake &&
                !_isCommittingCommand &&
                !_hasActiveCloudRefine &&
                _appState.Phase != JarvisPhase.Confirming &&
                !ttsSpeaking &&
                !heldForMedia &&
                tailText.Length > 0)
            {
                if (_appState.Phase == JarvisPhase.Sleeping && !_hasRunningTask())
                {
                    if (tailText.Length >= 3 || allowShortScrollCue || allowShortAnswer)
                    {
                        events.AddRange(ActivateCommandCaptureLocked(
                            initialCommand: fullText,
                            asSteering: false,
                            viaWakeWord: false,
                            manualTrigger: false,
                            baseline: string.Empty));
                    }
                }
                else if (_hasRunningTask() &&
                         cleanOpenTail.Length >= 4 &&
                         !VoiceTurnPolicy.IsTrivialOpenSessionNoise(cleanOpenTail, wakeWord, allowShortAnswers: false, lexicon: lex))
                {
                    events.AddRange(ActivateCommandCaptureLocked(
                        initialCommand: fullText,
                        asSteering: true,
                        viaWakeWord: false,
                        manualTrigger: false,
                        baseline: string.Empty));
                }
            }
        }

    Dispatch:
        if (hideReply) _appState.HideReply();
        if (setListeningPhase) _appState.Phase = JarvisPhase.Listening;
        if (playWakeChime && _appState.EnableChimes) _cues.Play(SoundCue.Wake);
        if (shouldResetIdleTimer && _appState.IsSessionAwake) ResetOpenSessionIdleTimer();
        DispatchEvents(events);
        if (shouldResetSession) BeginRecognitionSession();
        if (shouldCommit) CommitCommand();
    }

    private List<Action> ActivateCommandCaptureLocked(
        string initialCommand,
        bool asSteering,
        bool viaWakeWord,
        bool manualTrigger,
        string baseline)
    {
        var events = new List<Action>();
        SetCommandActiveLocked(true);

        if (viaWakeWord || manualTrigger || asSteering)
        {
            CancelAndDispose(ref _cloudRefineCts);
            _hasActiveCloudRefine = false;
            _activeRefineId = Guid.NewGuid();
            _isCommittingCommand = false;
        }

        _isSteeringCapture = asSteering;
        _capturedViaWakeWord = viaWakeWord;
        _capturedViaManualTrigger = manualTrigger;
        CancelPendingBareWakeLocked();
        _hasFiredSpeculativeTarget = false;
        _hasFiredSpeculativeDraft = false;
        _hasFiredPerceptionWarmup = false;
        _hasSentEndAudioFlush = false;
        _isLiveDictating = false;
        _liveDictationDeclined = false;
        _liveDictatedWords = [];
        _liveDictationPrefixTyped = false;
        _liveScrolledStepCount = 0;
        _isLiveScrollingPure = false;
        _baselineTextBeforeCapture = baseline;
        SyncEarlybirdGuessGateLocked();
        _latestCommandText = (initialCommand ?? string.Empty).Trim();
        _lastNormalizedCommand = WakeWordMatcher.NormalizeForTimerComparison(_latestCommandText);
        _lastCommandChangedAt = NowSeconds();

        int initialWordCount = _latestCommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        double preRoll = initialWordCount == 0
            ? 1.5
            : Math.Min(10.0, Math.Max(2.2, initialWordCount * 0.45 + 1.8));
        MarkCommandStart(preRoll);

        events.Add(() => SpeechOnsetPrewarm?.Invoke());

        if (!asSteering && _latestCommandText.Length > 0)
        {
            ProcessLiveDictationPartialLocked(_latestCommandText, isFinal: false, events);
            if (!_isLiveDictating)
            {
                ProcessLiveScrollPartialLocked(_latestCommandText, baseline.Length == 0 ? _latestCommandText : baseline, _lastCommandChangedAt, events);
            }
            if (!_isLiveDictating && !_isLiveScrollingPure &&
                VoiceCommandParsers.IsEarlybirdConfidentForSpeculativePreOpen(_latestEarlybirdUpdate))
            {
                var target = VoiceCommandParsers.ExtractSpeculativeTarget(_latestCommandText);
                if (target is not null)
                {
                    _hasFiredSpeculativeTarget = true;
                    SyncEarlybirdGuessGateLocked();
                    events.Add(() => SpeculativeTargetDetected?.Invoke(target));
                }
            }
        }

        if (_latestCommandText.Length == 0 && (viaWakeWord || manualTrigger))
        {
            events.Add(() =>
            {
                if (_appState.EnableChimes) _cues.Play(SoundCue.Wake);
            });
        }

        if (!asSteering)
        {
            if (viaWakeWord || manualTrigger)
            {
                bool hide = viaWakeWord;
                events.Add(() =>
                {
                    if (hide) _appState.HideReply();
                    _appState.Phase = JarvisPhase.Listening;
                });
            }
            else if (_latestCommandText.Length > 0 &&
                     _appState.Phase == JarvisPhase.Sleeping &&
                     !_hasRunningTask() &&
                     !VoiceTurnPolicy.IsTrivialOpenSessionNoise(_latestCommandText, _appState.WakeWord) &&
                     OpenMicAddressee.ShouldShowListeningOrb(_latestCommandText))
            {
                events.Add(() => _appState.Phase = JarvisPhase.Listening);
            }
        }

        var lex = VoiceLexicon.Active;
        int waitMs = _latestCommandText.Length == 0
            ? Math.Max(500, lex.Endpoint.EmptyWakeListenMs)
            : VoiceEndpointPolicy.FallbackSilenceMs(_latestCommandText, lex);
        ResetSilenceCommitTimerLocked(waitMs);
        return events;
    }

    private void ScheduleBareWakeIfQuietLocked(string transcript, VoiceLexicon.Resolved lex)
    {
        var key = WakeWordMatcher.NormalizeForTimerComparison(transcript);
        if (string.Equals(_pendingBareWakeKey, key, StringComparison.Ordinal) && _bareWakeTimerCts is not null)
            return;

        CancelPendingBareWakeLocked();
        if (_disposed) return;

        _pendingBareWakeKey = key;
        int delayMs = Math.Max(100, lex.Wake.AmbiguousBareWakeDelayMs);
        int gen = _sessionGeneration;
        var cts = new CancellationTokenSource();
        _bareWakeTimerCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                List<Action>? events = null;
                lock (_stateLock)
                {
                    if (_disposed ||
                        _sessionGeneration != gen ||
                        !string.Equals(_pendingBareWakeKey, key, StringComparison.Ordinal) ||
                        _isCommandActive ||
                        _appState.IsSessionAwake)
                    {
                        return;
                    }
                    CancelPendingBareWakeLocked();
                    _appState.IsSessionAwake = true;
                    events = ActivateCommandCaptureLocked(
                        initialCommand: string.Empty,
                        asSteering: false,
                        viaWakeWord: true,
                        manualTrigger: false,
                        baseline: transcript);
                }

                ResetOpenSessionIdleTimer();
                WakeDetected?.Invoke();
                if (events is not null) DispatchEvents(events);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private void CancelPendingBareWakeLocked()
    {
        CancelAndDispose(ref _bareWakeTimerCts);
        _pendingBareWakeKey = null;
    }

    private bool ProcessLiveScrollPartialLocked(string cmd, string fullText, double now, List<Action> events)
    {
        if (WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText))
        {
            _isLiveScrollingPure = false;
            return false;
        }
        var parsed = VoiceCommandParsers.ParseLiveScrollSteps(cmd, _lastLiveScrollDirection, IsInScrollFlowLocked(now));
        if (parsed is null)
        {
            _isLiveScrollingPure = false;
            return false;
        }

        _isLiveScrollingPure = parsed.IsPureScroll;
        if (parsed.Steps.Count <= _liveScrolledStepCount) return false;

        for (int idx = _liveScrolledStepCount; idx < parsed.Steps.Count; idx++)
        {
            var step = parsed.Steps[idx];
            _lastLiveScrollDirection = step.Direction;
            _lastLiveScrollAt = now;
            events.Add(() => LiveScrollDetected?.Invoke(step));
        }
        _liveScrolledStepCount = parsed.Steps.Count;
        return true;
    }

    private void ProcessLiveDictationPartialLocked(string cmd, bool isFinal, List<Action> events)
    {
        var match = VoiceCommandParsers.ParseLiveDictation(cmd);
        if (match is null) return;
        if (!_capturedViaWakeWord && !_capturedViaManualTrigger && match.TargetBox is null) return;

        var words = match.InitialText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return;

        if (!_isLiveDictating)
        {
            if (words.Length < 2 && !isFinal) return;
            bool accepted = LiveDictationStarted is not null &&
                            (LiveDictationAcceptCheck?.Invoke(match.TargetBox) ?? true);
            if (!accepted)
            {
                _liveDictationDeclined = true;
                return;
            }
            _isLiveDictating = true;
            SyncEarlybirdGuessGateLocked();
            _liveDictatedWords = [];
            _liveDictationPrefixTyped = false;
            var box = match.TargetBox;
            events.Add(() =>
            {
                LiveDictationStarted?.Invoke(box);
                _appState.Phase = JarvisPhase.Acting;
            });
        }

        bool earlybirdFinalConfident = false;
        if (_latestEarlybirdUpdate is { Words.Count: > 0 } ebUpdate)
        {
            var lastW = ebUpdate.Words[^1];
            earlybirdFinalConfident = lastW.Confidence >= 0.96f && lastW.Text.Length >= 3;
        }

        int commitLimit = (isFinal || earlybirdFinalConfident) ? words.Length : Math.Max(0, words.Length - 1);
        var (newWords, nextCommitted) = VoiceCommandParsers.LiveDictationSuffixWords(_liveDictatedWords, words, commitLimit);
        if (newWords.Length == 0) return;

        var chunk = (_liveDictationPrefixTyped ? " " : string.Empty) + string.Join(' ', newWords);
        _liveDictatedWords = nextCommitted;
        _liveDictationPrefixTyped = true;
        events.Add(() => LiveDictationDelta?.Invoke(chunk));
    }

    private void CommitCommand()
    {
        bool steering;
        bool wasLiveDictating;
        bool wasPureLiveScroll;
        bool wasPtt;
        PushToTalkMode? activePttMode;
        bool fromOpenSession;
        string cmd;
        bool wasWakeCaptured;
        string capturedBaseline;
        bool usedEarlybird;
        EarlybirdUpdate? cachedEarlybirdUpdate;
        bool isRunning;
        string[] dictatedSnapshot;
        bool dictatedPrefixSnapshot;

        lock (_stateLock)
        {
            CancelAndDispose(ref _silenceTimerCts);
            SetCommandActiveLocked(false);
            steering = _isSteeringCapture;
            wasLiveDictating = _isLiveDictating;
            wasPureLiveScroll = _isLiveScrollingPure && _liveScrolledStepCount > 0;
            wasPtt = _capturedViaPushToTalk;
            activePttMode = wasPtt ? _pttModeAtCapture : null;
            _capturedViaPushToTalk = false;
            fromOpenSession = !_capturedViaWakeWord && !_capturedViaManualTrigger && !wasPtt && _appState.IsSessionAwake;
            _isSteeringCapture = false;
            cmd = _latestCommandText.Trim();
            _latestCommandText = string.Empty;
            wasWakeCaptured = _capturedViaWakeWord;
            capturedBaseline = _baselineTextBeforeCapture;
            usedEarlybird = _usingEarlybird;
            cachedEarlybirdUpdate = _latestEarlybirdUpdate;
            isRunning = _isRunning;
            dictatedSnapshot = _liveDictatedWords;
            dictatedPrefixSnapshot = _liveDictationPrefixTyped;
            ResetCaptureFieldsLocked();
            if (!isRunning)
            {
                _lastProcessedTranscriptLength = 0;
            }
        }

        bool needsGeminiAudio = fromOpenSession && _appState.HasGeminiDecisionKey;
        bool allowEarlybirdEmptyPtt = usedEarlybird && wasPtt;
        short[] pcmSnapshot = (!wasLiveDictating && (cmd.Length > 0 || allowEarlybirdEmptyPtt) &&
                               (_appState.SttMode != STTProviderMode.WindowsLocal || needsGeminiAudio))
            ? SnapshotCommandAudio()
            : [];
        MarkCommandCommitted();
        byte[]? wavForDecision = null;
        if (needsGeminiAudio && pcmSnapshot.Length >= MinSpeechClipSamples)
        {
            int take = Math.Min(pcmSnapshot.Length, MaxGeminiAudioSamples);
            wavForDecision = CloudSttClient.WrapPcm16kMonoInWav(pcmSnapshot.AsSpan(pcmSnapshot.Length - take, take));
        }

        if (wasPureLiveScroll)
        {
            if (!_hasRunningTask() && _appState.Phase == JarvisPhase.Listening)
                _appState.Phase = JarvisPhase.Sleeping;
            _appState.AppendLog($"Live scrolled ($0): {cmd}");
            if (_appState.IsSessionAwake) ResetOpenSessionIdleTimer();
            if (isRunning) BeginRecognitionSession();
            return;
        }

        if (wasLiveDictating)
        {
            var match = VoiceCommandParsers.ParseLiveDictation(cmd);
            if (match is not null)
            {
                var words = match.InitialText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var (newWords, _) = VoiceCommandParsers.LiveDictationSuffixWords(dictatedSnapshot, words, words.Length);
                if (newWords.Length > 0)
                {
                    var chunk = (dictatedPrefixSnapshot ? " " : string.Empty) + string.Join(' ', newWords);
                    LiveDictationDelta?.Invoke(chunk);
                }
            }
            LiveDictationFinished?.Invoke();
            if (!_hasRunningTask()) _appState.Phase = JarvisPhase.Sleeping;
            _appState.AppendLog($"Live dictated ($0): {cmd}");
            if (_appState.IsSessionAwake) ResetOpenSessionIdleTimer();
            if (isRunning) BeginRecognitionSession();
            return;
        }

        if (cmd.Length == 0 && !allowEarlybirdEmptyPtt)
        {
            if (!steering && _appState.Phase == JarvisPhase.Listening && !_hasRunningTask())
            {
                _appState.Phase = JarvisPhase.Sleeping;
                _appState.LiveStatusText = string.Empty;
            }
            if (isRunning) BeginRecognitionSession();
            return;
        }

        var wakeWord = _appState.WakeWord;
        if (!steering && VoiceTurnPolicy.IsDirectSleepCommand(cmd, wakeWord))
        {
            lock (_stateLock)
            {
                _lastLiveScrollDirection = null;
                _lastLiveScrollAt = double.NegativeInfinity;
            }
            SleepRequested?.Invoke();
            if (isRunning) BeginRecognitionSession();
            return;
        }

        if (_appState.IsSessionAwake)
        {
            ResetOpenSessionIdleTimer();
        }

        if (steering)
        {
            if (usedEarlybird && isRunning) BeginRecognitionSession();
            if (fromOpenSession && VoiceTurnPolicy.IsTrivialOpenSessionNoise(cmd, wakeWord, allowShortAnswers: false))
            {
                if (!usedEarlybird && isRunning) BeginRecognitionSession();
                return;
            }

            bool wantsParakeetRefine = pcmSnapshot.Length >= MinSpeechClipSamples &&
                                       _parakeet.IsModelDownloaded &&
                                       ((usedEarlybird && EarlybirdLocalStt.ShouldRefineWithParakeet(cachedEarlybirdUpdate, cmd, wakeWord, wasWakeCaptured)) ||
                                        _appState.SttMode == STTProviderMode.Parakeet);
            if (wantsParakeetRefine)
            {
                CancellationToken ct;
                lock (_stateLock)
                {
                    if (_disposed) return;
                    CancelAndDispose(ref _steeringRefineCts);
                    var steerCts = new CancellationTokenSource();
                    _steeringRefineCts = steerCts;
                    ct = steerCts.Token;
                }
                _ = Task.Run(async () =>
                {
                    var refined = await TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;
                    var finalNote = refined is { Text.Length: > 0 }
                        ? VoiceCommandParsers.SelectBestRefinedTranscript(cmd, refined.Value.Text)
                        : cmd;
                    if (fromOpenSession && VoiceTurnPolicy.IsTrivialOpenSessionNoise(finalNote, wakeWord, allowShortAnswers: false))
                        return;
                    lock (_stateLock) _lastCommittedWavData = wavForDecision;
                    DeliverSteeringNote(finalNote, fromOpenSession);
                }, ct);
            }
            else
            {
                lock (_stateLock) _lastCommittedWavData = wavForDecision;
                DeliverSteeringNote(cmd, fromOpenSession);
            }

            if (!usedEarlybird && isRunning) BeginRecognitionSession();
            return;
        }

        if (usedEarlybird)
        {
            float cachedMinConf = cachedEarlybirdUpdate is { Words.Count: > 0 }
                ? cachedEarlybirdUpdate.MinCommandWordConfidence(wakeWord, wasWakeCaptured)
                : 0.0f;
            bool isTentativeOpenNoise = fromOpenSession &&
                                        !allowEarlybirdEmptyPtt &&
                                        VoiceTurnPolicy.IsTrivialOpenSessionNoise(cmd, wakeWord);
            if (isTentativeOpenNoise && cachedMinConf >= 0.90f)
            {
                if (isRunning) BeginRecognitionSession();
                ResetPhaseToSleepingIfIdle();
                return;
            }

            Guid refineId;
            CancellationToken ct;
            bool fireWarmup = false;
            lock (_stateLock)
            {
                if (_disposed) return;
                _isCommittingCommand = true;
                _sessionGeneration++;
                if (!isTentativeOpenNoise && !_hasFiredPerceptionWarmup)
                {
                    _hasFiredPerceptionWarmup = true;
                    fireWarmup = true;
                }
                CancelAndDispose(ref _cloudRefineCts);
                refineId = Guid.NewGuid();
                _activeRefineId = refineId;
                var refineCts = new CancellationTokenSource();
                _cloudRefineCts = refineCts;
                ct = refineCts.Token;
                _hasActiveCloudRefine = true;
            }

            _earlybird.SuppressUpdatesForCurrentGeneration();
            if (fireWarmup) PerceptionWarmupRequested?.Invoke(cmd);
            bool promoteOpenThinking = fromOpenSession &&
                !isTentativeOpenNoise &&
                !VoiceTurnPolicy.ShouldDropOpenMicCommand(cmd, filterEnabled: _appState.SnapshotSettings().UseLocalAddresseeFilter);
            if (!fromOpenSession || promoteOpenThinking) _appState.Phase = JarvisPhase.Thinking;

            string? cloudPrompt = _appState.SttMode.IsCloud()
                ? CurrentSttContext(wakeWord).CloudPrompt
                : null;
            var cloudChoice = !isTentativeOpenNoise && pcmSnapshot.Length >= MinSpeechClipSamples
                ? ResolveActiveCloudBackend(cmd, cachedMinConf)
                : null;
            bool cachedWantsParakeet = !isTentativeOpenNoise &&
                                       cloudChoice is null &&
                                       _parakeet.IsModelDownloaded &&
                                       pcmSnapshot.Length >= MinSpeechClipSamples &&
                                       EarlybirdLocalStt.ShouldRefineWithParakeet(cachedEarlybirdUpdate, cmd, wakeWord, wasWakeCaptured);

            _ = Task.Run(async () =>
            {
                CancellationTokenSource? localCts = null;
                try
                {
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    var localCt = localCts.Token;
                    Task<(string Text, int LatencyMs, string Label)?>? speculativeCloud = cloudChoice is { } choice
                        ? TranscribeWithCloudAsync(pcmSnapshot, choice.Mode, choice.ApiKey, wakeWord, wasWakeCaptured, cloudPrompt, localCt)
                        : null;
                    Task<(string Text, int LatencyMs)?>? speculativeParakeet = cachedWantsParakeet
                        ? TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, localCt)
                        : null;
                    EarlybirdUpdate? flushed = null;
                    try
                    {
                        flushed = await _earlybird.FinishCurrentUtteranceAsync(localCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch { }

                    var finalUpdate = flushed ?? cachedEarlybirdUpdate;
                    if (localCt.IsCancellationRequested || !IsActiveRefine(refineId)) return;

                    bool restartEb;
                    lock (_stateLock) restartEb = !_isCommandActive && _usingEarlybird && _isRunning;
                    if (restartEb) BeginRecognitionSession();

                    string resolvedCmd = cmd;
                    if (finalUpdate is { Text.Length: > 0 })
                    {
                        var extracted = VoiceTurnPolicy.ExtractActiveCommand(finalUpdate.Text, wakeWord, wasWakeCaptured, capturedBaseline);
                        if (extracted.Length > 0) resolvedCmd = extracted;
                    }

                    float minConf = finalUpdate is { Words.Count: > 0 }
                        ? finalUpdate.MinCommandWordConfidence(wakeWord, wasWakeCaptured)
                        : 0.0f;
                    int confPct = (int)MathF.Round(minConf * 100.0f);

                    if (fromOpenSession && VoiceTurnPolicy.IsTrivialOpenSessionNoise(resolvedCmd, wakeWord))
                    {
                        ClearCommittingIfCurrent(refineId);
                        ResetPhaseToSleepingIfIdle();
                        return;
                    }

                    if (minConf >= 0.98f && VoiceTurnPolicy.IsDirectSleepCommand(resolvedCmd, wakeWord))
                    {
                        ClearCommittingIfCurrent(refineId);
                        SleepRequested?.Invoke();
                        return;
                    }

                    (string Text, int LatencyMs, string Label)? refinedResult = null;
                    if (speculativeCloud is not null)
                    {
                        refinedResult = await speculativeCloud.ConfigureAwait(false);
                    }
                    else if (pcmSnapshot.Length >= MinSpeechClipSamples &&
                             ResolveActiveCloudBackend(resolvedCmd, minConf) is { } lateCloud)
                    {
                        cloudPrompt ??= CurrentSttContext(wakeWord).CloudPrompt;
                        refinedResult = await TranscribeWithCloudAsync(
                            pcmSnapshot, lateCloud.Mode, lateCloud.ApiKey, wakeWord, wasWakeCaptured, cloudPrompt, localCt).ConfigureAwait(false);
                    }

                    if (refinedResult is null)
                    {
                        // Do not cancel a prestarted speculative Parakeet task after finalizing Earlybird.
                        if (speculativeParakeet is not null)
                        {
                            var pk = await speculativeParakeet.ConfigureAwait(false);
                            if (pk is { } p) refinedResult = (p.Text, p.LatencyMs, "Parakeet");
                        }
                        else if (_parakeet.IsModelDownloaded &&
                                 pcmSnapshot.Length >= MinSpeechClipSamples &&
                                 EarlybirdLocalStt.ShouldRefineWithParakeet(finalUpdate, resolvedCmd, wakeWord, wasWakeCaptured))
                        {
                            var pk = await TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, localCt).ConfigureAwait(false);
                            if (pk is { } p) refinedResult = (p.Text, p.LatencyMs, "Parakeet");
                        }
                    }

                    if (localCt.IsCancellationRequested || !IsActiveRefine(refineId)) return;

                    if (refinedResult is { Text.Length: > 0 } r)
                    {
                        // Prefer the full Parakeet/Cloud transcript (keeping only the >35% clipping guard)
                        // instead of span-splicing over confident-but-wrong Earlybird 4-bit words.
                        var (chosenText, usedRefined) = VoiceCommandParsers.SelectBestRefinedTranscriptDetailed(resolvedCmd, r.Text);
                        _appState.AppendLog(usedRefined
                            ? $"STT (Earlybird {confPct}% -> {r.Label} {r.LatencyMs}ms): {chosenText}"
                            : $"STT (kept Earlybird {confPct}% - {r.Label} clipped '{r.Text}'): {chosenText}");
                        ClearCommittingIfCurrent(refineId);
                        if (VoiceTurnPolicy.IsDirectSleepCommand(chosenText, wakeWord))
                        {
                            SleepRequested?.Invoke();
                            return;
                        }
                        lock (_stateLock) _lastCommittedWavData = wavForDecision;
                        if (chosenText.Length > 0)
                        {
                            DispatchFinalText(chosenText, fromOpenSession, activePttMode);
                        }
                        else if (!_hasRunningTask())
                        {
                            _appState.Phase = JarvisPhase.Sleeping;
                            _appState.LiveStatusText = string.Empty;
                        }
                    }
                    else
                    {
                        ClearCommittingIfCurrent(refineId);
                        if (VoiceTurnPolicy.IsDirectSleepCommand(resolvedCmd, wakeWord))
                        {
                            SleepRequested?.Invoke();
                            return;
                        }
                        if (resolvedCmd.Length == 0)
                        {
                            if (!_hasRunningTask())
                            {
                                _appState.Phase = JarvisPhase.Sleeping;
                                _appState.LiveStatusText = string.Empty;
                            }
                            return;
                        }
                        _appState.AppendLog($"STT (Earlybird {confPct}% \u00B7 0ms): {resolvedCmd}");
                        lock (_stateLock) _lastCommittedWavData = wavForDecision;
                        DispatchFinalText(resolvedCmd, fromOpenSession, activePttMode);
                    }
                }
                finally
                {
                    if (localCts is not null)
                    {
                        try { localCts.Cancel(); } catch { }
                        try { localCts.Dispose(); } catch { }
                    }
                    lock (_stateLock)
                    {
                        if (_activeRefineId == refineId)
                        {
                            _hasActiveCloudRefine = false;
                            _isCommittingCommand = false;
                        }
                    }
                }
            }, ct);
            return;
        }

        if (fromOpenSession && VoiceTurnPolicy.IsTrivialOpenSessionNoise(cmd, wakeWord))
        {
            ResetPhaseToSleepingIfIdle();
            if (isRunning) BeginRecognitionSession();
            return;
        }

        var backend = ResolveRefinementBackend(cmd);
        if (backend is not null && pcmSnapshot.Length >= MinSpeechClipSamples)
        {
            Guid refineId;
            CancellationToken ct;
            bool fireWarmup = false;
            lock (_stateLock)
            {
                if (_disposed) return;
                _isCommittingCommand = true;
                _sessionGeneration++;
                if (!_hasFiredPerceptionWarmup)
                {
                    _hasFiredPerceptionWarmup = true;
                    fireWarmup = true;
                }
                CancelAndDispose(ref _cloudRefineCts);
                refineId = Guid.NewGuid();
                _activeRefineId = refineId;
                var refineCts = new CancellationTokenSource();
                _cloudRefineCts = refineCts;
                ct = refineCts.Token;
                _hasActiveCloudRefine = true;
            }

            if (fireWarmup) PerceptionWarmupRequested?.Invoke(cmd);
            bool promoteOpenThinking = fromOpenSession &&
                !VoiceTurnPolicy.ShouldDropOpenMicCommand(cmd, filterEnabled: _appState.SnapshotSettings().UseLocalAddresseeFilter);
            if (!fromOpenSession || promoteOpenThinking) _appState.Phase = JarvisPhase.Thinking;

            var chosenBackend = backend.Value;
            string? cloudPrompt = !chosenBackend.IsParakeet
                ? CurrentSttContext(wakeWord).CloudPrompt
                : null;
            _ = Task.Run(async () =>
            {
                try
                {
                    (string Text, int LatencyMs)? refined = null;
                    string label = chosenBackend.Mode.ShortLabel();
                    if (chosenBackend.IsParakeet)
                    {
                        refined = await TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, ct).ConfigureAwait(false);
                    }
                    else if (!string.IsNullOrEmpty(chosenBackend.ApiKey))
                    {
                        var cloud = await TranscribeWithCloudAsync(
                            pcmSnapshot, chosenBackend.Mode, chosenBackend.ApiKey, wakeWord, wasWakeCaptured, cloudPrompt, ct).ConfigureAwait(false);
                        if (cloud is { } c) refined = (c.Text, c.LatencyMs);
                    }

                    if (ct.IsCancellationRequested || !IsActiveRefine(refineId)) return;

                    string finalCmd = cmd;
                    if (refined is { Text.Length: > 0 } r)
                    {
                        var (chosenText, usedRefined) = VoiceCommandParsers.SelectBestRefinedTranscriptDetailed(cmd, r.Text);
                        finalCmd = chosenText;
                        _appState.AppendLog(usedRefined
                            ? $"STT ({label} {r.LatencyMs}ms): {finalCmd}"
                            : $"STT (kept local; {label} clipped '{r.Text}'): {finalCmd}");
                    }
                    else
                    {
                        _appState.AppendLog($"STT (local fallback): {finalCmd}");
                    }

                    ClearCommittingIfCurrent(refineId);
                    lock (_stateLock) _lastCommittedWavData = wavForDecision;
                    DispatchFinalText(finalCmd, fromOpenSession, activePttMode);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (_activeRefineId == refineId)
                        {
                            _hasActiveCloudRefine = false;
                            _isCommittingCommand = false;
                        }
                    }
                }
            }, ct);

            if (isRunning) BeginRecognitionSession();
            return;
        }

        _appState.AppendLog($"STT (cmd): {cmd}");
        lock (_stateLock) _lastCommittedWavData = wavForDecision;
        DispatchFinalText(cmd, fromOpenSession, activePttMode);

        if (isRunning) BeginRecognitionSession();
    }

    private void DeliverSteeringNote(string note, bool fromOpenSession)
    {
        double? sinceOwnCommand;
        lock (_stateLock)
        {
            sinceOwnCommand = _lastOwnCommandHandedOffAt > 0.0
                ? NowSeconds() - _lastOwnCommandHandedOffAt
                : null;
        }

        if (fromOpenSession &&
            _appState.SnapshotSettings().UseLocalAddresseeFilter &&
            !OpenMicAddressee.AllowsSteering(note, sinceOwnCommand))
        {
            _appState.AppendLog($"Mid-task: ignored speech not addressed to Benson (say \"{_appState.WakeWord}\" to steer)");
            return;
        }

        lock (_stateLock)
        {
            _lastOwnCommandHandedOffAt = NowSeconds();
        }
        _appState.AppendLog($"STT (steer): {note}");
        SteeringNoteReceived?.Invoke(note, fromOpenSession);
    }

    private void ResetPhaseToSleepingIfIdle()
    {
        if (!_hasRunningTask() && _appState.Phase is JarvisPhase.Listening or JarvisPhase.Thinking)
        {
            _appState.Phase = JarvisPhase.Sleeping;
            _appState.LiveStatusText = string.Empty;
        }
    }

    private void DispatchFinalText(string text, bool openSession, PushToTalkMode? pttMode)
    {
        if (pttMode == PushToTalkMode.SmartDictation)
        {
            var cleaned = VoiceCommandParsers.CleanSmartDictation(text);
            if (!_hasRunningTask())
            {
                _appState.Phase = JarvisPhase.Sleeping;
                _appState.LiveStatusText = string.Empty;
            }
            if (cleaned.Length == 0) return;
            _appState.AppendLog($"STT (Smart Dictation): {cleaned}");
            SmartDictationCommitted?.Invoke(cleaned);
        }
        else
        {
            if (openSession &&
                VoiceTurnPolicy.ShouldDropOpenMicCommand(text, filterEnabled: _appState.SnapshotSettings().UseLocalAddresseeFilter))
            {
                _appState.AppendLog($"Open mic: ignored side conversation (say \"{_appState.WakeWord}\" to address Benson)");
                ResetPhaseToSleepingIfIdle();
                return;
            }

            ShortAnswerWindow.Close();
            lock (_stateLock)
            {
                _lastOwnCommandHandedOffAt = NowSeconds();
            }
            CommandCommitted?.Invoke(text, openSession);
        }
    }

    private readonly record struct RefinementBackend(STTProviderMode Mode, string? ApiKey)
    {
        public bool IsParakeet => Mode == STTProviderMode.Parakeet;
    }

    /// <summary>
    /// Returns the trimmed frontmost application name only when it is not a system security/self process
    /// and (when Privacy Shield is enabled) not in the blocked app list.
    /// </summary>
    public static string? ResolveSafeFrontmostApp(
        string? appName,
        string? processName,
        int pid,
        bool privacyShieldEnabled,
        IReadOnlySet<string> excludedApps)
    {
        var name = (appName ?? string.Empty).Trim();
        var proc = (processName ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        if (PrivacyAppPolicy.IsSystemSecurityOrSelf(proc, pid) ||
            PrivacyAppPolicy.IsSystemSecurityOrSelf(name, pid))
            return null;
        if (privacyShieldEnabled &&
            PrivacyAppPolicy.IsPrivacyBlocked(name, proc, excludedApps))
            return null;
        return name;
    }

    private (string? MemorySnippet, string? FrontmostApp, string CloudPrompt) CurrentSttContext(string wakeWord)
    {
        string? memory = null;
        try { memory = GetMemorySnippet?.Invoke(); } catch { }
        string? app = null;
        try
        {
            if (GetFrontmostApp?.Invoke() is { } front)
            {
                app = ResolveSafeFrontmostApp(
                    front.AppName,
                    front.ProcessName,
                    front.Pid,
                    _appState.EnablePrivacyShield,
                    _appState.ExcludedAppNameSet());
            }
        }
        catch { }
        var prompt = CloudSttClient.BuildContextPrompt(wakeWord, memory, app);
        return (memory, app, prompt);
    }

    private (STTProviderMode Mode, string ApiKey)? ResolveActiveCloudBackend(string localCmd, float minConfidence)
    {
        var mode = _appState.SttMode;
        if (!mode.IsCloud()) return null;
        if (minConfidence >= 0.98f && VoiceTurnPolicy.ShouldSkipCloudRefine(localCmd)) return null;
        var account = mode == STTProviderMode.Groq ? SecretAccount.Groq : SecretAccount.OpenAI;
        var key = _secrets.Load(account);
        return !string.IsNullOrEmpty(key) ? (mode, key) : null;
    }

    private RefinementBackend? ResolveRefinementBackend(string localCmd)
    {
        var mode = _appState.SttMode;
        if (mode is STTProviderMode.WindowsLocal or STTProviderMode.Earlybird) return null;
        if (VoiceTurnPolicy.ShouldSkipCloudRefine(localCmd)) return null;
        if (mode == STTProviderMode.Parakeet)
        {
            return _parakeet.IsModelDownloaded ? new RefinementBackend(STTProviderMode.Parakeet, null) : null;
        }
        if (mode.IsCloud())
        {
            var account = mode == STTProviderMode.Groq ? SecretAccount.Groq : SecretAccount.OpenAI;
            var key = _secrets.Load(account);
            return !string.IsNullOrEmpty(key) ? new RefinementBackend(mode, key) : null;
        }
        return null;
    }

    private bool ShouldUseSpeculativeDraftForModeLocked() => _appState.SttMode switch
    {
        STTProviderMode.WindowsLocal => true,
        STTProviderMode.Earlybird or STTProviderMode.Parakeet => !_appState.IsParakeetInstalled,
        STTProviderMode.OpenAI => !_appState.HasOpenAIKey,
        STTProviderMode.Groq => !_appState.HasGroqKey,
        _ => true
    };

    private static async Task<(string Text, int LatencyMs, string Label)?> TranscribeWithCloudAsync(
        short[] pcm16k,
        STTProviderMode mode,
        string apiKey,
        string wakeWord,
        bool capturedViaWakeWord,
        string? contextPrompt,
        CancellationToken ct)
    {
        var raw = await CloudSttClient.Shared.TranscribeAsync(
            pcm16k,
            mode,
            apiKey,
            wakeWord,
            contextPrompt,
            ct).ConfigureAwait(false);
        if (raw is not { } cloud) return null;
        var cleaned = CleanRefinedTranscript(cloud.Text, wakeWord, capturedViaWakeWord);
        return cleaned.Length > 0 ? (cleaned, cloud.LatencyMs, mode.ShortLabel()) : null;
    }

    private async Task<(string Text, int LatencyMs)?> TranscribeWithParakeetAsync(
        short[] pcm16k,
        string wakeWord,
        bool capturedViaWakeWord,
        CancellationToken ct)
    {
        if (!_parakeet.IsModelDownloaded || pcm16k.Length < MinSpeechClipSamples)
            return null;
        long start = Stopwatch.GetTimestamp();
        try
        {
            var raw = await _parakeet.TranscribePcm16Async(pcm16k, string.Empty, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(raw)) return null;
            var cleaned = CleanRefinedTranscript(raw, wakeWord, capturedViaWakeWord);
            if (cleaned.Length == 0) return null;
            int ms = (int)((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
            return (cleaned, ms);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _appState.AppendLog($"Parakeet transcribe fallback: {ex.Message}");
            return null;
        }
    }

    private static string CleanRefinedTranscript(string rawText, string wakeWord, bool capturedViaWakeWord)
    {
        var output = (rawText ?? string.Empty).Trim();
        if (output.Length == 0) return string.Empty;

        if (capturedViaWakeWord)
        {
            var afterLeading = VoiceTurnPolicy.StripLeadingWakeWord(output, wakeWord);
            if (afterLeading is not null)
            {
                output = afterLeading;
            }
            else if (VoiceTurnPolicy.ExtractAfterWakeWord(output, wakeWord, requireDirectAddress: true) is { } afterWake &&
                     (afterWake.Length > 0 || output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 2))
            {
                output = afterWake;
            }
            else
            {
                bool stripped = false;
                var wakeLow = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
                IReadOnlyList<string> nearMisses = VoiceLexicon.Active.Wake.NearMisses.TryGetValue(wakeLow, out var lexMisses)
                    ? lexMisses
                    : WakeWordMatcher.PhoneticWakeNearMissesFor(wakeWord ?? string.Empty);
                foreach (var nearMiss in nearMisses)
                {
                    if (output.StartsWith(nearMiss, StringComparison.OrdinalIgnoreCase))
                    {
                        bool rightOk = output.Length == nearMiss.Length || !char.IsLetter(output[nearMiss.Length]);
                        if (rightOk)
                        {
                            output = WakeWordMatcher.TrimWhitespaceAndPunctuation(output[nearMiss.Length..]);
                            stripped = true;
                            break;
                        }
                    }
                }
                if (!stripped)
                {
                    output = CloudSttClient.CleanCloudTranscript(output, wakeWord ?? string.Empty);
                }
            }
        }
        else if (!WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(output))
        {
            var afterDirect = VoiceTurnPolicy.ExtractAfterWakeWord(output, wakeWord, requireDirectAddress: true);
            if (!string.IsNullOrEmpty(afterDirect))
            {
                output = afterDirect;
            }
            else
            {
                var afterLead = VoiceTurnPolicy.StripLeadingWakeWord(output, wakeWord);
                if (afterLead is not null) output = afterLead;
            }
        }

        return output.Trim().Trim(',').Trim();
    }

    private void BeginRecognitionSession()
    {
        bool usingEb;
        lock (_stateLock)
        {
            if (!_isRunning) return;
            _sessionGeneration++;
            CancelAndDispose(ref _silenceTimerCts);
            CancelPendingBareWakeLocked();
            usingEb = _usingEarlybird;
            _latestEarlybirdUpdate = null;
            _lastProcessedTranscriptLength = 0;
            ResetCaptureFieldsLocked();
        }

        _silero.Reset();
        lock (_audioLock)
        {
            _vad.Reset();
            _lastSpeechOnsetCursor = Math.Max(_muteEndCursor, _ring.LastCommittedCursor);
            _lastResumeNotifyAt = double.NegativeInfinity;
            if (usingEb)
            {
                _earlybirdGateOpen = false;
                _earlybirdTrailingLeft = 0;
                _lastEarlybirdFedCursor = _ring.WriteCursor;
                _emittedIdleResetForSilence = false;
            }
        }

        if (usingEb)
        {
            _earlybird.ResetStream();
        }
        else
        {
            _windowsSpeech.ResetBuffer();
        }
    }

    private void ResetCaptureFieldsLocked()
    {
        SetCommandActiveLocked(false);
        _isSteeringCapture = false;
        _capturedViaWakeWord = false;
        _capturedViaManualTrigger = false;
        _capturedViaPushToTalk = false;
        CancelPendingBareWakeLocked();
        _hasFiredSpeculativeTarget = false;
        _hasFiredSpeculativeDraft = false;
        _hasFiredPerceptionWarmup = false;
        _hasSentEndAudioFlush = false;
        _isLiveDictating = false;
        _liveDictationDeclined = false;
        _liveDictatedWords = [];
        _liveDictationPrefixTyped = false;
        _liveScrolledStepCount = 0;
        _isLiveScrollingPure = false;
        _baselineTextBeforeCapture = string.Empty;
        _latestCommandText = string.Empty;
        _lastNormalizedCommand = string.Empty;
        _lastCommandChangedAt = double.NegativeInfinity;
        SyncEarlybirdGuessGateLocked();
    }

    private void ResetSilenceCommitTimerLocked(int ms, bool allowWhilePtt = false)
    {
        CancelAndDispose(ref _silenceTimerCts);
        if (_disposed) return;
        int gen = _sessionGeneration;
        var cts = new CancellationTokenSource();
        _silenceTimerCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Math.Max(1, ms), token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                bool shouldCommit;
                lock (_stateLock)
                {
                    shouldCommit = !_disposed && _isCommandActive && _sessionGeneration == gen && (allowWhilePtt || !_capturedViaPushToTalk);
                }
                if (shouldCommit)
                {
                    CommitCommand();
                }
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private void ResetEarlybirdGate()
    {
        lock (_audioLock)
        {
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
            _lastEarlybirdFedCursor = _ring.WriteCursor;
            _emittedIdleResetForSilence = false;
        }
    }

    /// <summary>
    /// Confirms the dormant gate is still closed and the 1.6 s idle-reset latch is armed before
    /// resetting Earlybird's KV cache. Keeps <c>_emittedIdleResetForSilence = true</c> and leaves
    /// <c>_lastEarlybirdFedCursor</c> untouched so idle silence resets once instead of every frame
    /// and never wipes the 550 ms speech-onset pre-roll.
    /// </summary>
    private bool ResetEarlybirdGateIfIdle()
    {
        lock (_audioLock)
        {
            if (_isCommandActiveGate || _earlybirdGateOpen || !_emittedIdleResetForSilence)
                return false;
            _earlybirdTrailingLeft = 0;
            return true;
        }
    }

    private void MarkCommandCommitted()
    {
        lock (_audioLock)
        {
            long committed = _ring.MarkCommandCommitted();
            if (_lastSpeechOnsetCursor < committed)
            {
                _lastSpeechOnsetCursor = committed;
            }
        }
    }

    private void MarkFreshManualStart(double marginSeconds = 0.20)
    {
        lock (_audioLock)
        {
            long committed = _ring.MarkFreshManualStart(marginSeconds, _muteEndCursor);
            _lastSpeechOnsetCursor = committed;
        }
    }

    private void MarkCommandStart(double preRollSeconds)
    {
        lock (_audioLock)
        {
            _commandStartCursor = _ring.ComputeCommandStartCursor(preRollSeconds, _lastSpeechOnsetCursor, _muteEndCursor);
        }
    }

    private short[] SnapshotCommandAudio()
    {
        lock (_audioLock)
        {
            long floorCursor = Math.Max(_muteEndCursor, _ring.LastCommittedCursor);
            return _ring.ReadRange(_commandStartCursor, _ring.WriteCursor, floorCursor);
        }
    }

    private bool IsActiveRefine(Guid refineId)
    {
        lock (_stateLock) return !_disposed && _activeRefineId == refineId;
    }

    private void ClearCommittingIfCurrent(Guid refineId)
    {
        bool cleared = false;
        lock (_stateLock)
        {
            if (_activeRefineId == refineId)
            {
                _isCommittingCommand = false;
                cleared = true;
            }
        }
        if (cleared) SyncDormantWakeBias();
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var current = cts;
        cts = null;
        if (current is null) return;
        try { current.Cancel(); } catch { }
        try { current.Dispose(); } catch { }
    }

    private static void DispatchEvents(List<Action> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            events[i]();
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
