using System.ComponentModel;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.State;
using Benson.Windows.Native;
using Wpf = System.Windows;
using WpfAnim = System.Windows.Media.Animation;
using WpfControls = System.Windows.Controls;
using WpfEffects = System.Windows.Media.Effects;
using WpfMedia = System.Windows.Media;
using WpfShapes = System.Windows.Shapes;
using WpfThreading = System.Windows.Threading;

namespace Benson.Windows.UI;

/// <summary>
/// Per-monitor click-through transparent HUD overlay manager:
/// 1. Hand-drawn vector annotations with deterministic penJitter seeded from Id.GetHashCode()
/// 2. Guide Mode pulsing sky-blue ring + directional arrow + pure-black "k/N · label" badge
/// 3. Pre-Flight amber spotlight rounded rectangle + warning badge over PendingConfirmation.TargetRect
/// 4. Lockstep custom cursor arrow + aura + click ripple (isolated to CursorOverlayState for 60 Hz glides)
/// 5. Adaptive TypewriterReplyCard (~200 chars/sec, suppressed while PendingConfirmation != null)
/// Automatically hides each monitor's window 360 ms after becoming empty.
/// </summary>
public sealed class HudOverlayManager : IDisposable
{
    private const double ReplyShadowPad = 18.0;
    private const double MaxReplyCardWidth = 350.0;
    private const double MaxReplyCardHeight = 360.0;

    private readonly AppState _appState;
    private readonly GuideModeController _guide;
    private readonly WpfThreading.Dispatcher _dispatcher;
    private readonly List<MonitorOverlay> _overlays = [];
    private readonly OverlayWindow _replyWindow;
    private readonly TypewriterReplyCard _replyCard;
    private readonly WpfThreading.DispatcherTimer _fgWatchTimer;

    private IReadOnlyList<HUDDrawing>? _lastDrawings;
    private string? _lastReplyText;
    private PointD? _lastReplyAnchor;
    private RectD? _lastReplyAvoidRect;
    private bool _lastReplyLight;
    private bool _lastReplyStreaming;
    private bool _lastStatusWidgetActive;
    private bool _lastHasPip;
    private PendingConfirmation? _lastPending;
    private Guid? _lastGuideStepId;
    private string _lastGuideProgress = string.Empty;
    private RectD _lastSampledReplyRect = RectD.Empty;
    private IntPtr _lastForegroundHwnd;
    private bool _disposed;

    public HudOverlayManager(AppState appState, GuideModeController guide, WpfThreading.Dispatcher? dispatcher = null)
    {
        _appState = appState;
        _guide = guide;
        _dispatcher = dispatcher ?? Wpf.Application.Current?.Dispatcher ?? WpfThreading.Dispatcher.CurrentDispatcher;

        _replyCard = new TypewriterReplyCard(
            _dispatcher,
            paused => _appState.SetReplyHoverPaused(paused),
            () => _appState.DismissReply());
        _replyCard.Root.HorizontalAlignment = Wpf.HorizontalAlignment.Left;
        _replyCard.Root.VerticalAlignment = Wpf.VerticalAlignment.Top;

        _replyWindow = new OverlayWindow
        {
            Title = "Benson Reply",
            Width = 100,
            Height = 60,
            AllowsTransparency = true,
            WindowStyle = Wpf.WindowStyle.None,
            Background = WpfHelpers.TransparentBrush,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = Wpf.ResizeMode.NoResize,
            Focusable = false,
            Content = new WpfControls.Border
            {
                Padding = new Wpf.Thickness(ReplyShadowPad),
                Background = WpfHelpers.TransparentBrush,
                Child = _replyCard.Root
            }
        };
        _replyWindow.DpiChangedCallback = () =>
        {
            if (!_disposed)
                WpfHelpers.SetStealthExcludeFromCapture(_replyWindow, _appState.StealthOnScreenShare);
        };
        WpfHelpers.ApplyOverlayWindowStyles(_replyWindow, clickThrough: false, noActivate: true);
        WpfHelpers.SetStealthExcludeFromCapture(_replyWindow, _appState.StealthOnScreenShare);
        WpfHelpers.EnsureWindowHandle(_replyWindow);

        _fgWatchTimer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _fgWatchTimer.Tick += (_, _) =>
        {
            if (_disposed) return;
            IntPtr fg = WpfHelpers.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _lastForegroundHwnd) return;
            _ = Win32.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return;
            _lastForegroundHwnd = fg;
            _appState.ClearEphemeralDrawings();
        };

        _appState.PropertyChanged += OnAppStatePropertyChanged;
        _appState.DrawingsChanged += OnDrawingsChanged;
        _appState.CursorOverlay.PropertyChanged += OnCursorPropertyChanged;
        _guide.StateChanged += OnGuideStateChanged;

        RebuildOverlays();
    }

    public void RebuildOverlays()
    {
        RunOnUi(RebuildOverlaysCore);
    }

    public void RefreshDrawingsAndReply()
    {
        RunOnUi(RefreshDrawingsAndReplyCore);
    }

    public void RefreshCursor()
    {
        RunOnUi(RefreshCursorCore);
    }

    private void RunOnUi(Action action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.BeginInvoke(action);
    }

    private void OnAppStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.StealthOnScreenShare):
                RunOnUi(() =>
                {
                    bool stealth = _appState.StealthOnScreenShare;
                    foreach (var ov in _overlays)
                        WpfHelpers.SetStealthExcludeFromCapture(ov.Window, stealth);
                    WpfHelpers.SetStealthExcludeFromCapture(_replyWindow, stealth);
                });
                break;

            case nameof(AppState.Drawings):
            case nameof(AppState.ReplyText):
            case nameof(AppState.ReplyAnchorPoint):
            case nameof(AppState.ReplyAvoidRect):
            case nameof(AppState.ReplyUseLightSurface):
            case nameof(AppState.IsReplyStreaming):
            case nameof(AppState.PendingConfirmation):
            case nameof(AppState.Phase):
            case nameof(AppState.IsScreenRecording):
            case nameof(AppState.ScreenRecordingCountdown):
            case nameof(AppState.CanUndoLastTask):
            case nameof(AppState.BackgroundPipThumbnail):
                RefreshDrawingsAndReply();
                break;
        }
    }

    private void OnDrawingsChanged() => RefreshDrawingsAndReply();
    private void OnGuideStateChanged() => RefreshDrawingsAndReply();

    private void OnCursorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CursorOverlayState.AgentCursorPoint) or nameof(CursorOverlayState.AgentCursorClickTick))
            RefreshCursor();
    }

    private void RebuildOverlaysCore()
    {
        if (_disposed) return;

        foreach (var ov in _overlays) ov.Dispose();
        _overlays.Clear();

        var screens = WpfHelpers.GetAllScreensInfo();
        foreach (var screen in screens)
        {
            _overlays.Add(new MonitorOverlay(screen, () => _appState.StealthOnScreenShare, _dispatcher));
        }

        // Force full layer sync on new windows
        _lastDrawings = null;
        _lastReplyText = null;
        _lastPending = null;
        _lastGuideStepId = null;

        RefreshDrawingsAndReplyCore();
        RefreshCursorCore();
    }

    private void RefreshDrawingsAndReplyCore()
    {
        if (_disposed || _overlays.Count == 0) return;

        var drawings = _appState.Drawings;
        var pending = _appState.PendingConfirmation;
        var replyText = pending is null ? _appState.ReplyText : null;
        var replyAnchor = _appState.ReplyAnchorPoint;
        var replyAvoidRect = _appState.ReplyAvoidRect;
        var replyLight = _appState.ReplyUseLightSurface;
        var replyStreaming = _appState.IsReplyStreaming;
        var guideStep = _guide.CurrentStep;
        var guideProgress = _guide.StepProgressLabel;
        var statusActive = IsStatusWidgetActive();
        var hasPip = _appState.BackgroundPipThumbnail is { Length: > 0 };

        bool drawingsDirty = !ReferenceEquals(drawings, _lastDrawings);
        bool guideDirty = guideStep?.Id != _lastGuideStepId || !string.Equals(guideProgress, _lastGuideProgress, StringComparison.Ordinal);
        bool pendingDirty = !Equals(pending, _lastPending);
        bool replyDirty = drawingsDirty
                          || !string.Equals(replyText, _lastReplyText, StringComparison.Ordinal)
                          || replyAnchor != _lastReplyAnchor
                          || replyAvoidRect != _lastReplyAvoidRect
                          || replyLight != _lastReplyLight
                          || replyStreaming != _lastReplyStreaming
                          || statusActive != _lastStatusWidgetActive
                          || hasPip != _lastHasPip;

        _lastDrawings = drawings;
        _lastGuideStepId = guideStep?.Id;
        _lastGuideProgress = guideProgress;
        _lastPending = pending;
        _lastReplyText = replyText;
        _lastReplyAnchor = replyAnchor;
        _lastReplyAvoidRect = replyAvoidRect;
        _lastReplyLight = replyLight;
        _lastReplyStreaming = replyStreaming;
        _lastStatusWidgetActive = statusActive;
        _lastHasPip = hasPip;

        foreach (var ov in _overlays)
        {
            if (drawingsDirty) ov.UpdateDrawings(drawings);
            if (guideDirty) ov.UpdateGuideStep(guideStep, guideProgress);
            if (pendingDirty) ov.UpdateSpotlight(pending);
            ov.UpdateVisibility();
        }

        bool hasEphemeral = drawings.Any(d => !d.Persist);
        if (hasEphemeral)
        {
            if (!_fgWatchTimer.IsEnabled)
            {
                _lastForegroundHwnd = WpfHelpers.GetForegroundWindow();
                _fgWatchTimer.Start();
            }
        }
        else if (_fgWatchTimer.IsEnabled)
        {
            _fgWatchTimer.Stop();
        }

        if (replyDirty)
            UpdateReplyWindow(replyText, replyAnchor, replyAvoidRect, replyLight, replyStreaming, drawings, statusActive, hasPip);
    }

    private void UpdateReplyWindow(
        string? replyText,
        PointD? anchor,
        RectD? avoidRect,
        bool useLightSurface,
        bool isStreaming,
        IReadOnlyList<HUDDrawing> drawings,
        bool statusActive,
        bool hasPip)
    {
        if (string.IsNullOrWhiteSpace(replyText) || _overlays.Count == 0)
        {
            _replyCard.Reset();
            _lastSampledReplyRect = RectD.Empty;
            _appState.SetReplyHoverPaused(false);
            if (_replyWindow.IsVisible) _replyWindow.Hide();
            return;
        }

        ScreenDipInfo? target = null;
        if (anchor is { } a)
        {
            foreach (var ov in _overlays)
            {
                if (ov.Screen.PhysicalBounds.Contains(a))
                {
                    target = ov.Screen;
                    break;
                }
            }
        }
        if (target is null && drawings.Count > 0)
        {
            var first = drawings[0];
            foreach (var ov in _overlays)
            {
                if (ov.Screen.PhysicalBounds.InsetBy(-80 * ov.Screen.DpiScale, -80 * ov.Screen.DpiScale).Contains(first.X, first.Y))
                {
                    target = ov.Screen;
                    break;
                }
            }
        }
        if (target is null && anchor is null && avoidRect is { } av && !av.IsEmpty)
        {
            foreach (var ov in _overlays)
            {
                if (!ov.Screen.PhysicalBounds.Intersect(av).IsEmpty)
                {
                    target = ov.Screen;
                    break;
                }
            }
        }
        var screen = target ?? _overlays.FirstOrDefault(o => o.Screen.IsPrimary)?.Screen ?? _overlays[0].Screen;

        _replyCard.SetText(replyText!, useLightSurface, isStreaming);
        _replyCard.Root.Measure(new Wpf.Size(MaxReplyCardWidth, MaxReplyCardHeight));
        double cardW = Math.Clamp(_replyCard.Root.DesiredSize.Width, 64.0, MaxReplyCardWidth);
        double cardH = Math.Clamp(_replyCard.Root.DesiredSize.Height, 36.0, MaxReplyCardHeight);

        var (localLeft, localTop) = ClampedReplyTopLeft(screen, drawings, anchor, avoidRect, cardW, cardH, statusActive && screen.IsPrimary, hasPip && screen.IsPrimary);
        double scale = screen.DpiScale;
        var winPhys = new RectD(
            screen.PhysicalBounds.X + (localLeft - ReplyShadowPad) * scale,
            screen.PhysicalBounds.Y + (localTop - ReplyShadowPad) * scale,
            (cardW + ReplyShadowPad * 2.0) * scale,
            (cardH + ReplyShadowPad * 2.0) * scale);

        _replyWindow.Width = cardW + ReplyShadowPad * 2.0;
        _replyWindow.Height = cardH + ReplyShadowPad * 2.0;
        if (!_replyWindow.IsVisible)
        {
            WpfHelpers.SetWindowPhysicalBounds(_replyWindow, winPhys);
            _replyWindow.Show();
            WpfHelpers.SetWindowPhysicalBounds(_replyWindow, winPhys);
            WpfHelpers.SetStealthExcludeFromCapture(_replyWindow, _appState.StealthOnScreenShare);
            _replyWindow.Topmost = true;
        }
        else
        {
            WpfHelpers.SetWindowPhysicalBounds(_replyWindow, winPhys);
        }

        var cardPhys = new RectD(
            screen.PhysicalBounds.X + localLeft * scale,
            screen.PhysicalBounds.Y + localTop * scale,
            cardW * scale,
            cardH * scale);
        bool rectMoved = _lastSampledReplyRect.IsEmpty
                         || Math.Abs(cardPhys.MidX - _lastSampledReplyRect.MidX) > 16.0 * scale
                         || Math.Abs(cardPhys.MidY - _lastSampledReplyRect.MidY) > 16.0 * scale
                         || Math.Abs(cardPhys.Width - _lastSampledReplyRect.Width) > 32.0 * scale
                         || Math.Abs(cardPhys.Height - _lastSampledReplyRect.Height) > 32.0 * scale;
        if (rectMoved)
        {
            _lastSampledReplyRect = cardPhys;
            _ = Task.Run(() =>
            {
                if (!_disposed) _appState.RefreshReplySurfaceLuminance(cardPhys);
            });
        }
    }

    private static RectD DrawingRectLocal(HUDDrawing item, ScreenDipInfo screen)
    {
        double scale = screen.DpiScale;
        var start = screen.ToLocalDip(item.X, item.Y);
        double sx = start.X;
        double sy = start.Y;
        double iw = item.Width / scale;
        double ih = item.Height / scale;
        RectD rect;
        switch (item.Kind)
        {
            case HUDDrawingKind.Circle:
            case HUDDrawingKind.Ripple:
            {
                double w = Math.Max(32, iw);
                double h = Math.Max(32, ih);
                rect = new RectD(sx - w * 0.5, sy - h * 0.5, w, h);
                break;
            }
            case HUDDrawingKind.Box:
                rect = new RectD(sx, sy, Math.Max(28, iw), Math.Max(22, ih));
                break;
            case HUDDrawingKind.Highlight:
                rect = new RectD(sx, sy, Math.Max(36, iw), Math.Max(20, ih));
                break;
            case HUDDrawingKind.Arrow:
            case HUDDrawingKind.Line:
            {
                double defDx = item.Kind == HUDDrawingKind.Arrow ? 70 * scale : 90 * scale;
                double defDy = item.Kind == HUDDrawingKind.Arrow ? 45 * scale : 0;
                var end = screen.ToLocalDip(item.EndX ?? (item.X + defDx), item.EndY ?? (item.Y + defDy));
                double minX = Math.Min(sx, end.X) - 8;
                double minY = Math.Min(sy, end.Y) - 8;
                double maxX = Math.Max(sx, end.X) + 8;
                double maxY = Math.Max(sy, end.Y) + 8;
                rect = new RectD(minX, minY, maxX - minX, maxY - minY);
                break;
            }
            case HUDDrawingKind.Label:
                rect = new RectD(sx - 110, sy - 16, 220, 32);
                break;
            default:
                rect = new RectD(sx - 16, sy - 16, 32, 32);
                break;
        }

        if (!string.IsNullOrWhiteSpace(item.Label) &&
            item.Kind is HUDDrawingKind.Circle or HUDDrawingKind.Ripple or HUDDrawingKind.Box or HUDDrawingKind.Arrow)
        {
            rect = new RectD(rect.X, rect.Y - 28.0, rect.Width, rect.Height + 28.0);
        }
        return rect;
    }

    private static (double Left, double Top) ClampedReplyTopLeft(
        ScreenDipInfo screen,
        IReadOnlyList<HUDDrawing> drawings,
        PointD? anchor,
        RectD? avoidRect,
        double cardW,
        double cardH,
        bool statusActive,
        bool hasPip)
    {
        double waLeft = screen.DipWorkArea.X - screen.DipBounds.X;
        double waTop = screen.DipWorkArea.Y - screen.DipBounds.Y;
        double waRight = waLeft + screen.DipWorkArea.Width;
        double waBottom = waTop + screen.DipWorkArea.Height;

        const double sidePad = 16.0;
        double minX = waLeft + sidePad;
        double maxX = Math.Max(minX, waRight - sidePad - cardW);
        double maxY = Math.Max(waTop + 16.0, waBottom - 16.0 - cardH);
        double pillSafeTop = Math.Min(maxY, waTop + (statusActive ? (hasPip ? 248.0 : 112.0) : 20.0));
        double pillLeft = screen.DipBounds.Width * 0.5 - 200.0;
        double pillRight = screen.DipBounds.Width * 0.5 + 200.0;

        double uMinX = double.MaxValue, uMinY = double.MaxValue, uMaxX = double.MinValue, uMaxY = double.MinValue;
        bool hasUnion = false;
        double pad = 80.0 * screen.DpiScale;
        var expanded = screen.PhysicalBounds.InsetBy(-pad, -pad);
        foreach (var d in drawings)
        {
            if (!expanded.Contains(d.X, d.Y)) continue;
            var r = DrawingRectLocal(d, screen);
            uMinX = Math.Min(uMinX, r.Left);
            uMinY = Math.Min(uMinY, r.Top);
            uMaxX = Math.Max(uMaxX, r.Right);
            uMaxY = Math.Max(uMaxY, r.Bottom);
            hasUnion = true;
        }

        double chosenLeft;
        double chosenTop;
        if (hasUnion)
        {
            double rightSpace = (waRight - sidePad) - uMaxX;
            double leftSpace = uMinX - minX;
            double topGap = uMinY - pillSafeTop;
            double bottomGap = (waBottom - 16.0) - uMaxY;
            double unionMidY = (uMinY + uMaxY) * 0.5;
            double centerLeft = waLeft + (screen.DipWorkArea.Width - cardW) * 0.5;

            if (rightSpace >= cardW + 24.0)
            {
                chosenLeft = uMaxX + 24.0;
                chosenTop = unionMidY - cardH * 0.5;
            }
            else if (leftSpace >= cardW + 24.0)
            {
                chosenLeft = uMinX - 24.0 - cardW;
                chosenTop = unionMidY - cardH * 0.5;
            }
            else if (topGap >= cardH + 16.0)
            {
                chosenLeft = centerLeft;
                chosenTop = uMinY - 16.0 - cardH;
            }
            else if (bottomGap >= cardH + 16.0)
            {
                chosenLeft = centerLeft;
                chosenTop = uMaxY + 16.0;
            }
            else if (topGap >= bottomGap)
            {
                chosenLeft = centerLeft;
                chosenTop = pillSafeTop;
            }
            else
            {
                chosenLeft = centerLeft;
                chosenTop = maxY;
            }
        }
        else if (anchor is { } a && screen.PhysicalBounds.Contains(a))
        {
            var la = screen.ToLocalDip(a.X, a.Y);
            chosenLeft = la.X < screen.DipBounds.Width * 0.5 ? la.X + 20.0 : la.X - cardW - 20.0;
            chosenTop = la.Y - cardH * 0.5;
        }
        else
        {
            RectD? avoidLocal = null;
            if (avoidRect is { } av && !av.IsEmpty && !screen.PhysicalBounds.Intersect(av).IsEmpty)
            {
                var pt = screen.ToLocalDip(av.X, av.Y);
                avoidLocal = new RectD(pt.X, pt.Y, av.Width / screen.DpiScale, av.Height / screen.DpiScale);
            }
            (chosenLeft, chosenTop) = OrchestratorHelpers.UnanchoredReplyTopLeft(
                avoidLocal, cardW, cardH, waLeft, waTop, screen.DipWorkArea.Width, screen.DipWorkArea.Height, pillSafeTop);
        }

        chosenLeft = Math.Clamp(chosenLeft, minX, maxX);
        bool overlapsPill = statusActive && chosenLeft < pillRight && (chosenLeft + cardW) > pillLeft;
        double clampMinY = overlapsPill ? pillSafeTop : Math.Min(waTop + 16.0, maxY);
        chosenTop = Math.Clamp(chosenTop, clampMinY, maxY);
        return (chosenLeft, chosenTop);
    }

    private void RefreshCursorCore()
    {
        if (_disposed || _overlays.Count == 0) return;
        var pt = _appState.CursorOverlay.AgentCursorPoint;
        var clickTick = _appState.CursorOverlay.AgentCursorClickTick;
        foreach (var ov in _overlays)
        {
            ov.UpdateCursor(pt, clickTick);
            ov.UpdateVisibility();
        }
    }

    private bool IsStatusWidgetActive()
    {
        return _appState.Phase is JarvisPhase.Listening or JarvisPhase.Thinking or JarvisPhase.Acting or JarvisPhase.Confirming
               || _appState.IsScreenRecording
               || (_appState.ScreenRecordingCountdown ?? 0) > 0
               || _appState.CanUndoLastTask
               || _guide.IsActive;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _appState.PropertyChanged -= OnAppStatePropertyChanged;
        _appState.DrawingsChanged -= OnDrawingsChanged;
        _appState.CursorOverlay.PropertyChanged -= OnCursorPropertyChanged;
        _guide.StateChanged -= OnGuideStateChanged;

        if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            void Cleanup()
            {
                _fgWatchTimer.Stop();
                _replyCard.Stop();
                _replyWindow.DpiChangedCallback = null;
                try { _replyWindow.Close(); } catch { }
                foreach (var ov in _overlays) ov.Dispose();
                _overlays.Clear();
            }
            if (_dispatcher.CheckAccess()) Cleanup();
            else _dispatcher.BeginInvoke(Cleanup);
        }
    }

    // MARK: - Per-Monitor Overlay Window

    private sealed class OverlayWindow : Wpf.Window
    {
        public Action? DpiChangedCallback { get; set; }

        protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            DpiChangedCallback?.Invoke();
        }
    }

    private sealed class MonitorOverlay : IDisposable
    {
        public Wpf.Window Window => _window;
        public ScreenDipInfo Screen { get; }

        private readonly OverlayWindow _window;
        private readonly Func<bool> _getStealth;

        private readonly WpfControls.Canvas _drawingsCanvas;
        private readonly WpfControls.Canvas _guideCanvas;
        private readonly WpfControls.Canvas _spotlightCanvas;
        private readonly WpfControls.Canvas _cursorCanvas;

        private readonly WpfControls.Grid _cursorRoot;
        private readonly WpfShapes.Ellipse _cursorRipple;
        private readonly WpfMedia.ScaleTransform _cursorRippleScale;
        private int _lastClickTick;

        private readonly HashSet<Guid> _animatedDrawingIds = [];
        private readonly WpfThreading.DispatcherTimer _hideTimer;

        private bool _hasDrawings;
        private bool _hasGuide;
        private bool _hasSpotlight;
        private bool _hasCursor;
        private bool _disposed;

        public MonitorOverlay(ScreenDipInfo screen, Func<bool> getStealth, WpfThreading.Dispatcher dispatcher)
        {
            Screen = screen;
            _getStealth = getStealth;
            _window = new OverlayWindow
            {
                Title = "Benson HUD",
                Left = screen.DipBounds.X,
                Top = screen.DipBounds.Y,
                Width = Math.Max(1, screen.DipBounds.Width),
                Height = Math.Max(1, screen.DipBounds.Height),
                AllowsTransparency = true,
                WindowStyle = Wpf.WindowStyle.None,
                Background = WpfHelpers.TransparentBrush,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = Wpf.ResizeMode.NoResize,
                Focusable = false,
                IsHitTestVisible = false
            };
            _window.DpiChangedCallback = () =>
            {
                if (!_disposed)
                    WpfHelpers.SetStealthExcludeFromCapture(_window, _getStealth());
            };

            WpfHelpers.ApplyOverlayWindowStyles(Window, clickThrough: true, noActivate: true);
            WpfHelpers.SetStealthExcludeFromCapture(Window, _getStealth());

            var root = new WpfControls.Grid
            {
                IsHitTestVisible = false,
                ClipToBounds = true
            };

            _drawingsCanvas = new WpfControls.Canvas { IsHitTestVisible = false };
            _guideCanvas = new WpfControls.Canvas { IsHitTestVisible = false };
            _spotlightCanvas = new WpfControls.Canvas { IsHitTestVisible = false };
            _cursorCanvas = new WpfControls.Canvas { IsHitTestVisible = false };

            (_cursorRoot, _cursorRipple, _cursorRippleScale) = BuildCursorVisual();
            _cursorRoot.Visibility = Wpf.Visibility.Collapsed;
            _cursorCanvas.Children.Add(_cursorRoot);

            root.Children.Add(_drawingsCanvas);
            root.Children.Add(_guideCanvas);
            root.Children.Add(_spotlightCanvas);
            root.Children.Add(_cursorCanvas);
            Window.Content = root;

            _hideTimer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(360)
            };
            _hideTimer.Tick += (_, _) =>
            {
                _hideTimer.Stop();
                if (_disposed || NeedsVisibility) return;
                if (Window.IsVisible) Window.Hide();
            };

            WpfHelpers.EnsureWindowHandle(Window);
            WpfHelpers.SetWindowPhysicalBounds(Window, screen.PhysicalBounds);
        }

        private bool NeedsVisibility => _hasDrawings || _hasGuide || _hasSpotlight || _hasCursor;

        public void UpdateVisibility()
        {
            if (_disposed) return;
            if (NeedsVisibility)
            {
                _hideTimer.Stop();
                if (!Window.IsVisible)
                {
                    WpfHelpers.SetWindowPhysicalBounds(Window, Screen.PhysicalBounds);
                    Window.Show();
                    WpfHelpers.SetStealthExcludeFromCapture(Window, _getStealth());
                    Window.Topmost = true;
                }
            }
            else if (Window.IsVisible && !_hideTimer.IsEnabled)
            {
                _hideTimer.Start();
            }
        }

        public void UpdateDrawings(IReadOnlyList<HUDDrawing> drawings)
        {
            _drawingsCanvas.Children.Clear();
            double scale = Screen.DpiScale;
            var expanded = Screen.PhysicalBounds.InsetBy(-80 * scale, -80 * scale);
            var activeIds = new HashSet<Guid>();
            bool any = false;

            foreach (var item in drawings)
            {
                if (!expanded.Contains(item.X, item.Y)) continue;
                any = true;
                activeIds.Add(item.Id);
                bool isNew = _animatedDrawingIds.Add(item.Id);

                var localStart = Screen.ToLocalDip(item.X, item.Y);
                double sx = localStart.X;
                double sy = localStart.Y;
                double itemW = item.Width / scale;
                double itemH = item.Height / scale;
                var color = WpfHelpers.ParseHudColor(item.ColorHex, item.Kind);
                var brush = WpfHelpers.BrushOf(color);
                int seed = item.Id.GetHashCode();

                var container = new WpfControls.Canvas { IsHitTestVisible = false };
                switch (item.Kind)
                {
                    case HUDDrawingKind.Circle:
                    case HUDDrawingKind.Ripple:
                    {
                        double w = Math.Max(32, itemW);
                        double h = Math.Max(32, itemH);
                        var path = new WpfShapes.Path
                        {
                            Data = BuildHandDrawnCircle(w, h, seed),
                            Stroke = brush,
                            StrokeThickness = 1.8,
                            StrokeStartLineCap = WpfMedia.PenLineCap.Round,
                            StrokeEndLineCap = WpfMedia.PenLineCap.Round,
                            StrokeLineJoin = WpfMedia.PenLineJoin.Round,
                            Effect = WpfHelpers.MakeShadow(blurRadius: 3, shadowDepth: 1, opacity: 0.28)
                        };
                        WpfControls.Canvas.SetLeft(path, sx - w * 0.5);
                        WpfControls.Canvas.SetTop(path, sy - h * 0.5);
                        container.Children.Add(path);

                        if (!string.IsNullOrWhiteSpace(item.Label))
                            AddCalloutChip(container, item.Label!, color, sx, Math.Max(30, sy - h * 0.5 - 24));
                        break;
                    }
                    case HUDDrawingKind.Box:
                    {
                        double w = Math.Clamp(Math.Max(28, itemW), 28, Math.Max(28, Screen.DipBounds.Width));
                        double h = Math.Clamp(Math.Max(22, itemH), 22, Math.Max(22, Screen.DipBounds.Height));
                        double bx = Math.Clamp(sx, 0, Math.Max(0, Screen.DipBounds.Width - w));
                        double by = Math.Clamp(sy, 0, Math.Max(0, Screen.DipBounds.Height - h));
                        var fill = new WpfControls.Border
                        {
                            Width = w,
                            Height = h,
                            CornerRadius = new Wpf.CornerRadius(8),
                            Background = WpfHelpers.BrushOf(color, 0.06)
                        };
                        WpfControls.Canvas.SetLeft(fill, bx);
                        WpfControls.Canvas.SetTop(fill, by);
                        container.Children.Add(fill);

                        var path = new WpfShapes.Path
                        {
                            Data = BuildHandDrawnBox(w, h, seed),
                            Stroke = brush,
                            StrokeThickness = 1.8,
                            StrokeStartLineCap = WpfMedia.PenLineCap.Round,
                            StrokeEndLineCap = WpfMedia.PenLineCap.Round,
                            StrokeLineJoin = WpfMedia.PenLineJoin.Round,
                            Effect = WpfHelpers.MakeShadow(blurRadius: 3, shadowDepth: 1, opacity: 0.28)
                        };
                        WpfControls.Canvas.SetLeft(path, bx);
                        WpfControls.Canvas.SetTop(path, by);
                        container.Children.Add(path);

                        if (!string.IsNullOrWhiteSpace(item.Label))
                            AddCalloutChip(container, item.Label!, color, bx + w * 0.5, Math.Max(30, by - 22));
                        break;
                    }
                    case HUDDrawingKind.Highlight:
                    {
                        double w = Math.Clamp(Math.Max(36, itemW), 36, Math.Max(36, Screen.DipBounds.Width));
                        double h = Math.Clamp(Math.Max(20, itemH), 20, Math.Max(20, Screen.DipBounds.Height));
                        double hx = Math.Clamp(sx, 0, Math.Max(0, Screen.DipBounds.Width - w));
                        double hy = Math.Clamp(sy, 0, Math.Max(0, Screen.DipBounds.Height - h));
                        var cap = WpfHelpers.MakeRoundedBorder(
                            cornerRadius: h * 0.5,
                            background: WpfHelpers.BrushOf(color, 0.26),
                            borderBrush: WpfHelpers.BrushOf(color, 0.48),
                            borderThickness: 1.0);
                        cap.Width = w;
                        cap.Height = h;
                        WpfControls.Canvas.SetLeft(cap, hx);
                        WpfControls.Canvas.SetTop(cap, hy);
                        container.Children.Add(cap);
                        break;
                    }
                    case HUDDrawingKind.Arrow:
                    {
                        var localEnd = Screen.ToLocalDip(item.EndX ?? (item.X + 70 * scale), item.EndY ?? (item.Y + 45 * scale));
                        double ex = localEnd.X;
                        double ey = localEnd.Y;
                        var path = new WpfShapes.Path
                        {
                            Data = BuildHandDrawnArrow(sx, sy, ex, ey, seed),
                            Stroke = brush,
                            StrokeThickness = 1.8,
                            StrokeStartLineCap = WpfMedia.PenLineCap.Round,
                            StrokeEndLineCap = WpfMedia.PenLineCap.Round,
                            StrokeLineJoin = WpfMedia.PenLineJoin.Round,
                            Effect = WpfHelpers.MakeShadow(blurRadius: 3, shadowDepth: 1, opacity: 0.28)
                        };
                        container.Children.Add(path);

                        if (!string.IsNullOrWhiteSpace(item.Label))
                            AddCalloutChip(container, item.Label!, color, sx, Math.Max(30, sy - 24));
                        break;
                    }
                    case HUDDrawingKind.Line:
                    {
                        var localEnd = Screen.ToLocalDip(item.EndX ?? (item.X + 90 * scale), item.EndY ?? item.Y);
                        double ex = localEnd.X;
                        double ey = localEnd.Y;
                        var path = new WpfShapes.Path
                        {
                            Data = BuildHandDrawnLine(sx, sy, ex, ey, seed),
                            Stroke = brush,
                            StrokeThickness = 1.8,
                            StrokeStartLineCap = WpfMedia.PenLineCap.Round,
                            StrokeEndLineCap = WpfMedia.PenLineCap.Round,
                            StrokeLineJoin = WpfMedia.PenLineJoin.Round,
                            Effect = WpfHelpers.MakeShadow(blurRadius: 3, shadowDepth: 1, opacity: 0.28)
                        };
                        container.Children.Add(path);
                        break;
                    }
                    case HUDDrawingKind.Label:
                    {
                        if (!string.IsNullOrWhiteSpace(item.Label))
                            AddCalloutChip(container, item.Label!, color, sx, sy);
                        break;
                    }
                }

                if (isNew)
                {
                    container.Opacity = 0;
                    container.BeginAnimation(Wpf.UIElement.OpacityProperty,
                        new WpfAnim.DoubleAnimation(0, 1, new Wpf.Duration(TimeSpan.FromMilliseconds(240)))
                        {
                            EasingFunction = new WpfAnim.CubicEase { EasingMode = WpfAnim.EasingMode.EaseOut }
                        });
                }

                _drawingsCanvas.Children.Add(container);
            }

            _animatedDrawingIds.IntersectWith(activeIds);
            _hasDrawings = any;
        }

        public void UpdateGuideStep(GuideStepItem? step, string progressLabel)
        {
            _guideCanvas.Children.Clear();
            double scale = Screen.DpiScale;
            if (step is null || !Screen.PhysicalBounds.InsetBy(-80 * scale, -80 * scale).Contains(step.Center))
            {
                _hasGuide = false;
                return;
            }
            _hasGuide = true;

            var localRect = Screen.ToLocalDipRect(step.Rect);
            double lw = Math.Max(44, localRect.Width);
            double lh = Math.Max(36, localRect.Height);
            double lx = localRect.X;
            double ly = localRect.Y;
            double midX = lx + lw * 0.5;
            double midY = ly + lh * 0.5;
            double ringW = lw + 18;
            double ringH = lh + 16;

            var skyBlue = WpfMedia.Color.FromRgb(99, 179, 255);
            var skyBrush = WpfHelpers.BrushOf(skyBlue);
            int seed = step.Id.GetHashCode();

            var ringScale = new WpfMedia.ScaleTransform(1.0, 1.0);
            var ring = new WpfShapes.Path
            {
                Data = BuildHandDrawnCircle(ringW, ringH, seed),
                Width = ringW,
                Height = ringH,
                Stroke = skyBrush,
                StrokeThickness = 2.2,
                StrokeStartLineCap = WpfMedia.PenLineCap.Round,
                StrokeEndLineCap = WpfMedia.PenLineCap.Round,
                RenderTransformOrigin = new Wpf.Point(0.5, 0.5),
                RenderTransform = ringScale
            };
            WpfControls.Canvas.SetLeft(ring, midX - ringW * 0.5);
            WpfControls.Canvas.SetTop(ring, midY - ringH * 0.5);

            var ease = new WpfAnim.SineEase { EasingMode = WpfAnim.EasingMode.EaseInOut };
            var dur = new Wpf.Duration(TimeSpan.FromSeconds(1.05));
            ring.BeginAnimation(Wpf.UIElement.OpacityProperty, new WpfAnim.DoubleAnimation(0.95, 0.55, dur) { AutoReverse = true, RepeatBehavior = WpfAnim.RepeatBehavior.Forever, EasingFunction = ease });
            ringScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleXProperty, new WpfAnim.DoubleAnimation(0.99, 1.08, dur) { AutoReverse = true, RepeatBehavior = WpfAnim.RepeatBehavior.Forever, EasingFunction = ease });
            ringScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleYProperty, new WpfAnim.DoubleAnimation(0.99, 1.08, dur) { AutoReverse = true, RepeatBehavior = WpfAnim.RepeatBehavior.Forever, EasingFunction = ease });
            _guideCanvas.Children.Add(ring);

            bool badgeAbove = ly > 96;
            double badgeY = badgeAbove ? Math.Max(38, ly - 46) : Math.Min(Screen.DipBounds.Height - 46, ly + lh + 46);
            double arrowStartY = badgeAbove ? badgeY + 18 : badgeY - 18;
            double arrowEndY = badgeAbove ? ly - 8 : ly + lh + 8;

            var arrow = new WpfShapes.Path
            {
                Data = BuildHandDrawnArrow(midX, arrowStartY, midX, arrowEndY, seed ^ 0x5A),
                Stroke = skyBrush,
                StrokeThickness = 2.0,
                StrokeStartLineCap = WpfMedia.PenLineCap.Round,
                StrokeEndLineCap = WpfMedia.PenLineCap.Round
            };
            _guideCanvas.Children.Add(arrow);

            var row = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Horizontal };
            row.Children.Add(new WpfControls.TextBlock
            {
                Text = progressLabel,
                FontFamily = WpfHelpers.DisplayFont,
                FontSize = 12,
                FontWeight = Wpf.FontWeights.Bold,
                Foreground = skyBrush,
                VerticalAlignment = Wpf.VerticalAlignment.Center
            });
            row.Children.Add(new WpfControls.TextBlock
            {
                Text = "\u00B7",
                FontFamily = WpfHelpers.UiFont,
                FontSize = 12,
                FontWeight = Wpf.FontWeights.Bold,
                Foreground = WpfHelpers.HexBrush("#73FFFFFF"),
                Margin = new Wpf.Thickness(6, 0, 6, 0),
                VerticalAlignment = Wpf.VerticalAlignment.Center
            });
            row.Children.Add(new WpfControls.TextBlock
            {
                Text = step.Label,
                FontFamily = WpfHelpers.UiFont,
                FontSize = 13,
                FontWeight = Wpf.FontWeights.Medium,
                Foreground = WpfHelpers.WhiteBrush,
                TextWrapping = Wpf.TextWrapping.Wrap,
                MaxWidth = 260,
                MaxHeight = 40,
                TextTrimming = Wpf.TextTrimming.CharacterEllipsis
            });

            var badge = WpfHelpers.MakeRoundedBorder(
                child: row,
                cornerRadius: 14,
                background: WpfHelpers.BlackBrush,
                padding: new Wpf.Thickness(13, 7, 13, 7),
                effect: WpfHelpers.MakeShadow(blurRadius: 12, shadowDepth: 4, opacity: 0.32));
            badge.Measure(new Wpf.Size(340, 80));
            double bx = Math.Clamp(midX, 130, Math.Max(130, Screen.DipBounds.Width - 130));
            WpfControls.Canvas.SetLeft(badge, bx - badge.DesiredSize.Width * 0.5);
            WpfControls.Canvas.SetTop(badge, badgeY - badge.DesiredSize.Height * 0.5);
            _guideCanvas.Children.Add(badge);
        }

        public void UpdateSpotlight(PendingConfirmation? pending)
        {
            _spotlightCanvas.Children.Clear();
            double scale = Screen.DpiScale;
            if (pending?.TargetRect is not { } tr || !Screen.PhysicalBounds.InsetBy(-40 * scale, -40 * scale).Intersects(tr))
            {
                _hasSpotlight = false;
                return;
            }
            _hasSpotlight = true;

            var amber = WpfMedia.Color.FromRgb(255, 179, 64);
            var local = Screen.ToLocalDipRect(tr);
            double bx = local.X - 6;
            double by = local.Y - 6;
            double bw = Math.Max(36, local.Width + 12);
            double bh = Math.Max(28, local.Height + 12);

            var fillRect = WpfHelpers.MakeRoundedBorder(
                cornerRadius: 10,
                background: WpfHelpers.BrushOf(amber, 0.10));
            fillRect.Width = bw;
            fillRect.Height = bh;
            WpfControls.Canvas.SetLeft(fillRect, bx);
            WpfControls.Canvas.SetTop(fillRect, by);

            var boxScale = new WpfMedia.ScaleTransform(1.0, 1.0);
            var strokeRect = WpfHelpers.MakeRoundedBorder(
                cornerRadius: 10,
                borderBrush: WpfHelpers.BrushOf(amber, 0.92),
                borderThickness: 2.4,
                effect: WpfHelpers.MakeShadow(blurRadius: 10, shadowDepth: 0, opacity: 0.45, color: amber));
            strokeRect.Width = bw;
            strokeRect.Height = bh;
            strokeRect.RenderTransformOrigin = new Wpf.Point(0.5, 0.5);
            strokeRect.RenderTransform = boxScale;
            WpfControls.Canvas.SetLeft(strokeRect, bx);
            WpfControls.Canvas.SetTop(strokeRect, by);

            var ease = new WpfAnim.SineEase { EasingMode = WpfAnim.EasingMode.EaseInOut };
            var dur = new Wpf.Duration(TimeSpan.FromSeconds(0.85));
            strokeRect.BeginAnimation(Wpf.UIElement.OpacityProperty, new WpfAnim.DoubleAnimation(0.62, 0.98, dur) { AutoReverse = true, RepeatBehavior = WpfAnim.RepeatBehavior.Forever, EasingFunction = ease });
            boxScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleXProperty, new WpfAnim.DoubleAnimation(0.995, 1.02, dur) { AutoReverse = true, RepeatBehavior = WpfAnim.RepeatBehavior.Forever, EasingFunction = ease });
            boxScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleYProperty, new WpfAnim.DoubleAnimation(0.995, 1.02, dur) { AutoReverse = true, RepeatBehavior = WpfAnim.RepeatBehavior.Forever, EasingFunction = ease });

            _spotlightCanvas.Children.Add(fillRect);
            _spotlightCanvas.Children.Add(strokeRect);

            var badgeRow = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Horizontal };
            badgeRow.Children.Add(new WpfControls.TextBlock
            {
                Text = "\u26A0",
                FontFamily = WpfHelpers.UiFont,
                FontSize = 11,
                FontWeight = Wpf.FontWeights.Bold,
                Foreground = WpfHelpers.BrushOf(amber),
                Margin = new Wpf.Thickness(0, 0, 6, 0),
                VerticalAlignment = Wpf.VerticalAlignment.Center
            });
            badgeRow.Children.Add(new WpfControls.TextBlock
            {
                Text = pending.Summary,
                FontFamily = WpfHelpers.UiFont,
                FontSize = 12,
                FontWeight = Wpf.FontWeights.SemiBold,
                Foreground = WpfHelpers.BrushOf(amber),
                MaxWidth = 280,
                TextTrimming = Wpf.TextTrimming.CharacterEllipsis
            });
            var badge = WpfHelpers.MakeRoundedBorder(
                child: badgeRow,
                cornerRadius: 12,
                background: WpfHelpers.BlackBrush,
                padding: new Wpf.Thickness(11, 5.5, 11, 5.5),
                effect: WpfHelpers.MakeShadow(blurRadius: 10, shadowDepth: 4, opacity: 0.32));
            badge.Measure(new Wpf.Size(340, 50));
            double midX = Math.Clamp(bx + bw * 0.5, badge.DesiredSize.Width * 0.5 + 8, Math.Max(badge.DesiredSize.Width * 0.5 + 8, Screen.DipBounds.Width - badge.DesiredSize.Width * 0.5 - 8));
            double badgeY = Math.Max(26, by - 20);
            WpfControls.Canvas.SetLeft(badge, midX - badge.DesiredSize.Width * 0.5);
            WpfControls.Canvas.SetTop(badge, badgeY - badge.DesiredSize.Height * 0.5);
            _spotlightCanvas.Children.Add(badge);
        }

        public void UpdateCursor(PointD? globalCursor, int clickTick)
        {
            if (globalCursor is not { } pt || !Screen.PhysicalBounds.Contains(pt))
            {
                _hasCursor = false;
                if (_cursorRoot.Visibility != Wpf.Visibility.Collapsed)
                    _cursorRoot.Visibility = Wpf.Visibility.Collapsed;
                _lastClickTick = clickTick;
                return;
            }

            _hasCursor = true;
            if (_cursorRoot.Visibility != Wpf.Visibility.Visible)
                _cursorRoot.Visibility = Wpf.Visibility.Visible;

            var local = Screen.ToLocalDip(pt.X, pt.Y);
            WpfControls.Canvas.SetLeft(_cursorRoot, local.X);
            WpfControls.Canvas.SetTop(_cursorRoot, local.Y);

            if (clickTick != _lastClickTick && clickTick > 0)
            {
                _lastClickTick = clickTick;
                FireClickRipple();
            }
        }

        private void FireClickRipple()
        {
            var dur = new Wpf.Duration(TimeSpan.FromSeconds(0.34));
            var ease = new WpfAnim.CubicEase { EasingMode = WpfAnim.EasingMode.EaseOut };
            _cursorRippleScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleXProperty, new WpfAnim.DoubleAnimation(0.20, 1.40, dur) { EasingFunction = ease });
            _cursorRippleScale.BeginAnimation(WpfMedia.ScaleTransform.ScaleYProperty, new WpfAnim.DoubleAnimation(0.20, 1.40, dur) { EasingFunction = ease });
            _cursorRipple.BeginAnimation(Wpf.UIElement.OpacityProperty, new WpfAnim.DoubleAnimation(0.90, 0.0, dur) { EasingFunction = ease });
        }

        private static void AddCalloutChip(WpfControls.Canvas canvas, string text, WpfMedia.Color accent, double centerX, double centerY)
        {
            var row = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Horizontal };
            row.Children.Add(new WpfShapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = WpfHelpers.BrushOf(accent),
                Margin = new Wpf.Thickness(0, 0, 6, 0),
                VerticalAlignment = Wpf.VerticalAlignment.Center
            });
            row.Children.Add(new WpfControls.TextBlock
            {
                Text = text,
                FontFamily = WpfHelpers.UiFont,
                FontSize = 12.5,
                FontWeight = Wpf.FontWeights.SemiBold,
                Foreground = WpfHelpers.BrushOf(accent),
                TextWrapping = Wpf.TextWrapping.Wrap,
                MaxWidth = 240,
                MaxHeight = 38,
                TextTrimming = Wpf.TextTrimming.CharacterEllipsis
            });
            var chip = WpfHelpers.MakeRoundedBorder(
                child: row,
                cornerRadius: 12,
                background: WpfHelpers.BlackBrush,
                padding: new Wpf.Thickness(11, 6, 11, 6),
                effect: WpfHelpers.MakeShadow(blurRadius: 10, shadowDepth: 4, opacity: 0.30));
            chip.Measure(new Wpf.Size(280, 60));
            WpfControls.Canvas.SetLeft(chip, centerX - chip.DesiredSize.Width * 0.5);
            WpfControls.Canvas.SetTop(chip, centerY - chip.DesiredSize.Height * 0.5);
            canvas.Children.Add(chip);
        }

        private static (WpfControls.Grid, WpfShapes.Ellipse, WpfMedia.ScaleTransform) BuildCursorVisual()
        {
            var root = new WpfControls.Grid
            {
                Width = 1,
                Height = 1,
                IsHitTestVisible = false
            };

            var aura = new WpfShapes.Ellipse
            {
                Width = 30,
                Height = 30,
                Fill = WpfHelpers.RgbF(0.28, 0.78, 1.0, 0.32) is var ac ? WpfHelpers.BrushOf(ac) : WpfHelpers.AccentBlueTintBrush,
                Margin = new Wpf.Thickness(-6, -4, 0, 0),
                HorizontalAlignment = Wpf.HorizontalAlignment.Left,
                VerticalAlignment = Wpf.VerticalAlignment.Top,
                Effect = WpfHelpers.Freeze(new WpfEffects.BlurEffect { Radius = 10, RenderingBias = WpfEffects.RenderingBias.Performance })
            };

            var rippleScale = new WpfMedia.ScaleTransform(0.25, 0.25);
            var ripple = new WpfShapes.Ellipse
            {
                Width = 30,
                Height = 30,
                Stroke = WpfHelpers.RgbF(0.36, 0.82, 1.0) is var rc ? WpfHelpers.BrushOf(rc) : WpfHelpers.AccentBlueBrush,
                StrokeThickness = 2.2,
                Opacity = 0,
                Margin = new Wpf.Thickness(-15, -15, 0, 0),
                HorizontalAlignment = Wpf.HorizontalAlignment.Left,
                VerticalAlignment = Wpf.VerticalAlignment.Top,
                RenderTransformOrigin = new Wpf.Point(0.5, 0.5),
                RenderTransform = rippleScale
            };

            // Skydive cursor arrow (scaled 20×25 -> 21×26)
            const double sx = 21.0 / 20.0;
            const double sy = 26.0 / 25.0;
            var fig = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(0.5 * sx, 0.5 * sy), IsClosed = true };
            fig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(0.5 * sx, 20.0 * sy), true));
            fig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(5.6 * sx, 15.2 * sy), true));
            fig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(9.2 * sx, 23.2 * sy), true));
            fig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(12.2 * sx, 21.8 * sy), true));
            fig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(8.6 * sx, 14.0 * sy), true));
            fig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(15.4 * sx, 14.0 * sy), true));
            var geom = WpfHelpers.Freeze(new WpfMedia.PathGeometry([fig]));

            var arrowGrad = new WpfMedia.LinearGradientBrush(
                WpfHelpers.RgbF(0.34, 0.80, 1.0),
                WpfHelpers.RgbF(0.14, 0.52, 0.98),
                new Wpf.Point(0, 0),
                new Wpf.Point(1, 1));
            WpfHelpers.Freeze(arrowGrad);

            var arrow = new WpfShapes.Path
            {
                Data = geom,
                Fill = arrowGrad,
                Stroke = WpfHelpers.WhiteBrush,
                StrokeThickness = 1.8,
                StrokeLineJoin = WpfMedia.PenLineJoin.Round,
                HorizontalAlignment = Wpf.HorizontalAlignment.Left,
                VerticalAlignment = Wpf.VerticalAlignment.Top,
                Effect = WpfHelpers.MakeShadow(blurRadius: 6, shadowDepth: 2, opacity: 0.42)
            };

            root.Children.Add(aura);
            root.Children.Add(ripple);
            root.Children.Add(arrow);
            return (root, ripple, rippleScale);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _hideTimer.Stop();
            _window.DpiChangedCallback = null;
            try { Window.Close(); } catch { }
        }
    }

    // MARK: - Adaptive Typewriter Reply Card (~200 chars/sec)

    private sealed class TypewriterReplyCard
    {
        public WpfControls.Border Root { get; }

        private readonly WpfControls.TextBlock _hiddenHeader;
        private readonly WpfControls.TextBlock _hiddenBody;
        private readonly WpfControls.TextBlock _hiddenSingle;
        private readonly WpfControls.TextBlock _visibleHeader;
        private readonly WpfControls.TextBlock _visibleBody;
        private readonly WpfControls.TextBlock _visibleSingle;
        private readonly WpfControls.StackPanel _hiddenStructured;
        private readonly WpfControls.StackPanel _visibleStructured;
        private readonly WpfControls.ScrollViewer _scrollViewer;
        private readonly WpfControls.Border _actionsPill;
        private readonly WpfControls.Button _copyBtn;
        private readonly WpfControls.Button _dismissBtn;
        private readonly WpfThreading.DispatcherTimer _timer;
        private readonly WpfThreading.DispatcherTimer _copyFeedbackTimer;

        private string _fullText = string.Empty;
        private bool _useLight;
        private bool _hasHeader;
        private int _revealed;

        public TypewriterReplyCard(WpfThreading.Dispatcher dispatcher, Action<bool> onHoverChanged, Action onDismiss)
        {
            (_hiddenStructured, _hiddenHeader, _hiddenBody, _hiddenSingle) = BuildTextGroup(hidden: true);
            (_visibleStructured, _visibleHeader, _visibleBody, _visibleSingle) = BuildTextGroup(hidden: false);

            var hiddenWrap = new WpfControls.Grid { Visibility = Wpf.Visibility.Hidden };
            hiddenWrap.Children.Add(_hiddenStructured);
            hiddenWrap.Children.Add(_hiddenSingle);

            var visibleWrap = new WpfControls.Grid();
            visibleWrap.Children.Add(_visibleStructured);
            visibleWrap.Children.Add(_visibleSingle);

            var overlay = new WpfControls.Grid();
            overlay.Children.Add(hiddenWrap);
            overlay.Children.Add(visibleWrap);

            _scrollViewer = new WpfControls.ScrollViewer
            {
                Content = overlay,
                MaxHeight = 280,
                VerticalScrollBarVisibility = WpfControls.ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = WpfControls.ScrollBarVisibility.Disabled,
                PanningMode = WpfControls.PanningMode.VerticalOnly,
                CanContentScroll = false,
                Focusable = false
            };

            _copyFeedbackTimer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(1200)
            };
            _copyFeedbackTimer.Tick += (_, _) =>
            {
                _copyFeedbackTimer.Stop();
                if (_copyBtn is not null) _copyBtn.Content = "Copy";
            };

            _copyBtn = WpfHelpers.MakeModernButton(
                content: "Copy",
                onClick: () =>
                {
                    if (string.IsNullOrEmpty(_fullText)) return;
                    try
                    {
                        Wpf.Clipboard.SetText(_fullText);
                        _copyBtn.Content = "\u2713";
                        _copyFeedbackTimer.Stop();
                        _copyFeedbackTimer.Start();
                    }
                    catch { }
                },
                cornerRadius: 8,
                padding: new Wpf.Thickness(6, 2, 6, 2),
                background: WpfHelpers.TransparentBrush,
                hoverBackground: WpfHelpers.HexBrush("#26FFFFFF"),
                foreground: WpfHelpers.HexBrush("#E6FFFFFF"),
                borderBrush: WpfHelpers.TransparentBrush,
                borderThickness: 0,
                fontSize: 10.5,
                toolTip: "Copy reply",
                focusable: false);

            _dismissBtn = WpfHelpers.MakeModernButton(
                content: "\u00D7",
                onClick: onDismiss,
                cornerRadius: 8,
                padding: new Wpf.Thickness(5.5, 1, 5.5, 1),
                background: WpfHelpers.TransparentBrush,
                hoverBackground: WpfHelpers.HexBrush("#26FFFFFF"),
                foreground: WpfHelpers.HexBrush("#E6FFFFFF"),
                borderBrush: WpfHelpers.TransparentBrush,
                borderThickness: 0,
                fontSize: 12.5,
                toolTip: "Dismiss",
                focusable: false);
            _dismissBtn.Margin = new Wpf.Thickness(2, 0, 0, 0);

            var actionsRow = new WpfControls.StackPanel
            {
                Orientation = WpfControls.Orientation.Horizontal,
                VerticalAlignment = Wpf.VerticalAlignment.Center
            };
            actionsRow.Children.Add(_copyBtn);
            actionsRow.Children.Add(_dismissBtn);

            _actionsPill = new WpfControls.Border
            {
                CornerRadius = new Wpf.CornerRadius(10),
                Background = WpfHelpers.HexBrush("#E01A1D24"),
                BorderBrush = WpfHelpers.HexBrush("#24FFFFFF"),
                BorderThickness = new Wpf.Thickness(0.75),
                Padding = new Wpf.Thickness(3, 1.5, 3, 1.5),
                HorizontalAlignment = Wpf.HorizontalAlignment.Right,
                VerticalAlignment = Wpf.VerticalAlignment.Top,
                Margin = new Wpf.Thickness(0, -4, -4, 0),
                Visibility = Wpf.Visibility.Collapsed,
                Child = actionsRow
            };

            var hostGrid = new WpfControls.Grid();
            hostGrid.Children.Add(_scrollViewer);
            hostGrid.Children.Add(_actionsPill);

            Root = WpfHelpers.MakeRoundedBorder(
                child: hostGrid,
                cornerRadius: 18,
                background: WpfHelpers.HexBrush("#F20A0A0D"),
                borderBrush: WpfHelpers.HexBrush("#16FFFFFF"),
                borderThickness: 0.85,
                padding: new Wpf.Thickness(16, 12, 16, 12),
                effect: WpfHelpers.MakeShadow(blurRadius: 16, shadowDepth: 6, opacity: 0.34));
            Root.MaxWidth = MaxReplyCardWidth;
            Root.MaxHeight = MaxReplyCardHeight;
            Root.MouseEnter += (_, _) =>
            {
                _actionsPill.Visibility = Wpf.Visibility.Visible;
                onHoverChanged(true);
            };
            Root.MouseLeave += (_, _) =>
            {
                _actionsPill.Visibility = Wpf.Visibility.Collapsed;
                onHoverChanged(false);
            };

            _timer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Render, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(10)
            };
            _timer.Tick += (_, _) =>
            {
                if (_revealed >= _fullText.Length)
                {
                    _timer.Stop();
                    return;
                }
                _revealed = Math.Min(_fullText.Length, _revealed + 2);
                ApplyVisibleSlice();
                if (_revealed >= _fullText.Length)
                    _timer.Stop();
            };
        }

        public void SetText(string fullText, bool useLightSurface, bool isStreaming)
        {
            string prevText = _fullText;
            bool textChanged = !string.Equals(fullText, prevText, StringComparison.Ordinal);
            bool surfaceChanged = useLightSurface != _useLight;
            if (!textChanged && !surfaceChanged)
            {
                if (isStreaming && _revealed < fullText.Length)
                {
                    _timer.Stop();
                    _revealed = fullText.Length;
                    ApplyVisibleSlice();
                }
                return;
            }

            _fullText = fullText;
            _useLight = useLightSurface;

            var headerBrush = useLightSurface ? WpfHelpers.HexBrush("#FF006BD9") : WpfHelpers.HexBrush("#FF63B3FF");
            var bodyBrush = useLightSurface ? WpfHelpers.HexBrush("#FF0F1217") : WpfHelpers.WhiteBrush;
            Root.Background = useLightSurface ? WpfHelpers.HexBrush("#FFFAFAFC") : WpfHelpers.HexBrush("#F20A0A0D");
            Root.BorderBrush = useLightSurface ? WpfHelpers.HexBrush("#1F000000") : WpfHelpers.HexBrush("#16FFFFFF");
            Root.Effect = WpfHelpers.MakeShadow(blurRadius: 16, shadowDepth: 6, opacity: useLightSurface ? 0.42 : 0.34);

            _actionsPill.Background = useLightSurface ? WpfHelpers.HexBrush("#EBFFFFFF") : WpfHelpers.HexBrush("#E01A1D24");
            _actionsPill.BorderBrush = useLightSurface ? WpfHelpers.HexBrush("#24000000") : WpfHelpers.HexBrush("#24FFFFFF");
            var actionFg = useLightSurface ? WpfHelpers.HexBrush("#FF1F2329") : WpfHelpers.HexBrush("#E6FFFFFF");
            _copyBtn.Foreground = actionFg;
            _dismissBtn.Foreground = actionFg;

            _visibleHeader.Foreground = headerBrush;
            _visibleBody.Foreground = bodyBrush;
            _visibleSingle.Foreground = bodyBrush;

            bool compact = fullText.Length <= 44 && !fullText.Contains('\n');
            Root.CornerRadius = new Wpf.CornerRadius(compact ? 20 : 18);
            Root.Padding = compact ? new Wpf.Thickness(14, 8.5, 14, 8.5) : new Wpf.Thickness(16, 12, 16, 12);

            int nl = fullText.IndexOf('\n');
            _hasHeader = nl > 0 && nl < fullText.Length - 1;
            _hiddenStructured.Visibility = _visibleStructured.Visibility = _hasHeader ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            _hiddenSingle.Visibility = _visibleSingle.Visibility = _hasHeader ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;

            if (_hasHeader)
            {
                _hiddenHeader.Text = fullText[..nl];
                _hiddenBody.Text = fullText[(nl + 1)..];
            }
            else
            {
                _hiddenSingle.Text = fullText;
            }

            if (textChanged)
            {
                bool isContinuation = isStreaming ||
                    (!string.IsNullOrEmpty(prevText) &&
                     (fullText.StartsWith(prevText, StringComparison.Ordinal) ||
                      prevText.StartsWith(fullText, StringComparison.Ordinal)));

                if (isContinuation)
                {
                    _timer.Stop();
                    _revealed = fullText.Length;
                    ApplyVisibleSlice();
                    if (string.IsNullOrEmpty(prevText))
                    {
                        _scrollViewer.ScrollToTop();
                        Root.Opacity = 0;
                        Root.BeginAnimation(Wpf.UIElement.OpacityProperty,
                            new WpfAnim.DoubleAnimation(0, 1, new Wpf.Duration(TimeSpan.FromMilliseconds(160)))
                            {
                                EasingFunction = new WpfAnim.CubicEase { EasingMode = WpfAnim.EasingMode.EaseOut }
                            });
                    }
                    else if (isStreaming)
                    {
                        _scrollViewer.ScrollToEnd();
                    }
                }
                else
                {
                    _scrollViewer.ScrollToTop();
                    _revealed = Math.Min(fullText.Length, 2);
                    ApplyVisibleSlice();
                    Root.Opacity = 0;
                    Root.BeginAnimation(Wpf.UIElement.OpacityProperty,
                        new WpfAnim.DoubleAnimation(0, 1, new Wpf.Duration(TimeSpan.FromMilliseconds(180)))
                        {
                            EasingFunction = new WpfAnim.CubicEase { EasingMode = WpfAnim.EasingMode.EaseOut }
                        });
                    if (_revealed < fullText.Length) _timer.Start();
                    else _timer.Stop();
                }
            }
        }

        public void Stop()
        {
            _timer.Stop();
            _copyFeedbackTimer.Stop();
        }

        public void Reset()
        {
            Stop();
            _fullText = string.Empty;
            _revealed = 0;
            _actionsPill.Visibility = Wpf.Visibility.Collapsed;
            _copyBtn.Content = "Copy";
            _scrollViewer.ScrollToTop();
        }

        private void ApplyVisibleSlice()
        {
            string slice = _revealed >= _fullText.Length ? _fullText : _fullText[..Math.Max(1, _revealed)];
            if (_hasHeader)
            {
                int nl = slice.IndexOf('\n');
                if (nl < 0)
                {
                    _visibleHeader.Text = slice;
                    _visibleBody.Text = string.Empty;
                }
                else
                {
                    _visibleHeader.Text = slice[..nl];
                    _visibleBody.Text = slice[(nl + 1)..];
                }
            }
            else
            {
                _visibleSingle.Text = slice;
            }
        }

        private static (WpfControls.StackPanel, WpfControls.TextBlock, WpfControls.TextBlock, WpfControls.TextBlock) BuildTextGroup(bool hidden)
        {
            var header = new WpfControls.TextBlock
            {
                FontFamily = WpfHelpers.UiFont,
                FontSize = 13.5,
                FontWeight = Wpf.FontWeights.SemiBold,
                TextTrimming = Wpf.TextTrimming.CharacterEllipsis
            };
            var body = new WpfControls.TextBlock
            {
                FontFamily = WpfHelpers.UiFont,
                FontSize = 13.5,
                FontWeight = Wpf.FontWeights.Medium,
                LineHeight = 19.5,
                TextWrapping = Wpf.TextWrapping.Wrap,
                Margin = new Wpf.Thickness(0, 4, 0, 0)
            };
            var stack = new WpfControls.StackPanel { Orientation = WpfControls.Orientation.Vertical };
            stack.Children.Add(header);
            stack.Children.Add(body);

            var single = new WpfControls.TextBlock
            {
                FontFamily = WpfHelpers.UiFont,
                FontSize = 13.8,
                FontWeight = Wpf.FontWeights.Medium,
                LineHeight = 20.0,
                TextWrapping = Wpf.TextWrapping.Wrap
            };

            if (hidden)
            {
                header.Foreground = WpfHelpers.TransparentBrush;
                body.Foreground = WpfHelpers.TransparentBrush;
                single.Foreground = WpfHelpers.TransparentBrush;
            }

            return (stack, header, body, single);
        }
    }

    // MARK: - Deterministic Hand-Drawn Pen Geometry

    private static double PenJitter(int seed, int index)
    {
        unchecked
        {
            ulong mixed = (ulong)(((long)seed * 2654435761L) ^ ((long)index * 2246822519L));
            ulong shifted = (mixed ^ (mixed >> 15)) * 0x2C1B3C6DUL;
            double norm = (shifted & 0xFFFFUL) / 65535.0;
            return norm * 2.0 - 1.0;
        }
    }

    private static WpfMedia.PathGeometry BuildHandDrawnCircle(double w, double h, int seed)
    {
        double cx = w * 0.5;
        double cy = h * 0.5;
        double rx = Math.Max(6, w * 0.5);
        double ry = Math.Max(6, h * 0.5);
        const int segments = 20;
        double totalAngle = Math.PI * 2.0 + 0.38;
        double startAngle = -Math.PI * 0.62 + PenJitter(seed, 0) * 0.25;

        var pts = new Wpf.Point[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            double t = (double)i / segments;
            double angle = startAngle + totalAngle * t;
            double wobble = 1.0 + PenJitter(seed, i + 1) * 0.032 + Math.Sin(t * Math.PI * 3.0) * 0.015;
            double tailExpand = t > 0.92 ? 1.0 + (t - 0.92) * 0.35 : 1.0;
            pts[i] = new Wpf.Point(
                cx + Math.Cos(angle) * rx * wobble * tailExpand,
                cy + Math.Sin(angle) * ry * wobble * tailExpand);
        }

        var fig = new WpfMedia.PathFigure { StartPoint = pts[0], IsClosed = false };
        for (int i = 1; i < pts.Length; i++)
        {
            var prev = pts[i - 1];
            var curr = pts[i];
            var mid = new Wpf.Point((prev.X + curr.X) * 0.5, (prev.Y + curr.Y) * 0.5);
            fig.Segments.Add(new WpfMedia.QuadraticBezierSegment(prev, mid, true));
        }
        fig.Segments.Add(new WpfMedia.LineSegment(pts[^1], true));
        return WpfHelpers.Freeze(new WpfMedia.PathGeometry([fig]));
    }

    private static WpfMedia.PathGeometry BuildHandDrawnBox(double w, double h, int seed)
    {
        double overshoot = Math.Min(5.0, Math.Min(w, h) * 0.06);
        var tl = new Wpf.Point(PenJitter(seed, 1) * 1.4, PenJitter(seed, 2) * 1.4);
        var tr = new Wpf.Point(w + PenJitter(seed, 3) * 1.4, PenJitter(seed, 4) * 1.4);
        var br = new Wpf.Point(w + PenJitter(seed, 5) * 1.4, h + PenJitter(seed, 6) * 1.4);
        var bl = new Wpf.Point(PenJitter(seed, 7) * 1.4, h + PenJitter(seed, 8) * 1.4);

        var fig = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(tl.X - overshoot * 0.4, tl.Y + 0.5), IsClosed = false };
        AddEdge(fig, tl, tr, seed, 20);
        AddEdge(fig, tr, br, seed, 21);
        AddEdge(fig, br, bl, seed, 22);
        AddEdge(fig, bl, new Wpf.Point(tl.X + 1.0, tl.Y - overshoot * 0.6), seed, 23);
        return WpfHelpers.Freeze(new WpfMedia.PathGeometry([fig]));

        static void AddEdge(WpfMedia.PathFigure f, Wpf.Point a, Wpf.Point b, int s, int idx)
        {
            var ctrl = new Wpf.Point(
                (a.X + b.X) * 0.5 + PenJitter(s, idx) * 1.8,
                (a.Y + b.Y) * 0.5 + PenJitter(s, idx + 10) * 1.8);
            f.Segments.Add(new WpfMedia.QuadraticBezierSegment(ctrl, b, true));
        }
    }

    private static WpfMedia.PathGeometry BuildHandDrawnLine(double x1, double y1, double x2, double y2, int seed)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double len = Math.Max(1.0, double.Hypot(dx, dy));
        double nx = -dy / len;
        double ny = dx / len;
        double bow = Math.Min(8.0, len * 0.035) * PenJitter(seed, 1);
        var ctrl = new Wpf.Point((x1 + x2) * 0.5 + nx * bow, (y1 + y2) * 0.5 + ny * bow);

        var fig = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(x1, y1), IsClosed = false };
        fig.Segments.Add(new WpfMedia.QuadraticBezierSegment(ctrl, new Wpf.Point(x2, y2), true));
        return WpfHelpers.Freeze(new WpfMedia.PathGeometry([fig]));
    }

    private static WpfMedia.PathGeometry BuildHandDrawnArrow(double x1, double y1, double x2, double y2, int seed)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double len = Math.Max(1.0, double.Hypot(dx, dy));
        double nx = -dy / len;
        double ny = dx / len;
        double archSign = PenJitter(seed, 2) >= 0 ? 1.0 : -1.0;
        double arch = Math.Min(14.0, len * 0.08) * archSign;
        var ctrl = new Wpf.Point((x1 + x2) * 0.5 + nx * arch, (y1 + y2) * 0.5 + ny * arch);

        var shaft = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(x1, y1), IsClosed = false };
        shaft.Segments.Add(new WpfMedia.QuadraticBezierSegment(ctrl, new Wpf.Point(x2, y2), true));

        double angle = Math.Atan2(y2 - ctrl.Y, x2 - ctrl.X);
        const double headLen = 12.5;
        const double spread = Math.PI / 6.0;
        var p1 = new Wpf.Point(x2 - headLen * Math.Cos(angle - spread), y2 - headLen * Math.Sin(angle - spread));
        var p2 = new Wpf.Point(x2 - headLen * Math.Cos(angle + spread), y2 - headLen * Math.Sin(angle + spread));

        var head = new WpfMedia.PathFigure { StartPoint = p1, IsClosed = false };
        head.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(x2, y2), true));
        head.Segments.Add(new WpfMedia.LineSegment(p2, true));

        return WpfHelpers.Freeze(new WpfMedia.PathGeometry([shaft, head]));
    }
}
