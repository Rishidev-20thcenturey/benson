using Benson.Core.Security;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfInput = System.Windows.Input;
using WpfInterop = System.Windows.Interop;
using WpfMedia = System.Windows.Media;
using WpfShapes = System.Windows.Shapes;
using WpfThreading = System.Windows.Threading;

namespace Benson.Windows.UI;

/// <summary>
/// Pure-black Dynamic Island top-center command bar:
/// - Always excluded from screen capture via SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)
/// - Positioned on the display containing the current mouse cursor
/// - Saves and restores the prior foreground HWND on submit / dismiss / voice tap
/// - Switches between normal mode ("Ask Benson anything…", blue) and steering mode ("Steer Benson…", green)
/// - Supports Enter (90 ms delay submit or immediate steer), Esc (dismiss &amp; restore), Up/Down (30-entry history)
/// </summary>
public sealed class CommandBarWindow : Wpf.Window, IDisposable
{
    private const double BarWidth = 456.0;
    private const double BarHeight = 58.0;
    private const int MaxHistoryCount = 30;

    private static readonly string[] ExamplePlaceholders =
    [
        "Try: \"Open YouTube and search lo-fi beats\"",
        "Try: \"Summarize what is on my screen\"",
        "Try: \"Tile this window to the left half\"",
        "Try: \"Remind me in 10 minutes to check the build\"",
        "Try: \"Find the download button and circle it\"",
        "Try: \"Read this page and list the key points\""
    ];

    private readonly Func<bool> _hasRunningTask;
    private readonly Action<string> _onSubmit;
    private readonly Action<string> _onSteer;
    private readonly Action _onVoiceTap;
    private readonly Action? _onShowCue;

    private readonly WpfShapes.Path _normalIcon;
    private readonly WpfShapes.Path _steerIcon;
    private readonly WpfControls.TextBox _inputBox;
    private readonly WpfControls.TextBlock _placeholder;
    private readonly WpfControls.Button _sendButton;

    private readonly List<string> _history = [];
    private int? _historyIndex;
    private int _placeholderIndex;
    private string _draftBeforeHistory = string.Empty;
    private IntPtr _previousHwnd;
    private bool _isSteeringMode;
    private bool _suppressDeactivate;
    private bool _disposed;

    public CommandBarWindow(
        Func<bool> hasRunningTask,
        Action<string> onSubmit,
        Action<string> onSteer,
        Action onVoiceTap,
        Action? onShowCue = null)
    {
        _hasRunningTask = hasRunningTask;
        _onSubmit = onSubmit;
        _onSteer = onSteer;
        _onVoiceTap = onVoiceTap;
        _onShowCue = onShowCue;

        Title = "Benson Command Bar";
        Width = BarWidth;
        Height = BarHeight;
        AllowsTransparency = true;
        WindowStyle = Wpf.WindowStyle.None;
        Background = WpfHelpers.TransparentBrush;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        ResizeMode = Wpf.ResizeMode.NoResize;

        // Hidden from Alt-Tab (WS_EX_TOOLWINDOW), activatable for typing, ALWAYS excluded from screen capture!
        WpfHelpers.ApplyOverlayWindowStyles(this, clickThrough: false, noActivate: false);
        WpfHelpers.SetStealthExcludeFromCapture(this, exclude: true);

        var row = new WpfControls.Grid
        {
            Margin = new Wpf.Thickness(16, 4, 14, 10),
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        row.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        row.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = new Wpf.GridLength(1, Wpf.GridUnitType.Star) });
        row.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });
        row.ColumnDefinitions.Add(new WpfControls.ColumnDefinition { Width = Wpf.GridLength.Auto });

        // Normal waveform icon (blue)
        var waveGeom = new WpfMedia.GeometryGroup();
        double[] xs = [1.5, 4.5, 7.5, 10.5, 13.5];
        double[] hs = [4.0, 9.0, 13.0, 8.0, 4.5];
        for (int i = 0; i < xs.Length; i++)
        {
            waveGeom.Children.Add(new WpfMedia.RectangleGeometry(new Wpf.Rect(xs[i] - 0.85, (15.0 - hs[i]) * 0.5, 1.7, hs[i]), 0.85, 0.85));
        }
        WpfHelpers.Freeze(waveGeom);
        _normalIcon = new WpfShapes.Path
        {
            Data = waveGeom,
            Width = 15,
            Height = 15,
            Fill = WpfHelpers.HexBrush("#FF59C7FF"),
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        // Steering turn-right icon (green)
        var steerFig = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(3, 12), IsClosed = false };
        steerFig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(3, 6.5), true));
        steerFig.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(12.5, 6.5), true));
        var steerHead = new WpfMedia.PathFigure { StartPoint = new Wpf.Point(9, 3), IsClosed = false };
        steerHead.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(12.5, 6.5), true));
        steerHead.Segments.Add(new WpfMedia.LineSegment(new Wpf.Point(9, 10), true));
        _steerIcon = new WpfShapes.Path
        {
            Data = WpfHelpers.Freeze(new WpfMedia.PathGeometry([steerFig, steerHead])),
            Width = 15,
            Height = 15,
            Stroke = WpfHelpers.HexBrush("#FF5CE08A"),
            StrokeThickness = 2.0,
            StrokeStartLineCap = WpfMedia.PenLineCap.Round,
            StrokeEndLineCap = WpfMedia.PenLineCap.Round,
            StrokeLineJoin = WpfMedia.PenLineJoin.Round,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Visibility = Wpf.Visibility.Collapsed
        };

        var iconHost = new WpfControls.Grid
        {
            Width = 16,
            Height = 16,
            Margin = new Wpf.Thickness(0, 0, 10, 0),
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        iconHost.Children.Add(_normalIcon);
        iconHost.Children.Add(_steerIcon);
        WpfControls.Grid.SetColumn(iconHost, 0);

        // Input box + placeholder
        var inputGrid = new WpfControls.Grid
        {
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(0, 0, 8, 0)
        };
        _inputBox = new WpfControls.TextBox
        {
            FontFamily = WpfHelpers.UiFont,
            FontSize = 14,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.WhiteBrush,
            CaretBrush = WpfHelpers.WhiteBrush,
            SelectionBrush = WpfHelpers.AccentBlueBrush,
            Background = WpfHelpers.TransparentBrush,
            BorderThickness = new Wpf.Thickness(0),
            VerticalContentAlignment = Wpf.VerticalAlignment.Center,
            Padding = new Wpf.Thickness(0)
        };
        _placeholder = new WpfControls.TextBlock
        {
            Text = ExamplePlaceholders[0],
            FontFamily = WpfHelpers.UiFont,
            FontSize = 14,
            FontWeight = Wpf.FontWeights.Medium,
            Foreground = WpfHelpers.HexBrush("#6EFFFFFF"),
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(2, 0, 0, 0),
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false
        };
        _inputBox.TextChanged += (_, _) => UpdateInputAffordances();
        _inputBox.PreviewKeyDown += OnInputPreviewKeyDown;
        inputGrid.Children.Add(_inputBox);
        inputGrid.Children.Add(_placeholder);
        WpfControls.Grid.SetColumn(inputGrid, 1);

        // Mic button
        var micBtn = WpfHelpers.MakeModernButton(
            content: "\uD83C\uDF99",
            onClick: SwitchToVoice,
            cornerRadius: 13,
            padding: new Wpf.Thickness(0),
            background: WpfHelpers.HexBrush("#16FFFFFF"),
            hoverBackground: WpfHelpers.HexBrush("#2BFFFFFF"),
            foreground: WpfHelpers.HexBrush("#B0FFFFFF"),
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 11.5,
            toolTip: "Switch to voice listening",
            focusable: false);
        micBtn.Width = 26;
        micBtn.Height = 26;
        micBtn.Margin = new Wpf.Thickness(0, 0, 7, 0);
        WpfControls.Grid.SetColumn(micBtn, 2);

        // Send button
        _sendButton = WpfHelpers.MakeModernButton(
            content: "\u2191",
            onClick: SubmitCurrent,
            cornerRadius: 13,
            padding: new Wpf.Thickness(0, 0, 0, 1),
            background: WpfHelpers.HexBrush("#52FFFFFF"),
            hoverBackground: WpfHelpers.WhiteBrush,
            pressedBackground: WpfHelpers.HexBrush("#D8FFFFFF"),
            foreground: WpfHelpers.BlackBrush,
            borderBrush: WpfHelpers.TransparentBrush,
            fontSize: 13,
            fontWeight: Wpf.FontWeights.Bold,
            toolTip: "Send command (Enter)",
            focusable: false);
        _sendButton.Width = 26;
        _sendButton.Height = 26;
        _sendButton.IsEnabled = false;
        WpfControls.Grid.SetColumn(_sendButton, 3);

        row.Children.Add(iconHost);
        row.Children.Add(inputGrid);
        row.Children.Add(micBtn);
        row.Children.Add(_sendButton);

        var shell = new WpfControls.Border
        {
            Background = WpfHelpers.BlackBrush,
            BorderBrush = WpfHelpers.HexBrush("#1CFFFFFF"),
            BorderThickness = new Wpf.Thickness(0.75, 0, 0.75, 0.75),
            CornerRadius = new Wpf.CornerRadius(0, 0, 20, 20),
            SnapsToDevicePixels = true,
            Child = row
        };
        Content = shell;

        Deactivated += (_, _) =>
        {
            if (!_suppressDeactivate && IsVisible)
                HideBar(restoreFocus: false);
        };
        Closing += (_, e) =>
        {
            if (!_disposed)
            {
                e.Cancel = true;
                HideBar(restoreFocus: true);
            }
        };

        WpfHelpers.EnsureWindowHandle(this);
    }

    public void Toggle()
    {
        RunOnUi(() =>
        {
            if (IsVisible) HideBar(restoreFocus: true);
            else ShowBar();
        });
    }

    public void ShowBar()
    {
        RunOnUi(() =>
        {
            if (_disposed) return;

            var ownHwnd = new WpfInterop.WindowInteropHelper(this).Handle;
            var fg = WpfHelpers.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != ownHwnd)
                _previousHwnd = fg;

            var screen = WpfHelpers.GetScreenInfoContainingMouse();
            double physW = BarWidth * screen.DpiScale;
            double physH = BarHeight * screen.DpiScale;
            var targetPhys = new Benson.Core.Models.RectD(
                screen.PhysicalBounds.X + (screen.PhysicalBounds.Width - physW) * 0.5,
                screen.PhysicalBounds.Y,
                physW,
                physH);
            Left = screen.DipBounds.X + (screen.DipBounds.Width - BarWidth) * 0.5;
            Top = screen.DipBounds.Y;
            WpfHelpers.SetWindowPhysicalBounds(this, targetPhys);

            _isSteeringMode = _hasRunningTask();
            _normalIcon.Visibility = _isSteeringMode ? Wpf.Visibility.Collapsed : Wpf.Visibility.Visible;
            _steerIcon.Visibility = _isSteeringMode ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
            if (_isSteeringMode)
            {
                _placeholder.Text = "Steer Benson...";
            }
            else
            {
                _placeholder.Text = ExamplePlaceholders[_placeholderIndex % ExamplePlaceholders.Length];
                _placeholderIndex = (_placeholderIndex + 1) % ExamplePlaceholders.Length;
            }

            _inputBox.Text = string.Empty;
            _historyIndex = null;
            _draftBeforeHistory = string.Empty;
            UpdateInputAffordances();

            WpfHelpers.SetStealthExcludeFromCapture(this, exclude: true);

            _suppressDeactivate = true;
            try
            {
                Show();
                WpfHelpers.SetStealthExcludeFromCapture(this, exclude: true);
                Topmost = true;
                Activate();
                _inputBox.Focus();
                WpfInput.Keyboard.Focus(_inputBox);
            }
            finally
            {
                Dispatcher.BeginInvoke(WpfThreading.DispatcherPriority.Input, new Action(() =>
                {
                    _suppressDeactivate = false;
                    if (IsVisible)
                    {
                        _inputBox.Focus();
                        WpfInput.Keyboard.Focus(_inputBox);
                    }
                }));
            }

            _onShowCue?.Invoke();
        });
    }

    protected override void OnDpiChanged(Wpf.DpiScale oldDpi, Wpf.DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_disposed)
            WpfHelpers.SetStealthExcludeFromCapture(this, exclude: true);
    }

    public void HideBar(bool restoreFocus)
    {
        RunOnUi(() =>
        {
            if (_disposed) return;
            _inputBox.Text = string.Empty;
            _historyIndex = null;
            _draftBeforeHistory = string.Empty;
            _suppressDeactivate = true;
            try
            {
                if (IsVisible) Hide();
            }
            finally
            {
                _suppressDeactivate = false;
            }

            if (restoreFocus && _previousHwnd != IntPtr.Zero)
            {
                var target = _previousHwnd;
                WpfHelpers.SetForegroundWindow(target);
            }
        });
    }

    public void RecordHistory(string cmd)
    {
        var trimmed = (cmd ?? string.Empty).Trim();
        if (trimmed.Length == 0 || PrivacyRedactor.ContainsSecret(trimmed)) return;
        RunOnUi(() =>
        {
            if (_history.Count == 0 || !string.Equals(_history[^1], trimmed, StringComparison.Ordinal))
            {
                _history.Add(trimmed);
                if (_history.Count > MaxHistoryCount)
                    _history.RemoveRange(0, _history.Count - MaxHistoryCount);
            }
        });
    }

    private void UpdateInputAffordances()
    {
        bool empty = string.IsNullOrWhiteSpace(_inputBox.Text);
        _placeholder.Visibility = _inputBox.Text.Length == 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        _sendButton.IsEnabled = !empty;
        _sendButton.Background = empty ? WpfHelpers.HexBrush("#52FFFFFF") : WpfHelpers.WhiteBrush;
    }

    private void OnInputPreviewKeyDown(object sender, WpfInput.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case WpfInput.Key.Enter:
                e.Handled = true;
                SubmitCurrent();
                break;
            case WpfInput.Key.Escape:
                e.Handled = true;
                HideBar(restoreFocus: true);
                break;
            case WpfInput.Key.Up:
                e.Handled = true;
                NavigateHistoryUp();
                break;
            case WpfInput.Key.Down:
                e.Handled = true;
                NavigateHistoryDown();
                break;
        }
    }

    private void NavigateHistoryUp()
    {
        if (_history.Count == 0) return;
        if (_historyIndex is { } idx)
        {
            int next = Math.Max(0, idx - 1);
            _historyIndex = next;
            SetInputWithCaret(_history[next]);
        }
        else
        {
            _draftBeforeHistory = _inputBox.Text;
            int last = _history.Count - 1;
            _historyIndex = last;
            SetInputWithCaret(_history[last]);
        }
    }

    private void NavigateHistoryDown()
    {
        if (_historyIndex is not { } idx) return;
        if (idx + 1 < _history.Count)
        {
            int next = idx + 1;
            _historyIndex = next;
            SetInputWithCaret(_history[next]);
        }
        else
        {
            _historyIndex = null;
            SetInputWithCaret(_draftBeforeHistory);
        }
    }

    private void SetInputWithCaret(string text)
    {
        _inputBox.Text = text;
        _inputBox.CaretIndex = text.Length;
    }

    private void SubmitCurrent()
    {
        var cmd = (_inputBox.Text ?? string.Empty).Trim();
        var prev = _previousHwnd;
        bool steering = _hasRunningTask();
        HideBar(restoreFocus: false);

        if (cmd.Length == 0)
        {
            if (prev != IntPtr.Zero) WpfHelpers.SetForegroundWindow(prev);
            return;
        }

        RecordHistory(cmd);
        if (prev != IntPtr.Zero) WpfHelpers.SetForegroundWindow(prev);

        if (steering)
        {
            _onSteer(cmd);
        }
        else
        {
            var timer = new WpfThreading.DispatcherTimer(WpfThreading.DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(90)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_disposed) _onSubmit(cmd);
            };
            timer.Start();
        }
    }

    private void SwitchToVoice()
    {
        var prev = _previousHwnd;
        HideBar(restoreFocus: false);
        if (prev != IntPtr.Zero) WpfHelpers.SetForegroundWindow(prev);
        _onVoiceTap();
    }

    private void RunOnUi(Action action)
    {
        if (_disposed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            void Cleanup()
            {
                try { Close(); } catch { }
            }
            if (Dispatcher.CheckAccess()) Cleanup();
            else Dispatcher.BeginInvoke(Cleanup);
        }
    }
}
