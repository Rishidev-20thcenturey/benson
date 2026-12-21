using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Benson.Linux.Platform.X11;

namespace Benson.Linux.UI;

/// <summary>Colors and small builders shared by Benson's Linux windows (same palette as the Windows app).</summary>
internal static class UiKit
{
    public static IBrush Hex(string hex) => new SolidColorBrush(Color.Parse(hex));

    public static readonly IBrush Black = Hex("#FF000000");
    public static readonly IBrush White = Brushes.White;
    public static readonly IBrush Transparent = Brushes.Transparent;
    public static readonly IBrush Muted = Hex("#99FFFFFF");
    public static readonly IBrush Faint = Hex("#5CFFFFFF");
    public static readonly IBrush Hairline = Hex("#24FFFFFF");
    public static readonly IBrush Accent = Hex("#FF5BC7FF");
    public static readonly IBrush Amber = Hex("#FFFFB340");
    public static readonly IBrush ErrorText = Hex("#FFFFB4B7");
    public static readonly IBrush ErrorBorder = Hex("#66FF5A5F");
    public static readonly IBrush AmberBorder = Hex("#66FFB340");
    public static readonly IBrush PanelBg = Hex("#FF16171B");
    public static readonly IBrush CardBg = Hex("#FF1E2026");
    public static readonly IBrush FieldBg = Hex("#FF262931");

    public static TextBlock Text(string text, double size = 12.5, IBrush? fg = null, FontWeight weight = FontWeight.Normal, bool wrap = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = fg ?? White,
        FontWeight = weight,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };

    public static Button Button(string label, Action onClick, bool primary = false, bool destructive = false, string? tip = null)
    {
        var b = new Button
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(10, 4),
            CornerRadius = new CornerRadius(7),
            Background = primary ? Hex("#FF3B82F6") : destructive ? Hex("#33FF5A5F") : Hex("#22FFFFFF"),
            Foreground = destructive ? ErrorText : White,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (tip is not null) ToolTip.SetTip(b, tip);
        b.Click += (_, _) =>
        {
            try { onClick(); } catch { }
        };
        return b;
    }

    public static Border Section(string title, params Control[] rows)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Text(title, 13.5, White, FontWeight.SemiBold));
        foreach (var r in rows) stack.Children.Add(r);
        return new Border
        {
            Background = CardBg,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack
        };
    }

    /// <summary>A label on the left and a control on the right, with an optional explanation below.</summary>
    public static Control Row(string label, Control control, string? detail = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Text(label, 12.5));
        if (detail is not null) left.Children.Add(Text(detail, 11, Muted, wrap: true));
        grid.Children.Add(left);
        Grid.SetColumn(control, 1);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(12, 0, 0, 0);
        grid.Children.Add(control);
        return grid;
    }

    public static ToggleSwitch Toggle(bool value, Action<bool> onChange)
    {
        var t = new ToggleSwitch { IsChecked = value, OnContent = string.Empty, OffContent = string.Empty, MinWidth = 0 };
        t.IsCheckedChanged += (_, _) =>
        {
            try { onChange(t.IsChecked == true); } catch { }
        };
        return t;
    }

    public static ComboBox Combo<T>(IEnumerable<(T Value, string Label)> items, T selected, Action<T> onChange) where T : notnull
    {
        var list = items.ToList();
        var combo = new ComboBox { MinWidth = 190, FontSize = 12 };
        foreach (var (_, label) in list) combo.Items.Add(new ComboBoxItem { Content = label });
        int idx = list.FindIndex(i => EqualityComparer<T>.Default.Equals(i.Value, selected));
        combo.SelectedIndex = idx >= 0 ? idx : 0;
        combo.SelectionChanged += (_, _) =>
        {
            int i = combo.SelectedIndex;
            if (i >= 0 && i < list.Count)
            {
                try { onChange(list[i].Value); } catch { }
            }
        };
        return combo;
    }

    public static Geometry Geo(string data) => Geometry.Parse(data);
}

/// <summary>
/// X11 properties for Benson's own windows (Avalonia runs on X11, or XWayland on Wayland sessions):
/// window type, keep-above and skip-taskbar states, click-through input shape and compositor opacity.
/// </summary>
internal static unsafe class WindowHints
{
    private static readonly Lazy<X11Connection?> Conn = new(X11Connection.TryOpen);

    public static nuint Xid(Window w)
    {
        try
        {
            var h = w.TryGetPlatformHandle();
            return h is null ? 0 : (nuint)(long)h.Handle;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Sets _NET_WM_WINDOW_TYPE (for example NOTIFICATION) before the window is shown.</summary>
    public static void SetWindowType(Window w, string type)
    {
        var c = Conn.Value;
        nuint xid = Xid(w);
        if (c is null || xid == 0) return;
        lock (c.Sync)
        {
            nuint atom = c.Atom($"_NET_WM_WINDOW_TYPE_{type}");
            nuint prop = c.Atom("_NET_WM_WINDOW_TYPE");
            Xlib.XChangeProperty(c.Display, xid, prop, Xlib.XA_ATOM, 32, Xlib.PropModeReplace, (byte*)&atom, 1);
            Xlib.XFlush(c.Display);
        }
    }

    /// <summary>Lets every click pass through the window (an empty XShape input region), or restores normal input.</summary>
    public static void SetClickThrough(Window w, bool clickThrough)
    {
        var c = Conn.Value;
        nuint xid = Xid(w);
        if (c is null || xid == 0) return;
        try
        {
            lock (c.Sync)
            {
                if (Xlib.XShapeQueryExtension(c.Display, out _, out _) == 0) return;
                if (clickThrough)
                {
                    Xlib.XShapeCombineRectangles(c.Display, xid, Xlib.ShapeInput, 0, 0, null, 0, Xlib.ShapeSet, 0);
                }
                else
                {
                    var r = new Xlib.XRectangle { x = 0, y = 0, width = 32767, height = 32767 };
                    Xlib.XShapeCombineRectangles(c.Display, xid, Xlib.ShapeInput, 0, 0, &r, 1, Xlib.ShapeSet, 0);
                }
                Xlib.XFlush(c.Display);
            }
        }
        catch
        {
        }
    }

    /// <summary>Window opacity through the compositor (_NET_WM_WINDOW_OPACITY); 1 removes the property.</summary>
    public static void SetOpacity(Window w, double opacity)
    {
        var c = Conn.Value;
        nuint xid = Xid(w);
        if (c is null || xid == 0) return;
        lock (c.Sync)
        {
            nuint prop = c.Atom("_NET_WM_WINDOW_OPACITY");
            if (opacity >= 0.999)
            {
                Xlib.XDeleteProperty(c.Display, xid, prop);
            }
            else
            {
                nuint value = (nuint)(Math.Clamp(opacity, 0, 1) * 0xFFFFFFFFu);
                Xlib.XChangeProperty(c.Display, xid, prop, Xlib.XA_CARDINAL, 32, Xlib.PropModeReplace, (byte*)&value, 1);
            }
            Xlib.XFlush(c.Display);
        }
    }

    /// <summary>True when a compositing manager runs, which transparent overlays need (otherwise they would cover the screen in black).</summary>
    public static bool HasCompositor()
    {
        var c = Conn.Value;
        if (c is null) return false;
        lock (c.Sync)
        {
            nuint sel = c.Atom($"_NET_WM_CM_S{c.Screen}");
            return Xlib.XGetSelectionOwner(c.Display, sel) != 0;
        }
    }

    public static nuint ActiveWindow()
    {
        var c = Conn.Value;
        return c?.GetWindowCardinal(c.Root, "_NET_ACTIVE_WINDOW", Xlib.XA_WINDOW) ?? 0;
    }

    /// <summary>Focuses a window through the window manager (pager source, which focus-stealing prevention allows).</summary>
    public static void Activate(nuint xid)
    {
        var c = Conn.Value;
        if (c is null || xid == 0) return;
        c.SendClientMessage(xid, "_NET_ACTIVE_WINDOW", 2, 0, 0);
    }
}
