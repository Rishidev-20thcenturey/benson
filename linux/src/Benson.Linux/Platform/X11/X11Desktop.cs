using Benson.Core.Models;

namespace Benson.Linux.Platform.X11;

/// <summary>A top-level window as the window manager reports it (EWMH).</summary>
internal sealed record X11WindowInfo(nuint Id, int Pid, string Title, string WmInstance, string WmClass, RectD? Frame, bool Hidden);

/// <summary>
/// Window manager queries and requests over EWMH: the active window, the stacking list, activation,
/// closing, maximizing and moving. Works with GNOME (Mutter), KDE (KWin), Xfce, MATE, Cinnamon and others.
/// </summary>
internal sealed class X11Desktop : IDisposable
{
    private readonly X11Connection _conn;

    public X11Desktop(X11Connection conn)
    {
        _conn = conn;
    }

    public X11Connection Connection => _conn;

    public nuint ActiveWindow()
    {
        var active = _conn.GetWindowCardinal(_conn.Root, "_NET_ACTIVE_WINDOW", Xlib.XA_WINDOW);
        if (active is { } a && a != 0) return a;
        lock (_conn.Sync)
        {
            Xlib.XGetInputFocus(_conn.Display, out nuint focus, out _);
            return focus > 1 ? focus : 0;
        }
    }

    public int WindowPid(nuint window)
    {
        if (window == 0) return 0;
        var pid = _conn.GetWindowCardinal(window, "_NET_WM_PID", Xlib.XA_CARDINAL);
        return pid is { } p ? (int)p : 0;
    }

    public X11WindowInfo? Describe(nuint window)
    {
        if (window == 0) return null;
        var (inst, cls) = _conn.GetWmClass(window);
        var states = _conn.GetWindowArrayProperty(window, "_NET_WM_STATE", Xlib.XA_ATOM);
        bool hidden = states.Contains(_conn.Atom("_NET_WM_STATE_HIDDEN"));
        return new X11WindowInfo(window, WindowPid(window), _conn.GetWindowTitle(window), inst, cls, _conn.GetWindowFrameRect(window), hidden);
    }

    /// <summary>Managed top-level windows, bottom to top.</summary>
    public List<nuint> StackingOrder()
    {
        var list = _conn.GetWindowArrayProperty(_conn.Root, "_NET_CLIENT_LIST_STACKING", Xlib.XA_WINDOW);
        if (list.Length == 0) list = _conn.GetWindowArrayProperty(_conn.Root, "_NET_CLIENT_LIST", Xlib.XA_WINDOW);
        return list.ToList();
    }

    /// <summary>Visible windows from top to bottom, optionally filtered.</summary>
    public List<X11WindowInfo> VisibleWindowsTopDown(Func<X11WindowInfo, bool>? filter = null)
    {
        var result = new List<X11WindowInfo>();
        var stack = StackingOrder();
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            var info = Describe(stack[i]);
            if (info is null || info.Hidden || info.Frame is not { Width: > 1, Height: > 1 }) continue;
            if (filter is null || filter(info)) result.Add(info);
        }
        return result;
    }

    public void Activate(nuint window)
    {
        if (window == 0) return;
        // Un-minimize first, then ask the window manager to focus it (source 2 = pager, which WMs honour).
        _conn.SendClientMessage(window, "_NET_WM_STATE", 0, (nint)_conn.Atom("_NET_WM_STATE_HIDDEN"), 0, 2);
        _conn.SendClientMessage(window, "_NET_ACTIVE_WINDOW", 2, 0, 0);
    }

    public void Close(nuint window)
    {
        if (window == 0) return;
        _conn.SendClientMessage(window, "_NET_CLOSE_WINDOW", 0, 2);
    }

    public void SetMaximized(nuint window, bool maximized)
    {
        if (window == 0) return;
        nint action = maximized ? 1 : 0; // _NET_WM_STATE_ADD / _REMOVE
        _conn.SendClientMessage(window, "_NET_WM_STATE", action,
            (nint)_conn.Atom("_NET_WM_STATE_MAXIMIZED_VERT"), (nint)_conn.Atom("_NET_WM_STATE_MAXIMIZED_HORZ"), 2);
    }

    public bool IsMaximized(nuint window)
    {
        var states = _conn.GetWindowArrayProperty(window, "_NET_WM_STATE", Xlib.XA_ATOM);
        return states.Contains(_conn.Atom("_NET_WM_STATE_MAXIMIZED_VERT")) && states.Contains(_conn.Atom("_NET_WM_STATE_MAXIMIZED_HORZ"));
    }

    /// <summary>Moves and resizes the outer frame (gravity static, source pager).</summary>
    public void MoveResize(nuint window, RectD frame)
    {
        if (window == 0) return;
        SetMaximized(window, false);
        // flags: x, y, width, height present (bits 8-11), gravity NorthWest (1), source indication pager (2 << 12).
        nint flags = 1 | (1 << 8) | (1 << 9) | (1 << 10) | (1 << 11) | (2 << 12);
        _conn.SendClientMessage(window, "_NET_MOVERESIZE_WINDOW", flags,
            (nint)Math.Round(frame.X), (nint)Math.Round(frame.Y), (nint)Math.Round(frame.Width), (nint)Math.Round(frame.Height));
    }

    /// <summary>Usable desktop area (excludes panels and docks) for the current desktop.</summary>
    public RectD? WorkArea()
    {
        var area = _conn.GetWindowArrayProperty(_conn.Root, "_NET_WORKAREA", Xlib.XA_CARDINAL);
        if (area.Length < 4) return null;
        var current = _conn.GetWindowCardinal(_conn.Root, "_NET_CURRENT_DESKTOP", Xlib.XA_CARDINAL) ?? 0;
        int idx = (int)Math.Min(current, (nuint)(area.Length / 4 - 1)) * 4;
        return new RectD((long)area[idx], (long)area[idx + 1], (long)area[idx + 2], (long)area[idx + 3]);
    }

    public string? WindowManagerName()
    {
        var check = _conn.GetWindowCardinal(_conn.Root, "_NET_SUPPORTING_WM_CHECK", Xlib.XA_WINDOW);
        return check is { } w && w != 0 ? _conn.GetWindowString(w, "_NET_WM_NAME", utf8: true) : null;
    }

    public void Dispose() => _conn.Dispose();
}
