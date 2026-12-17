using System.Diagnostics;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;
using Benson.Core.State;

namespace Benson.Core.Audio;

/// <summary>
/// Full wake-word, open-session, VAD-gated Earlybird streaming, endpointing, live-scroll,
/// live-dictation, push-to-talk smart dictation, and hybrid Parakeet/OpenAI refinement controller.
/// </summary>
public sealed class WakeAndSttController : IDisposable
{
    private const int PreRollSamplesOnset = 9_600;       // 600 ms at 16 kHz
    private const int EarlybirdPreRollSamples = 8_800;   // 550 ms at 16 kHz
    private const int EarlybirdTrailingSamples = 5_600;  // 350 ms at 16 kHz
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
    private bool _hasActiveCloudRefine;

    // Optional hooks for host TTS coordination and live dictation acceptance
    public Func<bool>? IsTtsSpeaking { get; set; }
    public Action? StopTtsRequested { get; set; }
    public Func<string?, bool>? LiveDictationAcceptCheck { get; set; }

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
            if (!enabled)
            {
                _earlybirdGateOpen = false;
                _earlybirdTrailingLeft = 0;
                _emittedIdleResetForSilence = false;
            }
            else
            {
                _earlybirdGateOpen = false;
                _earlybirdTrailingLeft = 0;
                _lastEarlybirdFedCursor = _ring.WriteCursor;
                _emittedIdleResetForSilence = false;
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
            startEarlybird = _appState.SttMode == STTProviderMode.Earlybird &&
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
            _lastResumeNotifyAt = double.NegativeInfinity;
            _lastEarlybirdFedCursor = _ring.WriteCursor;
            _emittedIdleResetForSilence = false;
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
        }

        _silero.SetEnabled(_appState.UseSileroVad);
        if (_appState.UseSileroVad) _silero.WarmLoadIfCached();

        _capture.AudioFrameCaptured16k -= OnAudioFrameCaptured16k;
        _capture.AudioFrameCaptured16k += OnAudioFrameCaptured16k;
        _windowsSpeech.TranscriptReceived -= OnWindowsTranscriptReceived;
        _windowsSpeech.TranscriptReceived += OnWindowsTranscriptReceived;

        if (startEarlybird)
        {
            if (_earlybird.StartStream(ebGen, update => OnEarlybirdUpdate(update, ebGen)))
            {
                var hybridNote = _parakeet.IsModelDownloaded ? " + Parakeet parallel refine (<96% conf)" : string.Empty;
                _appState.AppendLog($"Speech engine: Earlybird-29M (-90ms stream{hybridNote})");
            }
            else
            {
                lock (_stateLock) SetUsingEarlybirdLocked(false);
                _appState.AppendLog("Earlybird unavailable — falling back to Windows Speech");
                _windowsSpeech.Start();
            }
        }
        else
        {
            _windowsSpeech.Start();
            _appState.AppendLog($"Wake listener active (\"{_appState.WakeWord}\", Windows Speech + local VAD)");
        }

        _capture.Start();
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
            _isMutedForTts = false;
            _earlybirdGateOpen = false;
            _earlybirdTrailingLeft = 0;
            _emittedIdleResetForSilence = false;
            _lastResumeNotifyAt = double.NegativeInfinity;
        }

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
            bool wantsEarlybird = _appState.SttMode == STTProviderMode.Earlybird &&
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
        bool commitNow = false;
        lock (_stateLock)
        {
            if (!_capturedViaPushToTalk) return;
            if (!_isCommandActive)
            {
                _capturedViaPushToTalk = false;
                return;
            }
            if (_latestCommandText.Length > 0 || _usingEarlybird)
            {
                commitNow = true;
            }
            else
            {
                ResetSilenceCommitTimerLocked(160, allowWhilePtt: true);
            }
        }

        if (commitNow)
        {
            CommitCommand();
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
                long cursor = _ring.WriteCursor;
                _muteEndCursor = cursor;
                _lastSpeechOnsetCursor = cursor;
                _lastEarlybirdFedCursor = cursor;
                _emittedIdleResetForSilence = false;
            }
        }

        if (muted)
        {
            _appState.PopoverMetrics.UpdateMicLevelIfVisible(0f);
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
                    _appState.AppendLog("TTS barge-in AEC unavailable — muting mic during speech");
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
        CancellationTokenSource cts;
        lock (_stateLock)
        {
            if (_disposed) return;
            CancelAndDispose(ref _idleSleepTimerCts);
            cts = new CancellationTokenSource();
            _idleSleepTimerCts = cts;
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(OpenSessionIdleSleepSeconds), token).ConfigureAwait(false);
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
                        !_hasRunningTask())
                    {
                        _appState.IsSessionAwake = false;
                        if (_appState.Phase == JarvisPhase.Error)
                        {
                            _appState.Phase = JarvisPhase.Sleeping;
                        }
                        _appState.AppendLog("Open session auto-slept after 60s idle");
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

        _appState.IsSessionAwake = false;
        if (!_hasRunningTask() || _appState.Phase is JarvisPhase.Listening or JarvisPhase.Error)
        {
            _appState.Phase = JarvisPhase.Sleeping;
            if (!_appState.IsScreenRecording && (_appState.ScreenRecordingCountdown ?? 0) == 0)
            {
                _appState.LiveStatusText = string.Empty;
            }
        }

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
        int? emitSilenceMs = null;
        bool emitResumed = false;
        short[]? emitEarlybirdChunk = null;
        bool emitEarlybirdIdleReset = false;

        double now = NowSeconds();
        bool useSilero = _appState.UseSileroVad;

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

            bool wasSpeechActive = _vad.IsSpeechActive;
            VadSnapshot? sileroSnap = useSilero ? _silero.LatestSnapshot : null;
            var vadRes = _vad.Update(rms, sileroSnap, now);

            if (_vad.IsFrameSpeech)
            {
                if (vadRes.SpeechOnset)
                {
                    _lastSpeechOnsetCursor = Math.Max(_muteEndCursor, totalWritten - PreRollSamplesOnset);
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
                    if (_earlybirdGateOpen)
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
            if (!_isCommandActive || _isSteeringCapture || _isLiveDictating || _hasFiredSpeculativeTarget || _latestCommandText.Length == 0)
                return;

            var confident = new List<string>(update.Guess.Count);
            foreach (var g in update.Guess)
            {
                if (g.Confidence < 0.70f) break;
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
                int waitMs = VoiceCommandParsers.RecommendedSilenceMs(_latestCommandText);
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
            _latestEarlybirdUpdate = null;
            _lastProcessedTranscriptLength = 0;
        }
        _earlybird.ResetStream();
        ResetEarlybirdGate();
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
            bool isTrailing = VoiceCommandParsers.HasTrailingContinuationWord(_latestCommandText);
            int wordCount = _latestCommandText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

            // 0. 220 ms Turn-1 perception warmup
            if (!_isSteeringCapture && !_isLiveDictating && !_isLiveScrollingPure && !_hasFiredPerceptionWarmup &&
                !isTrailing && silenceMs >= 220 && sinceTextMs >= 120 && wordCount >= 3 &&
                !WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(_latestCommandText))
            {
                _hasFiredPerceptionWarmup = true;
                warmupPartial = _latestCommandText;
            }

            // 1. 240/260 ms speculative draft
            if (ShouldUseSpeculativeDraftForModeLocked() &&
                !_isSteeringCapture && !_isLiveDictating && !_isLiveScrollingPure && !_hasFiredSpeculativeDraft &&
                silenceMs >= (_usingEarlybird ? 240 : 260) && sinceTextMs >= 130 &&
                VoiceCommandParsers.ShouldUseSpeculativeDraft(_latestCommandText))
            {
                _hasFiredSpeculativeDraft = true;
                bool fromOpen = !_capturedViaWakeWord && !_capturedViaManualTrigger && _appState.IsSessionAwake;
                draftRequest = (_latestCommandText, fromOpen);
            }

            // 2. Prosodic acoustic VAD endpointing table
            int targetSilenceMs;
            if (_isLiveScrollingPure && _liveScrolledStepCount > 0)
                targetSilenceMs = 240;
            else if (_isSteeringCapture)
                targetSilenceMs = isTrailing ? 1800 : (wordCount <= 2 ? 620 : 440);
            else if (_isLiveDictating)
                targetSilenceMs = _usingEarlybird ? 600 : 720;
            else if (isTrailing)
                targetSilenceMs = 2200;
            else if (wordCount <= 2)
                targetSilenceMs = _usingEarlybird ? 700 : 820;
            else if (wordCount == 3)
                targetSilenceMs = _usingEarlybird ? 540 : 680;
            else
                targetSilenceMs = _usingEarlybird ? 320 : 380;

            int minSinceTextMs = (_isLiveScrollingPure && _liveScrolledStepCount > 0) ? 80 : (_usingEarlybird ? 120 : 160);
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

            // 1. Highest priority: verbal confirmation gate (with 350 ms arming delay)
            if (_appState.Phase == JarvisPhase.Confirming)
            {
                if (now < _confirmationArmedAt)
                {
                    _lastProcessedTranscriptLength = lower.Length;
                    return;
                }
                if (VoiceCommandParsers.IsDenyWord(tailText))
                {
                    _lastProcessedTranscriptLength = _isRunning ? lower.Length : 0;
                    events.Add(() => ConfirmationResolved?.Invoke(false));
                    shouldResetSession = _isRunning;
                    goto Dispatch;
                }
                if (VoiceCommandParsers.IsConfirmWord(tailText))
                {
                    _lastProcessedTranscriptLength = _isRunning ? lower.Length : 0;
                    events.Add(() => ConfirmationResolved?.Invoke(true));
                    shouldResetSession = _isRunning;
                    goto Dispatch;
                }
                return;
            }

            // 1.2 TTS barge-in (only on explicit "stop" or wake word while TTS is speaking)
            if (_isTtsBargeInActive && (IsTtsSpeaking?.Invoke() ?? true) && tailText.Length > 0)
            {
                bool bargeStop = VoiceCommandParsers.IsExplicitStopIntent(tailText, wakeWord);
                bool bargeWake = WakeWordMatcher.ExtractAfterWakeWord(fullText, wakeWord) is not null;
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
                    (VoiceCommandParsers.MatchesUnambiguousSleepPhrase(tailText) || completingStopListening))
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
                if (VoiceCommandParsers.IsExplicitStopIntent(tailText, wakeWord))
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
                    var promotedAfter = WakeWordMatcher.ExtractAfterWakeWord(fullText, wakeWord, requireDirectAddress: true);
                    if (promotedAfter is not null)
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
                            ResetSilenceCommitTimerLocked(3800);
                            goto Dispatch;
                        }
                    }
                }

                var cmd = WakeWordMatcher.ExtractActiveCommand(fullText, wakeWord, _capturedViaWakeWord, _baselineTextBeforeCapture);
                if (cmd.Length > 0)
                {
                    if (!WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(fullText) &&
                        VoiceCommandParsers.MatchesUnambiguousSleepPhrase(cmd))
                    {
                        events.Add(() => SleepRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }
                    if (_isSteeringCapture && VoiceCommandParsers.IsExplicitStopIntent(cmd, wakeWord))
                    {
                        _lastEmergencyStopAt = now;
                        events.Add(() => EmergencyStopRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }

                    var normalized = WakeWordMatcher.NormalizeForTimerComparison(cmd);
                    bool contentChanged = !string.Equals(normalized, _lastNormalizedCommand, StringComparison.Ordinal);
                    _latestCommandText = cmd;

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

                    if (!_isSteeringCapture && !_isLiveDictating && !_isLiveScrollingPure && !_hasFiredSpeculativeTarget)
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
                        ResetSilenceCommitTimerLocked(VoiceCommandParsers.RecommendedSilenceMs(cmd));
                    }
                }

                if (isFinal && !_capturedViaPushToTalk && _latestCommandText.Length > 0)
                {
                    shouldCommit = true;
                }
                goto Dispatch;
            }

            // 4. Wake-word detection
            var afterWake = WakeWordMatcher.ExtractAfterWakeWord(fullText, wakeWord);
            if (afterWake is not null)
            {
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
                    if (VoiceCommandParsers.IsDirectSleepCommand(afterWake, wakeWord))
                    {
                        events.Add(() => SleepRequested?.Invoke());
                        shouldResetSession = _isRunning;
                        goto Dispatch;
                    }
                    if (isMidTask && VoiceCommandParsers.IsExplicitStopIntent(afterWake, wakeWord))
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
            bool ttsSpeaking = _isTtsBargeInActive && (IsTtsSpeaking?.Invoke() ?? true);
            if (_appState.IsSessionAwake &&
                !_isCommittingCommand &&
                !_hasActiveCloudRefine &&
                _appState.Phase != JarvisPhase.Confirming &&
                !ttsSpeaking &&
                tailText.Length > 0)
            {
                if (_appState.Phase == JarvisPhase.Sleeping && !_hasRunningTask())
                {
                    if (tailText.Length >= 3 || allowShortScrollCue)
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
                         !WakeWordMatcher.IsTrivialOpenSessionNoise(cleanOpenTail, wakeWord))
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
            if (!_isLiveDictating && !_isLiveScrollingPure)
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

        if (!asSteering && (viaWakeWord || manualTrigger))
        {
            bool hide = viaWakeWord;
            events.Add(() =>
            {
                if (hide) _appState.HideReply();
                _appState.Phase = JarvisPhase.Listening;
            });
        }

        int waitMs = _latestCommandText.Length == 0
            ? 3800
            : VoiceCommandParsers.RecommendedSilenceMs(_latestCommandText);
        ResetSilenceCommitTimerLocked(waitMs);
        return events;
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
            earlybirdFinalConfident = lastW.Confidence >= 0.92f && lastW.Text.Length >= 3;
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
        if (!steering && VoiceCommandParsers.IsDirectSleepCommand(cmd, wakeWord))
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
            if (fromOpenSession && WakeWordMatcher.IsTrivialOpenSessionNoise(cmd, wakeWord))
            {
                if (!usedEarlybird && isRunning) BeginRecognitionSession();
                return;
            }

            bool wantsParakeetRefine = pcmSnapshot.Length >= MinSpeechClipSamples &&
                                       _parakeet.IsModelDownloaded &&
                                       ((usedEarlybird && ShouldRefineWithParakeet(cachedEarlybirdUpdate, cmd, wakeWord, wasWakeCaptured)) ||
                                        _appState.SttMode == STTProviderMode.Parakeet);
            if (wantsParakeetRefine)
            {
                CancellationTokenSource steerCts;
                lock (_stateLock)
                {
                    CancelAndDispose(ref _steeringRefineCts);
                    steerCts = new CancellationTokenSource();
                    _steeringRefineCts = steerCts;
                }
                var ct = steerCts.Token;
                _ = Task.Run(async () =>
                {
                    var refined = await TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;
                    var finalNote = refined is { Text.Length: > 0 }
                        ? VoiceCommandParsers.SelectBestRefinedTranscript(cmd, refined.Value.Text)
                        : cmd;
                    if (fromOpenSession && WakeWordMatcher.IsTrivialOpenSessionNoise(finalNote, wakeWord))
                        return;
                    _appState.AppendLog($"STT (steer): {finalNote}");
                    lock (_stateLock) _lastCommittedWavData = wavForDecision;
                    SteeringNoteReceived?.Invoke(finalNote, fromOpenSession);
                }, ct);
            }
            else
            {
                _appState.AppendLog($"STT (steer): {cmd}");
                lock (_stateLock) _lastCommittedWavData = wavForDecision;
                SteeringNoteReceived?.Invoke(cmd, fromOpenSession);
            }

            if (!usedEarlybird && isRunning) BeginRecognitionSession();
            return;
        }

        if (usedEarlybird)
        {
            Guid refineId;
            CancellationTokenSource refineCts;
            bool fireWarmup = false;
            lock (_stateLock)
            {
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
                refineCts = new CancellationTokenSource();
                _cloudRefineCts = refineCts;
                _hasActiveCloudRefine = true;
            }

            _earlybird.SuppressUpdatesForCurrentGeneration();
            if (fireWarmup) PerceptionWarmupRequested?.Invoke(cmd);
            if (!fromOpenSession) _appState.Phase = JarvisPhase.Thinking;

            bool cachedWantsParakeet = _parakeet.IsModelDownloaded &&
                                       pcmSnapshot.Length >= MinSpeechClipSamples &&
                                       ShouldRefineWithParakeet(cachedEarlybirdUpdate, cmd, wakeWord, wasWakeCaptured);
            var ct = refineCts.Token;

            _ = Task.Run(async () =>
            {
                Task<(string Text, int LatencyMs)?>? speculativeParakeet = cachedWantsParakeet
                    ? TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, ct)
                    : null;
                try
                {
                    EarlybirdUpdate? flushed = null;
                    try
                    {
                        flushed = await _earlybird.FinishCurrentUtteranceAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch { }

                    var finalUpdate = flushed ?? cachedEarlybirdUpdate;
                    if (ct.IsCancellationRequested || !IsActiveRefine(refineId)) return;

                    bool restartEb;
                    lock (_stateLock) restartEb = !_isCommandActive && _usingEarlybird && _isRunning;
                    if (restartEb) BeginRecognitionSession();

                    string resolvedCmd = cmd;
                    if (finalUpdate is { Text.Length: > 0 })
                    {
                        var extracted = WakeWordMatcher.ExtractActiveCommand(finalUpdate.Text, wakeWord, wasWakeCaptured, capturedBaseline);
                        if (extracted.Length > 0) resolvedCmd = extracted;
                    }

                    if (VoiceCommandParsers.IsDirectSleepCommand(resolvedCmd, wakeWord))
                    {
                        ClearCommittingIfCurrent(refineId);
                        SleepRequested?.Invoke();
                        return;
                    }

                    float minConf = finalUpdate?.MinCommandWordConfidence(wakeWord, wasWakeCaptured) ?? 1.0f;
                    int confPct = (int)MathF.Round(minConf * 100.0f);

                    bool shouldRefine = _parakeet.IsModelDownloaded &&
                                        pcmSnapshot.Length >= MinSpeechClipSamples &&
                                        ShouldRefineWithParakeet(finalUpdate, resolvedCmd, wakeWord, wasWakeCaptured);

                    (string Text, int LatencyMs)? refinedResult = null;
                    if (shouldRefine)
                    {
                        refinedResult = speculativeParakeet is not null
                            ? await speculativeParakeet.ConfigureAwait(false)
                            : await TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, ct).ConfigureAwait(false);
                    }

                    if (ct.IsCancellationRequested || !IsActiveRefine(refineId)) return;

                    if (refinedResult is { Text.Length: > 0 } r)
                    {
                        IReadOnlyList<EarlybirdWord> ebCmdWords = finalUpdate?.CommandWords(wakeWord, wasWakeCaptured) ?? Array.Empty<EarlybirdWord>();
                        var mergedCandidate = ebCmdWords.Count == 0
                            ? r.Text
                            : EarlybirdLocalStt.MergeParakeetSpan(ebCmdWords, r.Text, EarlybirdLocalStt.HighConfidenceThreshold);
                        var (chosenText, usedRefined) = VoiceCommandParsers.SelectBestRefinedTranscriptDetailed(resolvedCmd, mergedCandidate);
                        _appState.AppendLog(usedRefined
                            ? $"STT (Earlybird {confPct}% + Parakeet span {r.LatencyMs}ms): {chosenText}"
                            : $"STT (kept Earlybird {confPct}% — Parakeet clipped '{r.Text}'): {chosenText}");
                        ClearCommittingIfCurrent(refineId);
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
                        if (resolvedCmd.Length == 0)
                        {
                            if (!_hasRunningTask())
                            {
                                _appState.Phase = JarvisPhase.Sleeping;
                                _appState.LiveStatusText = string.Empty;
                            }
                            return;
                        }
                        _appState.AppendLog($"STT (Earlybird {confPct}% · 0ms): {resolvedCmd}");
                        lock (_stateLock) _lastCommittedWavData = wavForDecision;
                        DispatchFinalText(resolvedCmd, fromOpenSession, activePttMode);
                    }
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
            return;
        }

        var backend = ResolveRefinementBackend(cmd);
        if (backend is not null && pcmSnapshot.Length >= MinSpeechClipSamples)
        {
            Guid refineId;
            CancellationTokenSource refineCts;
            bool fireWarmup = false;
            lock (_stateLock)
            {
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
                refineCts = new CancellationTokenSource();
                _cloudRefineCts = refineCts;
                _hasActiveCloudRefine = true;
            }

            if (fireWarmup) PerceptionWarmupRequested?.Invoke(cmd);
            if (!fromOpenSession) _appState.Phase = JarvisPhase.Thinking;

            var ct = refineCts.Token;
            var chosenBackend = backend.Value;
            _ = Task.Run(async () =>
            {
                try
                {
                    (string Text, int LatencyMs)? refined = null;
                    string label = chosenBackend.IsParakeet ? "Parakeet" : "OpenAI";
                    if (chosenBackend.IsParakeet)
                    {
                        refined = await TranscribeWithParakeetAsync(pcmSnapshot, wakeWord, wasWakeCaptured, ct).ConfigureAwait(false);
                    }
                    else if (!string.IsNullOrEmpty(chosenBackend.ApiKey))
                    {
                        var raw = await CloudSttClient.Shared.TranscribeAsync(
                            pcmSnapshot,
                            STTProviderMode.OpenAI,
                            chosenBackend.ApiKey,
                            wakeWord,
                            ct).ConfigureAwait(false);
                        if (raw is { } cloud)
                        {
                            var cleaned = CleanRefinedTranscript(cloud.Text, wakeWord, wasWakeCaptured);
                            if (cleaned.Length > 0) refined = (cleaned, cloud.LatencyMs);
                        }
                    }

                    if (ct.IsCancellationRequested || !IsActiveRefine(refineId)) return;

                    string finalCmd = cmd;
                    if (refined is { Text.Length: > 0 } r)
                    {
                        var (chosenText, usedRefined) = VoiceCommandParsers.SelectBestRefinedTranscriptDetailed(cmd, r.Text);
                        finalCmd = chosenText;
                        _appState.AppendLog(usedRefined
                            ? $"STT ({label} {r.LatencyMs}ms): {finalCmd}"
                            : $"STT (kept local — {label} clipped '{r.Text}'): {finalCmd}");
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
            CommandCommitted?.Invoke(text, openSession);
        }
    }

    private readonly record struct RefinementBackend(bool IsParakeet, string? ApiKey);

    private RefinementBackend? ResolveRefinementBackend(string localCmd)
    {
        var mode = _appState.SttMode;
        if (mode is STTProviderMode.WindowsLocal or STTProviderMode.Earlybird) return null;
        if (VoiceCommandParsers.ShouldSkipCloudRefine(localCmd)) return null;
        if (mode == STTProviderMode.Parakeet)
        {
            return _parakeet.IsModelDownloaded ? new RefinementBackend(true, null) : null;
        }
        if (mode == STTProviderMode.OpenAI)
        {
            var key = _secrets.Load(SecretAccount.OpenAI);
            return !string.IsNullOrEmpty(key) ? new RefinementBackend(false, key) : null;
        }
        return null;
    }

    private bool ShouldUseSpeculativeDraftForModeLocked() => _appState.SttMode switch
    {
        STTProviderMode.WindowsLocal => true,
        STTProviderMode.Earlybird => !_appState.IsParakeetInstalled ||
            (_latestEarlybirdUpdate is { Words.Count: > 0 } u &&
             u.MinCommandWordConfidence(_appState.WakeWord, _capturedViaWakeWord) >= EarlybirdLocalStt.HighConfidenceThreshold),
        STTProviderMode.Parakeet => !_appState.IsParakeetInstalled,
        STTProviderMode.OpenAI => !_appState.HasOpenAIKey,
        _ => true
    };

    private static bool ShouldRefineWithParakeet(
        EarlybirdUpdate? update,
        string commandText,
        string wakeWord,
        bool capturedViaWakeWord)
    {
        if (VoiceCommandParsers.ShouldSkipCloudRefine(commandText)) return false;
        if (update is null || update.Words.Count == 0) return true;
        return update.MinCommandWordConfidence(wakeWord, capturedViaWakeWord) < EarlybirdLocalStt.HighConfidenceThreshold;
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
            var raw = await _parakeet.TranscribePcm16Async(pcm16k, wakeWord, ct).ConfigureAwait(false);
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
            var afterWake = WakeWordMatcher.ExtractAfterWakeWord(output, wakeWord);
            if (afterWake is not null)
            {
                output = afterWake;
            }
            else
            {
                bool stripped = false;
                foreach (var nearMiss in WakeWordMatcher.PhoneticWakeNearMissesFor(wakeWord))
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
                    output = CloudSttClient.CleanCloudTranscript(output, wakeWord);
                }
            }
        }
        else if (!WakeWordMatcher.LooksLikeThirdPersonOrHypothetical(output))
        {
            var afterDirect = WakeWordMatcher.ExtractAfterWakeWord(output, wakeWord, requireDirectAddress: true);
            if (!string.IsNullOrEmpty(afterDirect))
            {
                output = afterDirect;
            }
            else
            {
                var afterLead = WakeWordMatcher.StripLeadingWakeWord(output, wakeWord);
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
            usingEb = _usingEarlybird;
            _latestEarlybirdUpdate = null;
            _lastProcessedTranscriptLength = 0;
            ResetCaptureFieldsLocked();
        }

        _silero.Reset();
        lock (_audioLock)
        {
            _vad.Reset();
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

    private void MarkCommandStart(double preRollSeconds)
    {
        lock (_audioLock)
        {
            long totalWritten = _ring.WriteCursor;
            long preSamples = (long)(Math.Max(1.2, preRollSeconds) * 16_000.0);
            long fallbackStart = Math.Max(0L, totalWritten - preSamples);
            long candidate = (_lastSpeechOnsetCursor > _muteEndCursor && (totalWritten - _lastSpeechOnsetCursor) <= 16_000L * 10L)
                ? Math.Min(fallbackStart, _lastSpeechOnsetCursor)
                : fallbackStart;
            _commandStartCursor = Math.Max(_muteEndCursor, candidate);
        }
    }

    private short[] SnapshotCommandAudio()
    {
        lock (_audioLock)
        {
            return _ring.ReadRange(_commandStartCursor, _ring.WriteCursor, _muteEndCursor);
        }
    }

    private bool IsActiveRefine(Guid refineId)
    {
        lock (_stateLock) return !_disposed && _activeRefineId == refineId;
    }

    private void ClearCommittingIfCurrent(Guid refineId)
    {
        lock (_stateLock)
        {
            if (_activeRefineId == refineId)
            {
                _isCommittingCommand = false;
            }
        }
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
