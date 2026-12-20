using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Benson.Core.Models;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using WpfControls = System.Windows.Controls;
using WpfData = System.Windows.Data;
using WpfEffects = System.Windows.Media.Effects;
using WpfImaging = System.Windows.Media.Imaging;
using WpfInput = System.Windows.Input;
using WpfInterop = System.Windows.Interop;
using WpfMedia = System.Windows.Media;
using WpfPrimitives = System.Windows.Controls.Primitives;

namespace Benson.Windows.UI;

public readonly record struct ScreenDipInfo(
    RectD DipBounds,
    RectD DipWorkArea,
    RectD PhysicalBounds,
    double DpiScale,
    bool IsPrimary)
{
    public PointD ToLocalDip(double globalPhysicalX, double globalPhysicalY) =>
        new((globalPhysicalX - PhysicalBounds.X) / DpiScale, (globalPhysicalY - PhysicalBounds.Y) / DpiScale);

    public RectD ToLocalDipRect(RectD globalPhysicalRect) =>
        new(
            (globalPhysicalRect.X - PhysicalBounds.X) / DpiScale,
            (globalPhysicalRect.Y - PhysicalBounds.Y) / DpiScale,
            globalPhysicalRect.Width / DpiScale,
            globalPhysicalRect.Height / DpiScale);
}

internal static class WpfHelpers
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;

    private const uint WdaNone = 0x00000000;
    private const uint WdaMonitor = 0x00000001;
    private const uint WdaExcludeFromCapture = 0x00000011;

    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    private sealed class WindowStyleState
    {
        public bool ClickThrough;
        public bool NoActivate;
        public bool HasStyleRequest;
        public bool StealthExclude;
        public bool HasStealthRequest;
        public bool SourceHookRegistered;
        public bool MouseActivateHookAttached;
    }

    private static readonly ConditionalWeakTable<Wpf.Window, WindowStyleState> WindowStates = new();

    public static readonly WpfMedia.FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI, Arial");
    public static readonly WpfMedia.FontFamily DisplayFont = new("Segoe UI Variable Display, Segoe UI, Arial");
    public static readonly WpfMedia.FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");

    // Palette
    public static readonly WpfMedia.SolidColorBrush TransparentBrush = Freeze(new WpfMedia.SolidColorBrush(WpfMedia.Colors.Transparent));
    public static readonly WpfMedia.SolidColorBrush WhiteBrush = Freeze(new WpfMedia.SolidColorBrush(WpfMedia.Colors.White));
    public static readonly WpfMedia.SolidColorBrush BlackBrush = Freeze(new WpfMedia.SolidColorBrush(WpfMedia.Colors.Black));
    public static readonly WpfMedia.SolidColorBrush TextPrimaryBrush = Freeze(HexBrush("#F5FFFFFF"));
    public static readonly WpfMedia.SolidColorBrush TextSecondaryBrush = Freeze(HexBrush("#9EFFFFFF"));
    public static readonly WpfMedia.SolidColorBrush TextMutedBrush = Freeze(HexBrush("#6EFFFFFF"));
    public static readonly WpfMedia.SolidColorBrush SurfaceWindowBrush = Freeze(HexBrush("#F714161B"));
    public static readonly WpfMedia.SolidColorBrush SurfaceCardBrush = Freeze(HexBrush("#0FFFFFFF"));
    public static readonly WpfMedia.SolidColorBrush SurfaceInputBrush = Freeze(HexBrush("#FF1C1F26"));
    public static readonly WpfMedia.SolidColorBrush SurfaceInputHoverBrush = Freeze(HexBrush("#FF232730"));
    public static readonly WpfMedia.SolidColorBrush BorderSubtleBrush = Freeze(HexBrush("#1EFFFFFF"));
    public static readonly WpfMedia.SolidColorBrush BorderStrongBrush = Freeze(HexBrush("#33FFFFFF"));
    public static readonly WpfMedia.SolidColorBrush AccentBlueBrush = Freeze(HexBrush("#FF3A9BFF"));
    public static readonly WpfMedia.SolidColorBrush AccentBlueHoverBrush = Freeze(HexBrush("#FF53A9FF"));
    public static readonly WpfMedia.SolidColorBrush AccentBlueTintBrush = Freeze(HexBrush("#2E63B3FF"));
    public static readonly WpfMedia.SolidColorBrush AccentGreenBrush = Freeze(HexBrush("#FF30D158"));
    public static readonly WpfMedia.SolidColorBrush AccentAmberBrush = Freeze(HexBrush("#FFFFB340"));
    public static readonly WpfMedia.SolidColorBrush AccentRedBrush = Freeze(HexBrush("#FFFF5A5F"));
    public static readonly WpfMedia.SolidColorBrush AccentPurpleBrush = Freeze(HexBrush("#FFBD8FFF"));

    public static T Freeze<T>(T freezable) where T : Wpf.Freezable
    {
        if (freezable.CanFreeze && !freezable.IsFrozen)
            freezable.Freeze();
        return freezable;
    }

    public static WpfMedia.Color Rgba(byte r, byte g, byte b, double a = 1.0) =>
        WpfMedia.Color.FromArgb((byte)Math.Clamp(Math.Round(a * 255.0), 0, 255), r, g, b);

    public static WpfMedia.Color RgbF(double r, double g, double b, double a = 1.0) =>
        WpfMedia.Color.FromArgb(
            (byte)Math.Clamp(Math.Round(a * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255.0), 0, 255));

    public static WpfMedia.Color HexColor(string hex)
    {
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
        {
            return WpfMedia.Color.FromArgb(
                (byte)((argb >> 24) & 0xFF),
                (byte)((argb >> 16) & 0xFF),
                (byte)((argb >> 8) & 0xFF),
                (byte)(argb & 0xFF));
        }
        if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            return WpfMedia.Color.FromRgb(
                (byte)((rgb >> 16) & 0xFF),
                (byte)((rgb >> 8) & 0xFF),
                (byte)(rgb & 0xFF));
        }
        return WpfMedia.Colors.White;
    }

    public static WpfMedia.SolidColorBrush HexBrush(string hex) =>
        Freeze(new WpfMedia.SolidColorBrush(HexColor(hex)));

    public static WpfMedia.SolidColorBrush BrushOf(WpfMedia.Color color, double? opacity = null)
    {
        if (opacity.HasValue)
        {
            color = WpfMedia.Color.FromArgb(
                (byte)Math.Clamp(Math.Round(opacity.Value * 255.0), 0, 255),
                color.R, color.G, color.B);
        }
        return Freeze(new WpfMedia.SolidColorBrush(color));
    }

    // MARK: - Win32 Window Styles & Capture Exclusion

    public static void ApplyOverlayWindowStyles(Wpf.Window window, bool clickThrough, bool noActivate = true)
    {
        var state = WindowStates.GetOrCreateValue(window);
        state.ClickThrough = clickThrough;
        state.NoActivate = noActivate;
        state.HasStyleRequest = true;

        var hwnd = new WpfInterop.WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ApplyStylesToHandle(window, hwnd, state);
        }
        else
        {
            EnsureSourceInitializedHook(window, state);
        }
    }

    public static void SetStealthExcludeFromCapture(Wpf.Window window, bool exclude)
    {
        var state = WindowStates.GetOrCreateValue(window);
        state.StealthExclude = exclude;
        state.HasStealthRequest = true;

        var hwnd = new WpfInterop.WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ApplyStealthToHandle(hwnd, exclude);
        }
        else
        {
            EnsureSourceInitializedHook(window, state);
        }
    }

    private static void EnsureSourceInitializedHook(Wpf.Window window, WindowStyleState state)
    {
        if (state.SourceHookRegistered) return;
        state.SourceHookRegistered = true;
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WpfInterop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (state.HasStyleRequest) ApplyStylesToHandle(window, hwnd, state);
            if (state.HasStealthRequest) ApplyStealthToHandle(hwnd, state.StealthExclude);
        };
    }

    private static void ApplyStylesToHandle(Wpf.Window window, IntPtr hwnd, WindowStyleState state)
    {
        try
        {
            int exStyle = Native.GetWindowLongW(hwnd, GwlExStyle);
            exStyle |= WsExToolWindow;
            if (state.NoActivate) exStyle |= WsExNoActivate;
            else exStyle &= ~WsExNoActivate;

            if (state.ClickThrough) exStyle |= WsExTransparent;
            else exStyle &= ~WsExTransparent;

            _ = Native.SetWindowLongW(hwnd, GwlExStyle, exStyle);
            _ = Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);

            if (state.NoActivate && !state.MouseActivateHookAttached)
            {
                if (WpfInterop.HwndSource.FromHwnd(hwnd) is { } source)
                {
                    state.MouseActivateHookAttached = true;
                    source.AddHook((IntPtr _, int msg, IntPtr _, IntPtr _, ref bool handled) =>
                    {
                        if (msg == WmMouseActivate && state.NoActivate)
                        {
                            handled = true;
                            return new IntPtr(MaNoActivate);
                        }
                        return IntPtr.Zero;
                    });
                }
            }
        }
        catch
        {
            // Ignore non-fatal handle timing races during window teardown
        }
    }

    private static void ApplyStealthToHandle(IntPtr hwnd, bool exclude)
    {
        try
        {
            if (exclude)
            {
                if (!Native.SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
                {
                    // Fallback for Windows 10 builds older than 2004
                    _ = Native.SetWindowDisplayAffinity(hwnd, WdaMonitor);
                }
            }
            else
            {
                _ = Native.SetWindowDisplayAffinity(hwnd, WdaNone);
            }
        }
        catch
        {
            // Ignore if DWM rejects affinity on current session
        }
    }

    public static void EnsureWindowHandle(Wpf.Window window)
    {
        try
        {
            _ = new WpfInterop.WindowInteropHelper(window).EnsureHandle();
        }
        catch { }
    }

    public static IntPtr GetForegroundWindow() => Native.GetForegroundWindow();

    public static bool SetForegroundWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && Native.SetForegroundWindow(hwnd);

    public static bool AttachConsole(uint dwProcessId) => Native.AttachConsole(dwProcessId);

    public static void DestroyIconSafe(IntPtr hIcon)
    {
        if (hIcon != IntPtr.Zero)
        {
            try { _ = Native.DestroyIcon(hIcon); } catch { }
        }
    }

    public static RectD GetWindowPhysicalBounds(Wpf.Window window)
    {
        try
        {
            var hwnd = new WpfInterop.WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && Native.GetWindowRect(hwnd, out var r) && r.Right > r.Left && r.Bottom > r.Top)
                return new RectD(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        catch { }

        double scale = GetDpiScale(window);
        double w = window.ActualWidth > 1 ? window.ActualWidth : window.Width;
        double h = window.ActualHeight > 1 ? window.ActualHeight : window.Height;
        if (!double.IsFinite(w) || w <= 0) w = 1;
        if (!double.IsFinite(h) || h <= 0) h = 1;
        return new RectD(window.Left * scale, window.Top * scale, w * scale, h * scale);
    }

    public static void SetWindowPhysicalBounds(Wpf.Window window, RectD physicalBounds)
    {
        try
        {
            var hwnd = new WpfInterop.WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _ = Native.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    (int)Math.Round(physicalBounds.X),
                    (int)Math.Round(physicalBounds.Y),
                    Math.Max(1, (int)Math.Round(physicalBounds.Width)),
                    Math.Max(1, (int)Math.Round(physicalBounds.Height)),
                    SwpNoZOrder | SwpNoActivate);
            }
        }
        catch { }
    }

    // MARK: - DPI & Multi-Monitor Geometry

    public static double GetDpiScale(Wpf.Window window)
    {
        try
        {
            var dpi = WpfMedia.VisualTreeHelper.GetDpi(window);
            if (dpi.DpiScaleX > 0.25 && double.IsFinite(dpi.DpiScaleX))
                return dpi.DpiScaleX;
        }
        catch { }
        return 1.0;
    }

    public static double GetMonitorDpiScale(Drawing.Rectangle physicalBounds)
    {
        try
        {
            var rect = new Native.NativeRect
            {
                Left = physicalBounds.Left,
                Top = physicalBounds.Top,
                Right = physicalBounds.Right,
                Bottom = physicalBounds.Bottom
            };
            IntPtr hMon = Native.MonitorFromRect(ref rect, MonitorDefaultToNearest);
            if (hMon != IntPtr.Zero && Native.GetDpiForMonitor(hMon, MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX >= 48)
            {
                return dpiX / 96.0;
            }
        }
        catch { }

        try
        {
            if (Wpf.Application.Current?.MainWindow is { } main)
                return GetDpiScale(main);
        }
        catch { }

        return 1.0;
    }

    public static IReadOnlyList<ScreenDipInfo> GetAllScreensInfo()
    {
        Forms.Screen[] screens;
        try
        {
            screens = Forms.Screen.AllScreens;
        }
        catch
        {
            screens = [];
        }

        if (screens.Length == 0)
        {
            var fallback = new RectD(0, 0,
                Math.Max(800, Wpf.SystemParameters.PrimaryScreenWidth),
                Math.Max(600, Wpf.SystemParameters.PrimaryScreenHeight));
            var wa = Wpf.SystemParameters.WorkArea;
            var fallbackWa = wa.Width > 0 && wa.Height > 0
                ? new RectD(wa.X, wa.Y, wa.Width, wa.Height)
                : fallback;
            return [new ScreenDipInfo(fallback, fallbackWa, fallback, 1.0, true)];
        }

        var result = new List<ScreenDipInfo>(screens.Length);
        foreach (var screen in screens.OrderByDescending(s => s.Primary))
        {
            var b = screen.Bounds;
            var w = screen.WorkingArea;
            double scale = GetMonitorDpiScale(b);
            var dipBounds = new RectD(b.X / scale, b.Y / scale, b.Width / scale, b.Height / scale);
            var dipWork = new RectD(w.X / scale, w.Y / scale, w.Width / scale, w.Height / scale);
            var physBounds = new RectD(b.X, b.Y, b.Width, b.Height);
            result.Add(new ScreenDipInfo(dipBounds, dipWork, physBounds, scale, screen.Primary));
        }
        return result;
    }

    public static RectD GetPrimaryScreenDipBounds()
    {
        var all = GetAllScreensInfo();
        return all[0].DipBounds;
    }

    public static IReadOnlyList<RectD> GetAllScreensDipBounds()
    {
        var all = GetAllScreensInfo();
        var list = new List<RectD>(all.Count);
        foreach (var info in all) list.Add(info.DipBounds);
        return list;
    }

    public static ScreenDipInfo GetPrimaryScreenInfo() => GetAllScreensInfo()[0];

    public static ScreenDipInfo GetScreenInfoContainingMouse()
    {
        var all = GetAllScreensInfo();
        try
        {
            var pos = Forms.Cursor.Position;
            foreach (var info in all)
            {
                if (info.PhysicalBounds.Contains(pos.X, pos.Y))
                    return info;
            }
        }
        catch { }
        return all[0];
    }

    // MARK: - HUD Colors

    public static WpfMedia.Color ParseHudColor(string? nameOrHex, HUDDrawingKind kind)
    {
        if (!string.IsNullOrWhiteSpace(nameOrHex))
        {
            var normalized = nameOrHex.Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "red":
                case "coral":
                    return WpfMedia.Color.FromRgb(255, 107, 107); // #FF6B6B
                case "blue":
                case "cyan":
                case "sky":
                    return WpfMedia.Color.FromRgb(99, 179, 255);  // #63B3FF
                case "green":
                case "mint":
                    return WpfMedia.Color.FromRgb(92, 224, 138);  // #5CE08A
                case "yellow":
                case "gold":
                case "amber":
                case "orange":
                    return WpfMedia.Color.FromRgb(255, 179, 64);  // #FFB340
                case "purple":
                case "violet":
                    return WpfMedia.Color.FromRgb(189, 143, 255); // #BD8FFF
                case "pink":
                case "magenta":
                    return WpfMedia.Color.FromRgb(255, 117, 184); // #FF75B8
                case "white":
                    return WpfMedia.Colors.White;
                default:
                    var cleaned = normalized.TrimStart('#');
                    if (cleaned.Length == 6 && uint.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                    {
                        return WpfMedia.Color.FromRgb(
                            (byte)((rgb >> 16) & 0xFF),
                            (byte)((rgb >> 8) & 0xFF),
                            (byte)(rgb & 0xFF));
                    }
                    break;
            }
        }

        return kind switch
        {
            HUDDrawingKind.Highlight => WpfMedia.Color.FromRgb(255, 179, 64), // Amber #FFB340
            HUDDrawingKind.Arrow or HUDDrawingKind.Circle or HUDDrawingKind.Box or HUDDrawingKind.Ripple =>
                WpfMedia.Color.FromRgb(99, 179, 255),                         // Sky blue #63B3FF
            HUDDrawingKind.Line or HUDDrawingKind.Label =>
                WpfMedia.Color.FromRgb(92, 224, 138),                         // Mint green #5CE08A
            _ => WpfMedia.Color.FromRgb(99, 179, 255)
        };
    }

    // MARK: - Image Decoding

    public static WpfImaging.BitmapImage? DecodeImageFromBytes(byte[]? data)
    {
        if (data is null || data.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var bmp = new WpfImaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = WpfImaging.BitmapCacheOption.OnLoad;
            bmp.CreateOptions = WpfImaging.BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    // MARK: - Programmatic UI Builders

    public static WpfEffects.DropShadowEffect MakeShadow(
        double blurRadius = 14,
        double shadowDepth = 5,
        double opacity = 0.34,
        WpfMedia.Color? color = null)
    {
        var fx = new WpfEffects.DropShadowEffect
        {
            Color = color ?? WpfMedia.Colors.Black,
            BlurRadius = blurRadius,
            ShadowDepth = shadowDepth,
            Direction = 270,
            Opacity = opacity,
            RenderingBias = WpfEffects.RenderingBias.Performance
        };
        return Freeze(fx);
    }

    public static WpfControls.Border MakeRoundedBorder(
        Wpf.UIElement? child = null,
        double cornerRadius = 12,
        WpfMedia.Brush? background = null,
        WpfMedia.Brush? borderBrush = null,
        double borderThickness = 0,
        Wpf.Thickness? padding = null,
        WpfEffects.Effect? effect = null)
    {
        return new WpfControls.Border
        {
            CornerRadius = new Wpf.CornerRadius(cornerRadius),
            Background = background ?? TransparentBrush,
            BorderBrush = borderBrush ?? TransparentBrush,
            BorderThickness = new Wpf.Thickness(borderThickness),
            Padding = padding ?? new Wpf.Thickness(0),
            Child = child,
            Effect = effect,
            SnapsToDevicePixels = true
        };
    }

    public static WpfControls.Button MakeModernButton(
        object content,
        Action? onClick = null,
        double cornerRadius = 8,
        Wpf.Thickness? padding = null,
        WpfMedia.Brush? background = null,
        WpfMedia.Brush? hoverBackground = null,
        WpfMedia.Brush? pressedBackground = null,
        WpfMedia.Brush? foreground = null,
        WpfMedia.Brush? borderBrush = null,
        double borderThickness = 0,
        double fontSize = 11.5,
        Wpf.FontWeight? fontWeight = null,
        bool isPrimary = false,
        bool isDestructive = false,
        string? toolTip = null,
        bool focusable = true)
    {
        WpfMedia.Brush bg = background ?? (isPrimary
            ? AccentBlueBrush
            : isDestructive
                ? HexBrush("#2BFF453A")
                : HexBrush("#1CFFFFFF"));
        WpfMedia.Brush hoverBg = hoverBackground ?? (isPrimary
            ? AccentBlueHoverBrush
            : isDestructive
                ? HexBrush("#44FF453A")
                : HexBrush("#2BFFFFFF"));
        WpfMedia.Brush pressedBg = pressedBackground ?? (isPrimary
            ? HexBrush("#FF247CE0")
            : isDestructive
                ? HexBrush("#5EFF453A")
                : HexBrush("#38FFFFFF"));
        WpfMedia.Brush fg = foreground ?? (isDestructive ? HexBrush("#FFFF7B74") : WhiteBrush);
        WpfMedia.Brush bd = borderBrush ?? (isPrimary
            ? TransparentBrush
            : isDestructive
                ? HexBrush("#44FF453A")
                : HexBrush("#1AFFFFFF"));
        double bdThick = borderThickness > 0 ? borderThickness : (isPrimary ? 0 : 0.75);

        var template = new WpfControls.ControlTemplate(typeof(WpfControls.Button));
        var borderFactory = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border))
        {
            Name = "bd"
        };
        borderFactory.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(cornerRadius));
        borderFactory.SetValue(WpfControls.Border.BackgroundProperty, new Wpf.TemplateBindingExtension(WpfControls.Control.BackgroundProperty));
        borderFactory.SetValue(WpfControls.Border.BorderBrushProperty, new Wpf.TemplateBindingExtension(WpfControls.Control.BorderBrushProperty));
        borderFactory.SetValue(WpfControls.Border.BorderThicknessProperty, new Wpf.TemplateBindingExtension(WpfControls.Control.BorderThicknessProperty));
        borderFactory.SetValue(WpfControls.Border.PaddingProperty, new Wpf.TemplateBindingExtension(WpfControls.Control.PaddingProperty));
        borderFactory.SetValue(Wpf.UIElement.SnapsToDevicePixelsProperty, true);

        var presenterFactory = new Wpf.FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
        presenterFactory.SetValue(Wpf.FrameworkElement.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Center);
        presenterFactory.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
        presenterFactory.SetValue(WpfControls.ContentPresenter.RecognizesAccessKeyProperty, false);
        borderFactory.AppendChild(presenterFactory);
        template.VisualTree = borderFactory;

        var hoverTrigger = new Wpf.Trigger { Property = Wpf.UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, hoverBg, "bd"));
        template.Triggers.Add(hoverTrigger);

        var pressedTrigger = new Wpf.Trigger { Property = WpfPrimitives.ButtonBase.IsPressedProperty, Value = true };
        pressedTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, pressedBg, "bd"));
        template.Triggers.Add(pressedTrigger);

        var disabledTrigger = new Wpf.Trigger { Property = Wpf.UIElement.IsEnabledProperty, Value = false };
        disabledTrigger.Setters.Add(new Wpf.Setter(Wpf.UIElement.OpacityProperty, 0.42, "bd"));
        template.Triggers.Add(disabledTrigger);

        var btn = new WpfControls.Button
        {
            Content = content,
            Template = template,
            Background = bg,
            Foreground = fg,
            BorderBrush = bd,
            BorderThickness = new Wpf.Thickness(bdThick),
            Padding = padding ?? new Wpf.Thickness(10, 4.5, 10, 4.5),
            FontFamily = UiFont,
            FontSize = fontSize,
            FontWeight = fontWeight ?? Wpf.FontWeights.SemiBold,
            Cursor = WpfInput.Cursors.Hand,
            Focusable = focusable,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            HorizontalContentAlignment = Wpf.HorizontalAlignment.Center,
            VerticalContentAlignment = Wpf.VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(toolTip)) btn.ToolTip = toolTip;
        if (onClick is not null) btn.Click += (_, _) => onClick();
        return btn;
    }

    public static WpfControls.Border MakeSectionCard(string title, Wpf.UIElement content)
    {
        var stack = new WpfControls.StackPanel
        {
            Orientation = WpfControls.Orientation.Vertical
        };
        stack.Children.Add(new WpfControls.TextBlock
        {
            Text = title,
            FontFamily = UiFont,
            FontSize = 12,
            FontWeight = Wpf.FontWeights.SemiBold,
            Foreground = TextSecondaryBrush,
            Margin = new Wpf.Thickness(0, 0, 0, 8)
        });
        stack.Children.Add(content);

        return MakeRoundedBorder(
            child: stack,
            cornerRadius: 12,
            background: SurfaceCardBrush,
            borderBrush: HexBrush("#16FFFFFF"),
            borderThickness: 0.75,
            padding: new Wpf.Thickness(12, 10, 12, 11));
    }

    public static WpfControls.CheckBox MakeDarkToggle(
        bool isChecked,
        Action<bool>? onChanged = null,
        string? toolTip = null)
    {
        var offTrack = HexBrush("#38FFFFFF");
        var onTrack = AccentGreenBrush;

        var template = new WpfControls.ControlTemplate(typeof(WpfControls.CheckBox));
        var track = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border))
        {
            Name = "track"
        };
        track.SetValue(Wpf.FrameworkElement.WidthProperty, 34.0);
        track.SetValue(Wpf.FrameworkElement.HeightProperty, 19.0);
        track.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(9.5));
        track.SetValue(WpfControls.Border.BackgroundProperty, offTrack);
        track.SetValue(WpfControls.Border.PaddingProperty, new Wpf.Thickness(2));
        track.SetValue(Wpf.UIElement.SnapsToDevicePixelsProperty, true);

        var thumb = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border))
        {
            Name = "thumb"
        };
        thumb.SetValue(Wpf.FrameworkElement.WidthProperty, 15.0);
        thumb.SetValue(Wpf.FrameworkElement.HeightProperty, 15.0);
        thumb.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(7.5));
        thumb.SetValue(WpfControls.Border.BackgroundProperty, WhiteBrush);
        thumb.SetValue(Wpf.FrameworkElement.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Left);
        thumb.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
        track.AppendChild(thumb);
        template.VisualTree = track;

        var checkedTrigger = new Wpf.Trigger
        {
            Property = WpfPrimitives.ToggleButton.IsCheckedProperty,
            Value = true
        };
        checkedTrigger.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, onTrack, "track"));
        checkedTrigger.Setters.Add(new Wpf.Setter(Wpf.FrameworkElement.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Right, "thumb"));
        template.Triggers.Add(checkedTrigger);

        var disabledTrigger = new Wpf.Trigger
        {
            Property = Wpf.UIElement.IsEnabledProperty,
            Value = false
        };
        disabledTrigger.Setters.Add(new Wpf.Setter(Wpf.UIElement.OpacityProperty, 0.45, "track"));
        template.Triggers.Add(disabledTrigger);

        var cb = new WpfControls.CheckBox
        {
            IsChecked = isChecked,
            Template = template,
            Cursor = WpfInput.Cursors.Hand,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Focusable = false
        };
        if (!string.IsNullOrEmpty(toolTip)) cb.ToolTip = toolTip;
        if (onChanged is not null)
        {
            cb.Checked += (_, _) => onChanged(true);
            cb.Unchecked += (_, _) => onChanged(false);
        }
        return cb;
    }

    public static (WpfControls.Grid Container, WpfControls.TextBox Box, WpfControls.TextBlock Placeholder) MakeDarkTextBox(
        string placeholder,
        string initialText = "",
        double fontSize = 12,
        double? width = null,
        double height = 27)
    {
        var grid = new WpfControls.Grid
        {
            Height = height,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
        if (width.HasValue) grid.Width = width.Value;

        var bgBorder = new WpfControls.Border
        {
            CornerRadius = new Wpf.CornerRadius(7),
            Background = SurfaceInputBrush,
            BorderBrush = BorderSubtleBrush,
            BorderThickness = new Wpf.Thickness(0.85),
            SnapsToDevicePixels = true
        };

        var tb = new WpfControls.TextBox
        {
            Text = initialText,
            FontFamily = UiFont,
            FontSize = fontSize,
            Foreground = TextPrimaryBrush,
            CaretBrush = WhiteBrush,
            SelectionBrush = AccentBlueBrush,
            Background = TransparentBrush,
            BorderThickness = new Wpf.Thickness(0),
            VerticalContentAlignment = Wpf.VerticalAlignment.Center,
            Padding = new Wpf.Thickness(7, 0, 7, 0)
        };

        var ph = new WpfControls.TextBlock
        {
            Text = placeholder,
            FontFamily = UiFont,
            FontSize = fontSize,
            Foreground = TextMutedBrush,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(9, 0, 8, 0),
            IsHitTestVisible = false,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis,
            Visibility = string.IsNullOrEmpty(initialText) ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed
        };

        tb.TextChanged += (_, _) =>
        {
            ph.Visibility = string.IsNullOrEmpty(tb.Text) ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        };
        tb.GotKeyboardFocus += (_, _) => bgBorder.BorderBrush = AccentBlueBrush;
        tb.LostKeyboardFocus += (_, _) => bgBorder.BorderBrush = BorderSubtleBrush;

        grid.Children.Add(bgBorder);
        grid.Children.Add(tb);
        grid.Children.Add(ph);
        return (grid, tb, ph);
    }

    public static (WpfControls.Grid Container, WpfControls.PasswordBox Box, WpfControls.TextBlock Placeholder) MakeDarkPasswordBox(
        string placeholder,
        double fontSize = 12,
        double height = 27)
    {
        var grid = new WpfControls.Grid
        {
            Height = height,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };

        var bgBorder = new WpfControls.Border
        {
            CornerRadius = new Wpf.CornerRadius(7),
            Background = SurfaceInputBrush,
            BorderBrush = BorderSubtleBrush,
            BorderThickness = new Wpf.Thickness(0.85),
            SnapsToDevicePixels = true
        };

        var pb = new WpfControls.PasswordBox
        {
            FontFamily = UiFont,
            FontSize = fontSize,
            Foreground = TextPrimaryBrush,
            CaretBrush = WhiteBrush,
            SelectionBrush = AccentBlueBrush,
            Background = TransparentBrush,
            BorderThickness = new Wpf.Thickness(0),
            VerticalContentAlignment = Wpf.VerticalAlignment.Center,
            Padding = new Wpf.Thickness(7, 0, 7, 0)
        };

        var ph = new WpfControls.TextBlock
        {
            Text = placeholder,
            FontFamily = UiFont,
            FontSize = fontSize,
            Foreground = TextMutedBrush,
            VerticalAlignment = Wpf.VerticalAlignment.Center,
            Margin = new Wpf.Thickness(9, 0, 8, 0),
            IsHitTestVisible = false,
            TextTrimming = Wpf.TextTrimming.CharacterEllipsis
        };

        pb.PasswordChanged += (_, _) =>
        {
            ph.Visibility = pb.Password.Length == 0 ? Wpf.Visibility.Visible : Wpf.Visibility.Collapsed;
        };
        pb.GotKeyboardFocus += (_, _) => bgBorder.BorderBrush = AccentBlueBrush;
        pb.LostKeyboardFocus += (_, _) => bgBorder.BorderBrush = BorderSubtleBrush;

        grid.Children.Add(bgBorder);
        grid.Children.Add(pb);
        grid.Children.Add(ph);
        return (grid, pb, ph);
    }

    public static WpfControls.ComboBox MakeDarkComboBox(double fontSize = 11.5, double height = 27)
    {
        var toggleTemplate = new WpfControls.ControlTemplate(typeof(WpfPrimitives.ToggleButton));
        var toggleBd = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border)) { Name = "tbd" };
        toggleBd.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(7));
        toggleBd.SetValue(WpfControls.Border.BackgroundProperty, SurfaceInputBrush);
        toggleBd.SetValue(WpfControls.Border.BorderBrushProperty, BorderSubtleBrush);
        toggleBd.SetValue(WpfControls.Border.BorderThicknessProperty, new Wpf.Thickness(0.85));

        var toggleGrid = new Wpf.FrameworkElementFactory(typeof(WpfControls.Grid));
        var arrow = new Wpf.FrameworkElementFactory(typeof(WpfControls.TextBlock));
        arrow.SetValue(WpfControls.TextBlock.TextProperty, "\u25BE");
        arrow.SetValue(WpfControls.TextBlock.ForegroundProperty, TextSecondaryBrush);
        arrow.SetValue(WpfControls.TextBlock.FontSizeProperty, 11.0);
        arrow.SetValue(Wpf.FrameworkElement.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Right);
        arrow.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
        arrow.SetValue(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(0, 0, 8, 0));
        toggleGrid.AppendChild(arrow);
        toggleBd.AppendChild(toggleGrid);
        toggleTemplate.VisualTree = toggleBd;

        var toggleHover = new Wpf.Trigger { Property = Wpf.UIElement.IsMouseOverProperty, Value = true };
        toggleHover.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, SurfaceInputHoverBrush, "tbd"));
        toggleTemplate.Triggers.Add(toggleHover);

        var cbTemplate = new WpfControls.ControlTemplate(typeof(WpfControls.ComboBox));
        var rootGrid = new Wpf.FrameworkElementFactory(typeof(WpfControls.Grid));

        var toggle = new Wpf.FrameworkElementFactory(typeof(WpfPrimitives.ToggleButton)) { Name = "toggleBtn" };
        toggle.SetValue(WpfControls.Control.TemplateProperty, toggleTemplate);
        toggle.SetValue(Wpf.UIElement.FocusableProperty, false);
        toggle.SetValue(WpfPrimitives.ButtonBase.ClickModeProperty, WpfControls.ClickMode.Press);
        toggle.SetBinding(WpfPrimitives.ToggleButton.IsCheckedProperty, new WpfData.Binding("IsDropDownOpen")
        {
            Mode = WpfData.BindingMode.TwoWay,
            RelativeSource = WpfData.RelativeSource.TemplatedParent
        });
        rootGrid.AppendChild(toggle);

        var contentSite = new Wpf.FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
        contentSite.SetValue(Wpf.UIElement.IsHitTestVisibleProperty, false);
        contentSite.SetValue(WpfControls.ContentPresenter.ContentProperty, new Wpf.TemplateBindingExtension(WpfControls.ComboBox.SelectionBoxItemProperty));
        contentSite.SetValue(WpfControls.ContentPresenter.ContentTemplateProperty, new Wpf.TemplateBindingExtension(WpfControls.ComboBox.SelectionBoxItemTemplateProperty));
        contentSite.SetValue(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(9, 0, 24, 0));
        contentSite.SetValue(Wpf.FrameworkElement.VerticalAlignmentProperty, Wpf.VerticalAlignment.Center);
        contentSite.SetValue(Wpf.FrameworkElement.HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Left);
        rootGrid.AppendChild(contentSite);

        var popup = new Wpf.FrameworkElementFactory(typeof(WpfPrimitives.Popup)) { Name = "PART_Popup" };
        popup.SetValue(WpfPrimitives.Popup.PlacementProperty, WpfPrimitives.PlacementMode.Bottom);
        popup.SetValue(WpfPrimitives.Popup.AllowsTransparencyProperty, true);
        popup.SetValue(Wpf.UIElement.FocusableProperty, false);
        popup.SetValue(WpfPrimitives.Popup.PopupAnimationProperty, WpfPrimitives.PopupAnimation.Fade);
        popup.SetBinding(WpfPrimitives.Popup.IsOpenProperty, new WpfData.Binding("IsDropDownOpen")
        {
            RelativeSource = WpfData.RelativeSource.TemplatedParent
        });

        var dropBd = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border));
        dropBd.SetValue(WpfControls.Border.BackgroundProperty, HexBrush("#FF1E2129"));
        dropBd.SetValue(WpfControls.Border.BorderBrushProperty, BorderStrongBrush);
        dropBd.SetValue(WpfControls.Border.BorderThicknessProperty, new Wpf.Thickness(0.85));
        dropBd.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(8));
        dropBd.SetValue(WpfControls.Border.PaddingProperty, new Wpf.Thickness(2));
        dropBd.SetValue(Wpf.FrameworkElement.MarginProperty, new Wpf.Thickness(0, 2, 0, 0));
        dropBd.SetBinding(Wpf.FrameworkElement.MinWidthProperty, new WpfData.Binding("ActualWidth")
        {
            RelativeSource = WpfData.RelativeSource.TemplatedParent
        });
        dropBd.SetValue(Wpf.FrameworkElement.MaxHeightProperty, 240.0);

        var scroll = new Wpf.FrameworkElementFactory(typeof(WpfControls.ScrollViewer));
        scroll.SetValue(WpfControls.ScrollViewer.VerticalScrollBarVisibilityProperty, WpfControls.ScrollBarVisibility.Auto);
        var items = new Wpf.FrameworkElementFactory(typeof(WpfControls.ItemsPresenter));
        scroll.AppendChild(items);
        dropBd.AppendChild(scroll);
        popup.AppendChild(dropBd);
        rootGrid.AppendChild(popup);

        cbTemplate.VisualTree = rootGrid;

        var itemTemplate = new WpfControls.ControlTemplate(typeof(WpfControls.ComboBoxItem));
        var itemBd = new Wpf.FrameworkElementFactory(typeof(WpfControls.Border)) { Name = "ibd" };
        itemBd.SetValue(WpfControls.Border.CornerRadiusProperty, new Wpf.CornerRadius(5));
        itemBd.SetValue(WpfControls.Border.PaddingProperty, new Wpf.Thickness(8, 5, 8, 5));
        itemBd.SetValue(WpfControls.Border.BackgroundProperty, TransparentBrush);
        var itemCp = new Wpf.FrameworkElementFactory(typeof(WpfControls.ContentPresenter));
        itemBd.AppendChild(itemCp);
        itemTemplate.VisualTree = itemBd;

        var itemHover = new Wpf.Trigger { Property = WpfControls.ComboBoxItem.IsHighlightedProperty, Value = true };
        itemHover.Setters.Add(new Wpf.Setter(WpfControls.Border.BackgroundProperty, AccentBlueBrush, "ibd"));
        itemTemplate.Triggers.Add(itemHover);

        var itemStyle = new Wpf.Style(typeof(WpfControls.ComboBoxItem));
        itemStyle.Setters.Add(new Wpf.Setter(WpfControls.Control.ForegroundProperty, TextPrimaryBrush));
        itemStyle.Setters.Add(new Wpf.Setter(WpfControls.Control.FontFamilyProperty, UiFont));
        itemStyle.Setters.Add(new Wpf.Setter(WpfControls.Control.FontSizeProperty, fontSize));
        itemStyle.Setters.Add(new Wpf.Setter(WpfControls.Control.TemplateProperty, itemTemplate));
        itemStyle.Setters.Add(new Wpf.Setter(Wpf.FrameworkElement.CursorProperty, WpfInput.Cursors.Hand));

        return new WpfControls.ComboBox
        {
            Template = cbTemplate,
            ItemContainerStyle = itemStyle,
            Foreground = TextPrimaryBrush,
            FontFamily = UiFont,
            FontSize = fontSize,
            Height = height,
            Cursor = WpfInput.Cursors.Hand,
            VerticalAlignment = Wpf.VerticalAlignment.Center
        };
    }

    public static WpfControls.Border MakeDivider(double verticalMargin = 2) =>
        new()
        {
            Height = 1,
            Background = HexBrush("#14FFFFFF"),
            Margin = new Wpf.Thickness(0, verticalMargin, 0, verticalMargin)
        };

    // MARK: - Self-Contained Win32 P/Invoke

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        public static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        public static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromRect(ref NativeRect lprc, uint dwFlags);

        [DllImport("shcore.dll")]
        public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AttachConsole(uint dwProcessId);
    }
}
