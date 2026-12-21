using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Benson.Core.Models;
using Benson.Core.State;

namespace Benson.Linux.UI;

/// <summary>
/// Benson's spoken and written replies: a card under the top bar that streams the reply as it arrives,
/// pauses its auto-hide while hovered, scrolls long answers, and offers the reply's one-click action.
/// </summary>
internal sealed class ReplyCardWindow : Window
{
    private const double CardWidth = 360;
    private readonly AppState _state;
    private readonly Func<RectD?> _barRect;
    private readonly Border _card;
    private readonly TextBlock _text;
    private readonly Button _action;
    private readonly Button _copy;
    private bool _disposed;

    public ReplyCardWindow(AppState state, Func<RectD?> barRect, Action<string> copyToClipboard)
    {
        _state = state;
        _barRect = barRect;
        Title = "Benson Reply";
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        SizeToContent = SizeToContent.Height;
        Width = CardWidth + 24;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;

        _text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13.5, LineHeight = 19 };
        _action = UiKit.Button("Open", () =>
        {
            var a = _state.ReplyAction;
            _state.DismissReply();
            a?.Invoke();
        }, primary: true);
        _copy = UiKit.Button("Copy", () => copyToClipboard(_state.ReplyText ?? string.Empty));
        var close = UiKit.Button("Close", () => _state.DismissReply());
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { _copy, _action, close }
        };
        _card = new Border
        {
            Width = CardWidth,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 12),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(12),
            Child = new StackPanel
            {
                Children =
                {
                    new ScrollViewer { MaxHeight = 320, Content = _text, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
                    buttons
                }
            }
        };
        _card.PointerEntered += (_, _) => _state.SetReplyHoverPaused(true);
        _card.PointerExited += (_, _) => _state.SetReplyHoverPaused(false);
        Content = _card;
        Closing += (_, e) => { if (!_disposed) e.Cancel = true; };
        WindowHints.SetWindowType(this, "NOTIFICATION");
        _state.PropertyChanged += OnStateChanged;
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppState.ReplyText):
            case nameof(AppState.IsReplyStreaming):
            case nameof(AppState.ReplyUseLightSurface):
            case nameof(AppState.IsReplyError):
            case nameof(AppState.ReplyActionLabel):
            case nameof(AppState.PendingConfirmation):
                Dispatcher.UIThread.Post(Sync);
                break;
        }
    }

    public void Sync()
    {
        if (_disposed) return;
        string? text = _state.PendingConfirmation is null ? _state.ReplyText : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (IsVisible) Hide();
            _state.SetReplyHoverPaused(false);
            return;
        }
        bool light = _state.ReplyUseLightSurface;
        _card.Background = light ? UiKit.Hex("#F7FAFAFC") : UiKit.Hex("#F2121317");
        _card.BorderBrush = _state.IsReplyError ? UiKit.ErrorBorder : light ? UiKit.Hex("#22000000") : UiKit.Hairline;
        _text.Foreground = light ? UiKit.Hex("#FF15161A") : UiKit.White;
        _text.Text = text.Trim() + (_state.IsReplyStreaming ? " \u2026" : string.Empty);
        _action.IsVisible = !string.IsNullOrWhiteSpace(_state.ReplyActionLabel) && _state.ReplyAction is not null;
        if (_action.IsVisible) _action.Content = _state.ReplyActionLabel;
        _copy.IsVisible = !_state.IsReplyStreaming;
        Place();
        if (!IsVisible) Show();
    }

    private void Place()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen is null) return;
        double scale = screen.Scaling;
        var work = screen.WorkingArea;
        double width = (CardWidth + 24) * scale;
        double x, y;
        if (_barRect() is { } bar)
        {
            x = bar.MidX - width / 2;
            y = bar.Bottom - 4 * scale;
        }
        else
        {
            x = work.X + (work.Width - width) / 2;
            y = work.Y + 50 * scale;
        }
        x = Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width));
        var target = new PixelPoint((int)Math.Round(x), (int)Math.Round(y));
        if (Position != target) Position = target;
    }

    public RectD? ScreenRect()
    {
        if (!IsVisible) return null;
        double scale = Screens.Primary?.Scaling ?? 1.0;
        return new RectD(Position.X, Position.Y, ClientSize.Width * scale, ClientSize.Height * scale);
    }

    public void DisposeCard()
    {
        _disposed = true;
        _state.PropertyChanged -= OnStateChanged;
        try { Close(); } catch { }
    }
}
