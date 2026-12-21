using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Security;
using Benson.Core.State;
using Path = Avalonia.Controls.Shapes.Path;

namespace Benson.Linux.UI;

/// <summary>
/// The one floating bar at the top of the screen, as on Mac and Windows: resting "Ask Benson" bar with
/// the microphone, inline typing and steering, the working status with Stop, Resume and Dismiss, the
/// Undo chip, guide steps, and the SafetyGate confirmation card. It names the action, never your words.
/// </summary>
internal sealed class TopBarWindow : Window
{
    private const double ReadyWidth = 276;
    private const double TypingWidth = 456;
    private const int MaxHistory = 30;

    private static readonly string[] Placeholders =
    [
        "Try: \"Open YouTube and search lo-fi beats\"",
        "Try: \"Summarize what is on my screen\"",
        "Try: \"Tile this window to the left half\"",
        "Try: \"Remind me in 10 minutes to check the build\"",
        "Try: \"Find the download button and circle it\"",
        "Try: \"Read this page and list the key points\""
    ];

    private readonly AppState _state;
    private readonly GuideModeController _guide;
    private readonly Func<bool> _hasRunningTask;
    private readonly Action _onStop;
    private readonly Action _onUndo;
    private readonly Action<bool, bool> _onResolveConfirmation;
    private readonly Action _onResume;
    private readonly Action<string> _onSubmit;
    private readonly Action<string> _onSteer;
    private readonly Action _onVoiceTap;
    private readonly Action _onEndOpenSession;
    private readonly Action _onTypingShown;

    private readonly StackPanel _root;
    private readonly Border _readyBar;
    private readonly Border _micButton;
    private readonly Path _micGlyph;
    private readonly Path _micSlash;
    private readonly TextBlock _readyPrompt;
    private readonly Border _hotkeyChip;
    private readonly TextBlock _hotkeyText;

    private readonly Border _typingBar;
    private readonly TextBox _input;
    private readonly Button _send;

    private readonly Border _workingBar;
    private readonly Ellipse _orbCore;
    private readonly Path _orbRing;
    private readonly RotateTransform _orbRotate = new();
    private readonly TextBlock _statusText;
    private readonly Button _resume;
    private readonly Button _stop;
    private readonly Button _dismiss;

    private readonly Border _undoChip;
    private readonly TextBlock _undoText;

    private readonly Border _guideBar;
    private readonly TextBlock _guideText;

    private readonly Border _confirmCard;
    private readonly TextBlock _confirmSummary;
    private readonly TextBlock _confirmReason;
    private readonly Border _confirmPreviewBorder;
    private readonly TextBlock _confirmPreview;
    private readonly Button _confirmSession;
    private readonly TextBlock _confirmHint;

    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _hideTimer;
    private readonly List<string> _history = [];
    private int? _historyIndex;
    private string _draftBeforeHistory = string.Empty;
    private int _placeholderIndex;
    private bool _typing;
    private bool _steering;
    private nuint _previousWindow;
    private int _dodgeDepth;
    private DateTime _confirmShownAt;
    private PendingConfirmation? _lastConfirmation;
    private bool _disposed;
    private bool _ready;

    public bool IsTypingMode => _typing;

    public TopBarWindow(
        AppState state,
        GuideModeController guide,
        Func<bool> hasRunningTask,
        Action onStop,
        Action onUndo,
        Action<bool, bool> onResolveConfirmation,
        Action onResume,
        Action<string> onSubmit,
        Action<string> onSteer,
        Action onVoiceTap,
        Action onEndOpenSession,
        Action onTypingShown)
    {
        _state = state;
        _guide = guide;
        _hasRunningTask = hasRunningTask;
        _onStop = onStop;
        _onUndo = onUndo;
        _onResolveConfirmation = onResolveConfirmation;
        _onResume = onResume;
        _onSubmit = onSubmit;
        _onSteer = onSteer;
        _onVoiceTap = onVoiceTap;
        _onEndOpenSession = onEndOpenSession;
        _onTypingShown = onTypingShown;

        Title = "Benson";
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;

        // Ready bar
        _micGlyph = new Path
        {
            Data = UiKit.Geo("M 6,1 C 6.94,1 7.7,1.76 7.7,2.7 V 5.1 C 7.7,6.04 6.94,6.8 6,6.8 C 5.06,6.8 4.3,6.04 4.3,5.1 V 2.7 C 4.3,1.76 5.06,1 6,1 Z M 2.8,5.2 A 3.2,3.2 0 0 0 9.2,5.2 M 6,8.4 V 10.7 M 4.1,10.7 H 7.9"),
            Stroke = UiKit.Hex("#9EFFFFFF"),
            StrokeThickness = 1.1,
            Width = 12,
            Height = 12,
            Stretch = Stretch.None
        };
        _micSlash = new Path { Data = UiKit.Geo("M 2,2 L 10,10"), Stroke = UiKit.Hex("#9EFFFFFF"), StrokeThickness = 1.2, Width = 12, Height = 12, IsVisible = false };
        _micButton = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = UiKit.Hex("#14FFFFFF"),
            Child = new Panel { Children = { _micGlyph, _micSlash }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(_micButton, "Click to speak to Benson");
        _micButton.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (_state.IsSessionAwake && !_hasRunningTask()) _onEndOpenSession();
            else _onVoiceTap();
        };
        _readyPrompt = UiKit.Text("Ask Benson...", 12.5, UiKit.Muted);
        _readyPrompt.Margin = new Thickness(10, 0, 0, 0);
        _hotkeyText = UiKit.Text(string.Empty, 10.5, UiKit.Muted);
        _hotkeyChip = new Border
        {
            Background = UiKit.Hex("#14FFFFFF"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2),
            Child = _hotkeyText,
            VerticalAlignment = VerticalAlignment.Center
        };
        var readyGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        readyGrid.Children.Add(_micButton);
        Grid.SetColumn(_readyPrompt, 1);
        readyGrid.Children.Add(_readyPrompt);
        Grid.SetColumn(_hotkeyChip, 2);
        readyGrid.Children.Add(_hotkeyChip);
        _readyBar = Capsule(readyGrid, ReadyWidth, 36);
        _readyBar.Cursor = new Cursor(StandardCursorType.Ibeam);
        _readyBar.PointerPressed += (_, e) =>
        {
            if (e.Handled) return;
            EnterTypingMode();
        };

        // Typing bar
        _input = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = UiKit.White,
            CaretBrush = UiKit.White,
            FontSize = 14,
            VerticalContentAlignment = VerticalAlignment.Center,
            Watermark = Placeholders[0],
            AcceptsReturn = false,
            MaxLength = 4000
        };
        _input.KeyDown += OnInputKeyDown;
        _input.TextChanged += (_, _) => UpdateSend();
        _send = UiKit.Button("Send", SubmitCurrentInput, primary: true);
        var voice = UiKit.Button("Voice", SwitchTypingToVoice, tip: "Speak instead");
        var typingGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        typingGrid.Children.Add(_input);
        Grid.SetColumn(voice, 1);
        voice.Margin = new Thickness(6, 0, 0, 0);
        typingGrid.Children.Add(voice);
        Grid.SetColumn(_send, 2);
        _send.Margin = new Thickness(6, 0, 0, 0);
        typingGrid.Children.Add(_send);
        _typingBar = Capsule(typingGrid, TypingWidth, 46);

        // Working bar with the orb
        _orbCore = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(Color.Parse("#FFCCEEFF"), 0.1),
                    new GradientStop(Color.Parse("#FF5BC7FF"), 0.55),
                    new GradientStop(Color.Parse("#FF2A8CFA"), 1.0)
                }
            }
        };
        _orbRing = new Path
        {
            Data = UiKit.Geo("M 13,2 A 11,11 0 0 1 24,13 M 13,24 A 11,11 0 0 1 2,13"),
            Stroke = UiKit.Hex("#AA5BC7FF"),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            Width = 26,
            Height = 26,
            RenderTransform = _orbRotate,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative)
        };
        var orb = new Panel { Width = 26, Height = 26, Children = { _orbRing, _orbCore } };
        _orbCore.HorizontalAlignment = HorizontalAlignment.Center;
        _orbCore.VerticalAlignment = VerticalAlignment.Center;
        _statusText = UiKit.Text("Working", 13, UiKit.White, FontWeight.Medium);
        _statusText.Margin = new Thickness(8, 0, 6, 0);
        _statusText.PointerPressed += (_, _) =>
        {
            if (_hasRunningTask() && _state.Phase is JarvisPhase.Thinking or JarvisPhase.Acting) EnterTypingMode();
        };
        _resume = UiKit.Button("Resume", () => _onResume(), primary: true);
        _stop = UiKit.Button("Stop", () => _onStop(), destructive: true, tip: "Stop Benson now");
        _dismiss = UiKit.Button("Dismiss", () => _state.DismissErrorPill());
        var workingGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto") };
        workingGrid.Children.Add(orb);
        Grid.SetColumn(_statusText, 1);
        workingGrid.Children.Add(_statusText);
        Grid.SetColumn(_resume, 2);
        _resume.Margin = new Thickness(4, 0, 0, 0);
        workingGrid.Children.Add(_resume);
        Grid.SetColumn(_stop, 3);
        _stop.Margin = new Thickness(4, 0, 0, 0);
        workingGrid.Children.Add(_stop);
        Grid.SetColumn(_dismiss, 4);
        _dismiss.Margin = new Thickness(4, 0, 0, 0);
        workingGrid.Children.Add(_dismiss);
        _workingBar = Capsule(workingGrid, ReadyWidth, 40);

        // Undo chip
        _undoText = UiKit.Text("Undo", 12.5);
        _undoChip = Capsule(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { UiKit.Text("Undo", 12.5, UiKit.Accent, FontWeight.SemiBold), _undoText }
        }, ReadyWidth, 34);
        _undoChip.Cursor = new Cursor(StandardCursorType.Hand);
        _undoChip.PointerPressed += (_, _) => _onUndo();

        // Guide bar
        _guideText = UiKit.Text("Step 1", 12.5);
        _guideBar = Capsule(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _guideText, UiKit.Button("Next", () => _guide.AdvanceStep()), UiKit.Button("End", () => _guide.Stop(completed: false)) }
        }, ReadyWidth, 38);

        // Confirmation card
        _confirmSummary = UiKit.Text(string.Empty, 13.5, UiKit.White, FontWeight.SemiBold, wrap: true);
        _confirmReason = UiKit.Text(string.Empty, 12, UiKit.Muted, wrap: true);
        _confirmPreview = new TextBlock { FontFamily = new FontFamily("monospace"), FontSize = 11.5, Foreground = UiKit.Hex("#E6FFFFFF"), TextWrapping = TextWrapping.Wrap, MaxHeight = 120 };
        _confirmPreviewBorder = new Border { Background = UiKit.Hex("#14FFFFFF"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 6), Child = _confirmPreview };
        _confirmSession = UiKit.Button("Allow for session", () => Resolve(true, true));
        _confirmHint = UiKit.Text("Or say \"confirm\" or \"cancel\".", 11, UiKit.Faint);
        var confirmButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { UiKit.Button("Cancel", () => Resolve(false, false), destructive: true), _confirmSession, UiKit.Button("Allow once", () => Resolve(true, false), primary: true) }
        };
        _confirmCard = new Border
        {
            Width = TypingWidth,
            Background = UiKit.Hex("#F2101114"),
            BorderBrush = UiKit.AmberBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 6, 0, 0),
            Child = new StackPanel { Spacing = 8, Children = { _confirmSummary, _confirmReason, _confirmPreviewBorder, confirmButtons, _confirmHint } }
        };

        _root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(10, 4, 10, 10),
            Children = { _readyBar, _typingBar, _workingBar, _guideBar, _undoChip, _confirmCard }
        };
        Content = _root;

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _animTimer.Tick += (_, _) => _orbRotate.Angle = (_orbRotate.Angle + 4) % 360;
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_disposed && CurrentMode() == UnifiedBarDisplayMode.Hidden && IsVisible) Hide();
        };

        Deactivated += (_, _) =>
        {
            if (_typing) ExitTypingMode(restoreFocus: false);
        };
        Closing += (_, e) =>
        {
            if (!_disposed) e.Cancel = true;
        };

        _state.PropertyChanged += OnStateChanged;
        _state.VoiceMeter.PropertyChanged += OnVoiceMeter;
        _guide.StateChanged += () => SyncNow();
        WindowHints.SetWindowType(this, "UTILITY");
        _ready = true;
        SyncCore();
    }

    private static Border Capsule(Control child, double width, double height) => new()
    {
        Width = width,
        MinHeight = height,
        Background = UiKit.Black,
        BorderBrush = UiKit.Hex("#1FFFFFFF"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(height / 2),
        Padding = new Thickness(6, 4, 8, 4),
        Child = child,
        HorizontalAlignment = HorizontalAlignment.Center
    };

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.Phase):
            case nameof(AppState.PendingConfirmation):
            case nameof(AppState.CanUndoLastTask):
            case nameof(AppState.LastTaskUndoSummary):
            case nameof(AppState.IsScreenRecording):
            case nameof(AppState.ScreenRecordingCountdown):
            case nameof(AppState.LiveStatusText):
            case nameof(AppState.ErrorPillLabel):
            case nameof(AppState.PausedByUserTakeover):
            case nameof(AppState.IsSessionAwake):
            case nameof(AppState.IsWakeListeningEnabled):
            case nameof(AppState.ListeningEnabled):
            case nameof(AppState.IsListeningPausedForLock):
            case nameof(AppState.StatusPillPlacement):
            case nameof(AppState.AlwaysShowCommandBar):
            case nameof(AppState.CommandBarHotkey):
            case nameof(AppState.RequireVoiceConfirmation):
                SyncNow();
                break;
        }
    }

    private void OnVoiceMeter(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(VoiceMeterState.Level)) return;
        float level = _state.VoiceMeter.Level;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            double l = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0;
            _micButton.BorderThickness = new Thickness(l > 0.04 ? 1.5 : 0);
            _micButton.BorderBrush = UiKit.Accent;
        });
    }

    public void SyncNow()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) SyncCore();
        else Dispatcher.UIThread.Post(SyncCore);
    }

    private UnifiedBarDisplayMode CurrentMode() =>
        StatusPillPolicy.ResolveUnifiedBarMode(
            phase: _state.Phase,
            isTypingMode: _typing,
            hasRunningTask: _hasRunningTask(),
            alwaysShowCommandBar: _state.AlwaysShowCommandBar,
            isSessionAwake: _state.IsSessionAwake,
            isListeningEnabled: _state.IsWakeListeningEnabled,
            isPausedForLock: _state.IsListeningPausedForLock,
            hasPendingConfirmation: _state.PendingConfirmation is not null,
            isScreenRecording: _state.IsScreenRecording,
            recordingCountdown: _state.ScreenRecordingCountdown,
            canUndoLastTask: _state.CanUndoLastTask,
            errorPillLabel: _state.ErrorPillLabel,
            pausedByUserTakeover: _state.PausedByUserTakeover,
            isGuideActive: _guide.IsActive);

    private void SyncCore()
    {
        if (_disposed) return;
        if (_typing && _state.PendingConfirmation is not null)
        {
            _typing = false;
            _input.Text = string.Empty;
        }

        var mode = CurrentMode();
        if (mode == UnifiedBarDisplayMode.Hidden)
        {
            _lastConfirmation = null;
            SetAnimating(false);
            if (IsVisible && !_hideTimer.IsEnabled) _hideTimer.Start();
            return;
        }
        _hideTimer.Stop();

        _readyBar.IsVisible = mode is UnifiedBarDisplayMode.Ready or UnifiedBarDisplayMode.ReadyOpenMic;
        _typingBar.IsVisible = mode is UnifiedBarDisplayMode.Typing or UnifiedBarDisplayMode.TypingSteering;
        _undoChip.IsVisible = mode == UnifiedBarDisplayMode.UndoChip;
        bool working = mode == UnifiedBarDisplayMode.Working;
        var pending = _state.PendingConfirmation;
        var phase = _state.Phase;
        bool recording = _state.IsScreenRecording || (_state.ScreenRecordingCountdown ?? 0) > 0;
        bool paused = !recording && pending is null && (phase == JarvisPhase.Paused || (_state.PausedByUserTakeover && phase is JarvisPhase.Sleeping or JarvisPhase.Acting));
        bool error = !recording && pending is null && !paused && (phase == JarvisPhase.Error || (!string.IsNullOrWhiteSpace(_state.ErrorPillLabel) && phase == JarvisPhase.Sleeping));
        bool guide = working && pending is null && _guide.IsActive && phase == JarvisPhase.Sleeping && !recording && !paused && !error;

        _guideBar.IsVisible = guide;
        _workingBar.IsVisible = working && !guide;
        _confirmCard.IsVisible = working && pending is not null;

        if (_readyBar.IsVisible)
        {
            bool openMic = mode == UnifiedBarDisplayMode.ReadyOpenMic;
            _readyBar.BorderBrush = openMic ? UiKit.Hex("#4D5BC7FF") : UiKit.Hex("#1FFFFFFF");
            bool off = !_state.IsWakeListeningEnabled || _state.IsListeningPausedForLock;
            _micSlash.IsVisible = off;
            _micGlyph.Stroke = openMic ? UiKit.Accent : off ? UiKit.Faint : UiKit.Hex("#9EFFFFFF");
            _micButton.Background = openMic ? UiKit.Hex("#2E5BC7FF") : UiKit.Hex("#14FFFFFF");
            ToolTip.SetTip(_micButton, openMic ? "Listening for follow-ups. Click to stop"
                : _state.IsListeningPausedForLock ? "Listening paused while locked. Click to listen"
                : off ? "Voice listening is off. Click to listen" : "Click to speak to Benson");
            string hk = _state.CommandBarHotkey.DisplayName();
            _hotkeyChip.IsVisible = hk.Length > 0;
            _hotkeyText.Text = hk;
        }

        if (_typingBar.IsVisible)
        {
            _steering = mode == UnifiedBarDisplayMode.TypingSteering;
            _input.Watermark = _steering ? "Steer Benson..." : Placeholders[_placeholderIndex % Placeholders.Length];
        }

        if (_undoChip.IsVisible)
            _undoText.Text = _state.LastTaskUndoSummary ?? string.Empty;

        if (guide)
            _guideText.Text = $"Step {_guide.StepProgressLabel}";

        bool animate = false;
        if (_workingBar.IsVisible)
        {
            if (pending is not null)
            {
                _statusText.Text = "Confirm action";
                _statusText.Foreground = UiKit.White;
                _workingBar.BorderBrush = UiKit.AmberBorder;
                _resume.IsVisible = false;
                _stop.IsVisible = true;
                _dismiss.IsVisible = false;
                _confirmSummary.Text = pending.Summary;
                _confirmReason.Text = pending.Reason;
                _confirmReason.IsVisible = !string.IsNullOrWhiteSpace(pending.Reason);
                _confirmPreview.Text = pending.CommandPreview;
                _confirmPreviewBorder.IsVisible = !string.IsNullOrWhiteSpace(pending.CommandPreview);
                _confirmSession.IsVisible = pending.AllowSessionRemember;
                _confirmHint.IsVisible = _state.RequireVoiceConfirmation;
                SetOrbColor("#FFFFB340");
                animate = true;
                if (!ReferenceEquals(pending, _lastConfirmation))
                {
                    _lastConfirmation = pending;
                    _confirmShownAt = DateTime.UtcNow;
                }
            }
            else
            {
                _lastConfirmation = null;
                _statusText.Text = StatusPillPolicy.ResolvedStatusTitle(phase, _state.LiveStatusText, _state.IsScreenRecording,
                    _state.ScreenRecordingCountdown, _guide.IsActive, _guide.StepProgressLabel, string.Empty, _state.ErrorPillLabel, _state.PausedByUserTakeover);
                _statusText.Foreground = error ? UiKit.ErrorText : UiKit.White;
                _workingBar.BorderBrush = error ? UiKit.ErrorBorder : paused ? UiKit.AmberBorder : UiKit.Hairline;
                _resume.IsVisible = paused;
                _stop.IsVisible = !error;
                _dismiss.IsVisible = error;
                ToolTip.SetTip(_stop, recording ? "Stop screen recording" : paused ? "Cancel paused task" : "Stop Benson now");
                SetOrbColor(recording || error ? "#FFFF5C61" : paused ? "#FFFFB340" : phase == JarvisPhase.Listening ? "#FF5BC7FF" : "#FF7AB3FF");
                animate = !error && !paused;
            }
        }

        PlaceAtTop();
        if (!IsVisible && _dodgeDepth == 0) Show();
        SetAnimating(IsVisible && animate);
    }

    private void SetOrbColor(string hex)
    {
        var c = Color.Parse(hex);
        _orbRing.Stroke = new SolidColorBrush(c, 0.8);
        _orbCore.Fill = new RadialGradientBrush
        {
            GradientStops = { new GradientStop(Colors.White, 0.05), new GradientStop(c, 0.6), new GradientStop(Color.FromArgb(255, (byte)(c.R * 0.6), (byte)(c.G * 0.6), (byte)(c.B * 0.8)), 1.0) }
        };
    }

    private void SetAnimating(bool on)
    {
        if (on && !_animTimer.IsEnabled) _animTimer.Start();
        else if (!on && _animTimer.IsEnabled)
        {
            _animTimer.Stop();
            _orbRotate.Angle = 0;
        }
    }

    // The window sizes itself to its content, so it is placed again whenever that size changes.
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Avalonia raises this from the base constructor too, before this window's fields exist.
        if (change.Property == ClientSizeProperty && _ready && !_disposed) PlaceAtTop();
    }

    private void PlaceAtTop()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;
        var work = screen.WorkingArea;
        double scale = screen.Scaling;
        double expected = (_typing ? TypingWidth : ReadyWidth) + 20;
        double width = (ClientSize.Width > 1 ? ClientSize.Width : expected) * scale;
        var frame = new RectD(work.X, work.Y, work.Width, work.Height);
        var placement = StatusPillPolicy.ParsePlacement(_state.StatusPillPlacement);
        double x = StatusPillPolicy.PanelOriginX(placement, frame, width, margin: 8 * scale);
        var target = new PixelPoint((int)Math.Round(x), work.Y + (int)Math.Round(2 * scale));
        if (Position != target) Position = target;
    }

    /// <summary>Global rectangle of the bar, for screenshot masking and click dodging.</summary>
    public RectD? ScreenRect()
    {
        if (!IsVisible) return null;
        double scale = Screens.Primary?.Scaling ?? 1.0;
        return new RectD(Position.X, Position.Y, ClientSize.Width * scale, ClientSize.Height * scale);
    }

    // ---------------- typing ----------------

    public void EnterTypingMode()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || _state.PendingConfirmation is not null) return;
            if (!_typing)
            {
                nuint active = WindowHints.ActiveWindow();
                nuint own = WindowHints.Xid(this);
                if (active != 0 && active != own) _previousWindow = active;
                _typing = true;
                _input.Text = string.Empty;
                _historyIndex = null;
                _draftBeforeHistory = string.Empty;
                _placeholderIndex = (_placeholderIndex + 1) % Placeholders.Length;
                SyncCore();
                _onTypingShown();
            }
            if (!IsVisible) Show();
            Activate();
            WindowHints.Activate(WindowHints.Xid(this));
            _input.Focus();
            UpdateSend();
        });
    }

    public void ExitTypingMode(bool restoreFocus)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var prev = _previousWindow;
            _previousWindow = 0;
            if (_typing)
            {
                _typing = false;
                _input.Text = string.Empty;
                SyncCore();
            }
            if (restoreFocus && prev != 0) WindowHints.Activate(prev);
        });
    }

    public void ToggleTypingMode()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_typing) ExitTypingMode(restoreFocus: true);
            else EnterTypingMode();
        });
    }

    public void RecordCommandHistory(string cmd)
    {
        string trimmed = (cmd ?? string.Empty).Trim();
        if (trimmed.Length == 0 || PrivacyRedactor.ContainsSecret(trimmed)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_history.Count == 0 || _history[^1] != trimmed)
            {
                _history.Add(trimmed);
                if (_history.Count > MaxHistory) _history.RemoveRange(0, _history.Count - MaxHistory);
            }
        });
    }

    private void UpdateSend() => _send.IsEnabled = !string.IsNullOrWhiteSpace(_input.Text);

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                SubmitCurrentInput();
                break;
            case Key.Escape:
                e.Handled = true;
                ExitTypingMode(restoreFocus: true);
                break;
            case Key.Up:
                e.Handled = true;
                if (_history.Count == 0) break;
                if (_historyIndex is { } idx) _historyIndex = Math.Max(0, idx - 1);
                else
                {
                    _draftBeforeHistory = _input.Text ?? string.Empty;
                    _historyIndex = _history.Count - 1;
                }
                SetInput(_history[_historyIndex.Value]);
                break;
            case Key.Down:
                e.Handled = true;
                if (_historyIndex is not { } i) break;
                if (i + 1 < _history.Count)
                {
                    _historyIndex = i + 1;
                    SetInput(_history[i + 1]);
                }
                else
                {
                    _historyIndex = null;
                    SetInput(_draftBeforeHistory);
                }
                break;
        }
    }

    private void SetInput(string text)
    {
        _input.Text = text;
        _input.CaretIndex = text.Length;
    }

    private void SubmitCurrentInput()
    {
        string cmd = (_input.Text ?? string.Empty).Trim();
        bool steering = _hasRunningTask();
        var prev = _previousWindow;
        ExitTypingMode(restoreFocus: false);
        if (prev != 0) WindowHints.Activate(prev);
        if (cmd.Length == 0) return;
        RecordCommandHistory(cmd);
        if (steering)
        {
            _onSteer(cmd);
            return;
        }
        // Let the previous window take focus back before the first action runs.
        DispatcherTimer.RunOnce(() => { if (!_disposed) _onSubmit(cmd); }, TimeSpan.FromMilliseconds(120));
    }

    private void SwitchTypingToVoice()
    {
        var prev = _previousWindow;
        ExitTypingMode(restoreFocus: false);
        if (prev != 0) WindowHints.Activate(prev);
        _onVoiceTap();
    }

    private void Resolve(bool approved, bool allowSession)
    {
        // A click right as the card appears is ignored, so a stray click never approves a risky action.
        if ((DateTime.UtcNow - _confirmShownAt).TotalMilliseconds < 300) return;
        _onResolveConfirmation(approved, allowSession);
    }

    // ---------------- dodge ----------------

    /// <summary>Hides the bar while Benson clicks right where it sits, and refuses clicks on the confirmation card.</summary>
    public async Task<T> WithTemporaryDodgeAsync<T>(PointD globalPoint, Func<Task<T>> action)
    {
        if (_disposed) return await action().ConfigureAwait(false);
        var (blocked, dodged) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_typing) return (false, false);
            var rect = ScreenRect();
            if (_state.PendingConfirmation is not null)
                return (rect is { } r && r.InsetBy(-12, -12).Contains(globalPoint), false);
            if (rect is not { } frame || !frame.InsetBy(-36, -36).Contains(globalPoint)) return (false, false);
            if (_dodgeDepth++ == 0) Hide();
            return (false, true);
        });
        if (blocked) throw new InvalidOperationException("Blocked click on active confirmation dialog");
        if (!dodged) return await action().ConfigureAwait(false);
        try
        {
            await Task.Delay(40).ConfigureAwait(false);
            return await action().ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_dodgeDepth > 0) _dodgeDepth--;
                if (_dodgeDepth == 0) SyncCore();
            });
        }
    }

    public void HideImmediately()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _hideTimer.Stop();
            _typing = false;
            SetAnimating(false);
            if (IsVisible) Hide();
        });
    }

    public void DisposeBar()
    {
        _disposed = true;
        _state.PropertyChanged -= OnStateChanged;
        _state.VoiceMeter.PropertyChanged -= OnVoiceMeter;
        _animTimer.Stop();
        _hideTimer.Stop();
        try { Close(); } catch { }
    }
}
