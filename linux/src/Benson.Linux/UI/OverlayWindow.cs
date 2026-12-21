using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.State;
using Path = Avalonia.Controls.Shapes.Path;

namespace Benson.Linux.UI;

/// <summary>
/// A click-through, transparent layer over one monitor for Benson's on-screen drawings (circles, boxes,
/// arrows, highlights, labels), the agent cursor, guide steps and the amber spotlight on a step that
/// needs confirmation. Needs a compositor; without one Benson keeps the overlay hidden.
/// </summary>
internal sealed class OverlayWindow : Window
{
    private readonly Screen _screen;
    private readonly Canvas _canvas = new() { IsHitTestVisible = false };
    private readonly Path _cursor;

    public OverlayWindow(Screen screen)
    {
        _screen = screen;
        Title = "Benson Overlay";
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = screen.Bounds.Position;
        Width = screen.Bounds.Width / screen.Scaling;
        Height = screen.Bounds.Height / screen.Scaling;

        _cursor = new Path
        {
            Data = UiKit.Geo("M 0,0 L 0,17 L 4.5,13 L 7.5,20 L 10.5,18.8 L 7.6,12 L 13.5,12 Z"),
            Fill = UiKit.Hex("#FF2A8CFA"),
            Stroke = Brushes.White,
            StrokeThickness = 1.4,
            IsVisible = false
        };
        Content = new Panel { Children = { _canvas }, IsHitTestVisible = false };
        WindowHints.SetWindowType(this, "NOTIFICATION");
        Opened += (_, _) => WindowHints.SetClickThrough(this, true);
    }

    public RectD Bounds_ => new(_screen.Bounds.X, _screen.Bounds.Y, _screen.Bounds.Width, _screen.Bounds.Height);

    private Point Local(double gx, double gy) =>
        new((gx - _screen.Bounds.X) / _screen.Scaling, (gy - _screen.Bounds.Y) / _screen.Scaling);

    private static Color ParseColor(string? hex, HUDDrawingKind kind)
    {
        string h = (hex ?? string.Empty).Trim().ToLowerInvariant();
        return h switch
        {
            "red" => Color.Parse("#FFFF4D4F"),
            "blue" => Color.Parse("#FF3B82F6"),
            "green" => Color.Parse("#FF22C55E"),
            "yellow" => Color.Parse("#FFFACC15"),
            "orange" => Color.Parse("#FFFB923C"),
            "purple" => Color.Parse("#FFA855F7"),
            _ when h.StartsWith('#') && Color.TryParse(h, out var c) => c,
            _ => kind == HUDDrawingKind.Highlight ? Color.Parse("#FFFACC15") : Color.Parse("#FFFF4D4F")
        };
    }

    public bool Render(IReadOnlyList<HUDDrawing> drawings, PointD? cursor, GuideStepItem? guideStep, string guideLabel, PendingConfirmation? pending)
    {
        _canvas.Children.Clear();
        var area = Bounds_.InsetBy(-80, -80);
        bool any = false;
        foreach (var d in drawings)
        {
            if (!area.Contains(d.X, d.Y)) continue;
            any = true;
            var color = ParseColor(d.ColorHex, d.Kind);
            var brush = new SolidColorBrush(color);
            var p = Local(d.X, d.Y);
            double w = Math.Max(24, d.Width / _screen.Scaling), h = Math.Max(24, d.Height / _screen.Scaling);
            switch (d.Kind)
            {
                case HUDDrawingKind.Circle:
                case HUDDrawingKind.Ripple:
                {
                    var e = new Ellipse { Width = w, Height = h, Stroke = brush, StrokeThickness = 2.4 };
                    Canvas.SetLeft(e, p.X - w / 2);
                    Canvas.SetTop(e, p.Y - h / 2);
                    _canvas.Children.Add(e);
                    if (!string.IsNullOrWhiteSpace(d.Label)) AddChip(d.Label!, color, p.X, Math.Max(20, p.Y - h / 2 - 24));
                    break;
                }
                case HUDDrawingKind.Box:
                case HUDDrawingKind.Highlight:
                {
                    var r = new Rectangle
                    {
                        Width = w,
                        Height = h,
                        RadiusX = 8,
                        RadiusY = 8,
                        Stroke = d.Kind == HUDDrawingKind.Box ? brush : null,
                        StrokeThickness = 2.4,
                        Fill = new SolidColorBrush(color, d.Kind == HUDDrawingKind.Highlight ? 0.28 : 0.06)
                    };
                    Canvas.SetLeft(r, p.X);
                    Canvas.SetTop(r, p.Y);
                    _canvas.Children.Add(r);
                    if (!string.IsNullOrWhiteSpace(d.Label)) AddChip(d.Label!, color, p.X + w / 2, Math.Max(20, p.Y - 24));
                    break;
                }
                case HUDDrawingKind.Arrow:
                case HUDDrawingKind.Line:
                {
                    var end = Local(d.EndX ?? d.X + 80, d.EndY ?? d.Y);
                    var line = new Line { StartPoint = p, EndPoint = end, Stroke = brush, StrokeThickness = 2.6, StrokeLineCap = PenLineCap.Round };
                    _canvas.Children.Add(line);
                    if (d.Kind == HUDDrawingKind.Arrow)
                    {
                        double ang = Math.Atan2(end.Y - p.Y, end.X - p.X);
                        var a1 = new Point(end.X - 14 * Math.Cos(ang - 0.45), end.Y - 14 * Math.Sin(ang - 0.45));
                        var a2 = new Point(end.X - 14 * Math.Cos(ang + 0.45), end.Y - 14 * Math.Sin(ang + 0.45));
                        _canvas.Children.Add(new Polyline { Points = [a1, end, a2], Stroke = brush, StrokeThickness = 2.6, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round });
                    }
                    if (!string.IsNullOrWhiteSpace(d.Label)) AddChip(d.Label!, color, p.X, Math.Max(20, p.Y - 26));
                    break;
                }
                case HUDDrawingKind.Label:
                    AddChip(d.Label ?? string.Empty, color, p.X, p.Y);
                    break;
            }
        }

        if (guideStep is { } step && area.Contains(step.Rect.Center))
        {
            any = true;
            var p = Local(step.Rect.X, step.Rect.Y);
            var r = new Rectangle
            {
                Width = Math.Max(24, step.Rect.Width / _screen.Scaling),
                Height = Math.Max(24, step.Rect.Height / _screen.Scaling),
                RadiusX = 10,
                RadiusY = 10,
                Stroke = UiKit.Accent,
                StrokeThickness = 2.6,
                Fill = new SolidColorBrush(Color.Parse("#FF5BC7FF"), 0.10)
            };
            Canvas.SetLeft(r, p.X);
            Canvas.SetTop(r, p.Y);
            _canvas.Children.Add(r);
            AddChip($"{guideLabel}  {step.Label}", Color.Parse("#FF5BC7FF"), p.X + r.Width / 2, Math.Max(20, p.Y - 26));
        }

        if (pending?.TargetRect is { } target && area.Contains(target.Center))
        {
            any = true;
            var p = Local(target.X, target.Y);
            var r = new Rectangle
            {
                Width = Math.Max(24, target.Width / _screen.Scaling) + 12,
                Height = Math.Max(24, target.Height / _screen.Scaling) + 12,
                RadiusX = 10,
                RadiusY = 10,
                Stroke = UiKit.Amber,
                StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.Parse("#FFFFB340"), 0.12)
            };
            Canvas.SetLeft(r, p.X - 6);
            Canvas.SetTop(r, p.Y - 6);
            _canvas.Children.Add(r);
        }

        if (cursor is { } c && Bounds_.Contains(c))
        {
            any = true;
            var p = Local(c.X, c.Y);
            _cursor.IsVisible = true;
            Canvas.SetLeft(_cursor, p.X);
            Canvas.SetTop(_cursor, p.Y);
            _canvas.Children.Add(_cursor);
        }
        return any;
    }

    private void AddChip(string text, Color color, double centerX, double top)
    {
        var chip = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F0101114")),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 3),
            Child = new TextBlock { Text = text.Length > 80 ? text[..80] : text, Foreground = Brushes.White, FontSize = 12.5, FontWeight = FontWeight.SemiBold }
        };
        chip.Measure(Size.Infinity);
        Canvas.SetLeft(chip, Math.Max(4, centerX - chip.DesiredSize.Width / 2));
        Canvas.SetTop(chip, Math.Max(4, top));
        _canvas.Children.Add(chip);
    }
}

/// <summary>Keeps one overlay per monitor in step with the drawings, agent cursor and guide state.</summary>
internal sealed class OverlayManager : IDisposable
{
    private readonly AppState _state;
    private readonly GuideModeController _guide;
    private readonly Func<Window> _anyWindow;
    private readonly List<OverlayWindow> _overlays = [];
    private readonly bool _enabled;
    private bool _disposed;

    public OverlayManager(AppState state, GuideModeController guide, Func<Window> anyWindow)
    {
        _state = state;
        _guide = guide;
        _anyWindow = anyWindow;
        _enabled = WindowHints.HasCompositor();
        _state.DrawingsChanged += Refresh;
        _state.PropertyChanged += OnState;
        _state.CursorOverlay.PropertyChanged += OnCursor;
        _guide.StateChanged += Refresh;
    }

    /// <summary>False when no compositor runs: transparent windows would then paint the screen black.</summary>
    public bool IsEnabled => _enabled;

    public IEnumerable<Window> Windows => _overlays;

    private void OnState(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.PendingConfirmation)) Refresh();
    }

    private void OnCursor(object? sender, PropertyChangedEventArgs e) => Refresh();

    public void Rebuild()
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var o in _overlays) { try { o.Close(); } catch { } }
            _overlays.Clear();
            Refresh();
        });
    }

    public void Refresh()
    {
        if (_disposed || !_enabled) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var drawings = _state.Drawings;
            var cursor = _state.CursorOverlay.AgentCursorPoint;
            var step = _guide.IsActive ? _guide.CurrentStep : null;
            var pending = _state.PendingConfirmation;
            bool anything = drawings.Count > 0 || cursor is not null || step is not null || pending?.TargetRect is not null;
            if (!anything)
            {
                foreach (var o in _overlays) if (o.IsVisible) o.Hide();
                return;
            }
            if (_overlays.Count == 0)
            {
                foreach (var s in _anyWindow().Screens.All)
                    _overlays.Add(new OverlayWindow(s));
            }
            foreach (var o in _overlays)
            {
                bool show = o.Render(drawings, cursor, step, _guide.StepProgressLabel, pending);
                if (show && !o.IsVisible) o.Show();
                else if (!show && o.IsVisible) o.Hide();
            }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _state.DrawingsChanged -= Refresh;
        _state.PropertyChanged -= OnState;
        _state.CursorOverlay.PropertyChanged -= OnCursor;
        _guide.StateChanged -= Refresh;
        foreach (var o in _overlays) { try { o.Close(); } catch { } }
        _overlays.Clear();
    }
}
