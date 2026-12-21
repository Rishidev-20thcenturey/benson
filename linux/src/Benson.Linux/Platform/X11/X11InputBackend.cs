using Benson.Core.Models;
using Benson.Linux.Platform.Input;

namespace Benson.Linux.Platform.X11;

/// <summary>
/// Synthetic input through the XTest extension. Characters missing from the current layout are typed by
/// briefly mapping a spare keycode to the keysym (the method xdotool uses), and the spare keycodes are
/// restored when typing ends.
/// </summary>
internal sealed unsafe class X11InputBackend : IInputBackend
{
    private const int MaxScratchKeycodes = 8;

    private readonly X11Connection _conn;
    private readonly bool _hasXTest;
    private Dictionary<uint, (byte Keycode, int Level)> _keymap = new();
    private List<byte> _spareKeycodes = new();
    private readonly List<(byte Keycode, uint Keysym)> _scratchInUse = new();
    private int _keysymsPerKeycode;
    private int _minKeycode;
    private long _keymapLoadedAt;
    private bool _disposed;

    public X11InputBackend(X11Connection conn)
    {
        _conn = conn;
        lock (_conn.Sync)
        {
            _hasXTest = Xlib.XTestQueryExtension(_conn.Display, out _, out _, out _, out _) != 0;
        }
        ReloadKeymap();
    }

    public string Name => "X11 (XTest)";
    public bool IsAvailable => _hasXTest && !_disposed;

    public PointD PointerPosition() => _conn.PointerPosition(out _);

    public bool IsCapsLockOn()
    {
        _conn.PointerPosition(out uint mask);
        return (mask & Xlib.LockMask) != 0;
    }

    public void MovePointer(PointD point)
    {
        if (!IsAvailable) return;
        lock (_conn.Sync)
        {
            Xlib.XTestFakeMotionEvent(_conn.Display, _conn.Screen, (int)Math.Round(point.X), (int)Math.Round(point.Y), 0);
            Xlib.XFlush(_conn.Display);
        }
    }

    public void Button(int button, bool down)
    {
        if (!IsAvailable || button is < 1 or > 9) return;
        lock (_conn.Sync)
        {
            Xlib.XTestFakeButtonEvent(_conn.Display, (uint)button, down ? 1 : 0, 0);
            Xlib.XFlush(_conn.Display);
        }
    }

    public void Scroll(int verticalClicks, int horizontalClicks)
    {
        if (!IsAvailable) return;
        lock (_conn.Sync)
        {
            // X11 wheel buttons: 4 up, 5 down, 6 left, 7 right.
            uint vButton = verticalClicks > 0 ? 4u : 5u;
            for (int i = 0; i < Math.Min(Math.Abs(verticalClicks), 200); i++)
            {
                Xlib.XTestFakeButtonEvent(_conn.Display, vButton, 1, 0);
                Xlib.XTestFakeButtonEvent(_conn.Display, vButton, 0, 0);
            }
            uint hButton = horizontalClicks > 0 ? 6u : 7u;
            for (int i = 0; i < Math.Min(Math.Abs(horizontalClicks), 200); i++)
            {
                Xlib.XTestFakeButtonEvent(_conn.Display, hButton, 1, 0);
                Xlib.XTestFakeButtonEvent(_conn.Display, hButton, 0, 0);
            }
            Xlib.XFlush(_conn.Display);
        }
    }

    public void Key(uint keysym, bool down)
    {
        if (!IsAvailable || keysym == 0) return;
        byte keycode = KeycodeFor(keysym, out _);
        if (keycode == 0) keycode = MapScratch(keysym);
        if (keycode == 0) return;
        lock (_conn.Sync)
        {
            Xlib.XTestFakeKeyEvent(_conn.Display, keycode, down ? 1 : 0, 0);
            Xlib.XFlush(_conn.Display);
        }
    }

    public void TypeCodePoint(int codePoint)
    {
        if (!IsAvailable) return;
        uint keysym = KeySyms.ForCodePoint(codePoint);
        if (keysym == 0) return;
        if (Environment.TickCount64 - _keymapLoadedAt > 3000 && _scratchInUse.Count == 0) ReloadKeymap();

        byte keycode = KeycodeFor(keysym, out int level);
        bool needShift = level == 1;
        if (keycode == 0 || level > 1)
        {
            keycode = MapScratch(keysym);
            needShift = false;
        }
        if (keycode == 0) return;

        lock (_conn.Sync)
        {
            byte shiftCode = needShift ? Xlib.XKeysymToKeycode(_conn.Display, KeySyms.ShiftL) : (byte)0;
            if (shiftCode != 0) Xlib.XTestFakeKeyEvent(_conn.Display, shiftCode, 1, 0);
            Xlib.XTestFakeKeyEvent(_conn.Display, keycode, 1, 0);
            Xlib.XTestFakeKeyEvent(_conn.Display, keycode, 0, 0);
            if (shiftCode != 0) Xlib.XTestFakeKeyEvent(_conn.Display, shiftCode, 0, 0);
            Xlib.XSync(_conn.Display, 0);
        }
    }

    public void EndTyping()
    {
        if (_scratchInUse.Count == 0) return;
        // Give the focused app a moment to process the last remapped key before the mapping disappears.
        Thread.Sleep(40);
        lock (_conn.Sync)
        {
            foreach (var (code, _) in _scratchInUse)
                SetKeycodeMapping(code, 0);
            Xlib.XSync(_conn.Display, 0);
        }
        _scratchInUse.Clear();
    }

    public void Flush()
    {
        lock (_conn.Sync) Xlib.XSync(_conn.Display, 0);
    }

    private byte KeycodeFor(uint keysym, out int level)
    {
        if (_keymap.TryGetValue(keysym, out var entry))
        {
            level = entry.Level;
            return entry.Keycode;
        }
        foreach (var (code, sym) in _scratchInUse)
        {
            if (sym == keysym)
            {
                level = 0;
                return code;
            }
        }
        level = -1;
        return 0;
    }

    private byte MapScratch(uint keysym)
    {
        foreach (var (code, sym) in _scratchInUse)
            if (sym == keysym) return code;

        byte keycode;
        if (_scratchInUse.Count < Math.Min(MaxScratchKeycodes, _spareKeycodes.Count))
        {
            keycode = _spareKeycodes[_scratchInUse.Count];
        }
        else if (_scratchInUse.Count > 0)
        {
            // Reuse the oldest slot; wait so the app has read the previous character first.
            Thread.Sleep(25);
            keycode = _scratchInUse[0].Keycode;
            _scratchInUse.RemoveAt(0);
        }
        else
        {
            return 0;
        }

        lock (_conn.Sync)
        {
            SetKeycodeMapping(keycode, keysym);
            Xlib.XSync(_conn.Display, 0);
        }
        _scratchInUse.Add((keycode, keysym));
        // Clients refresh their keymap on MappingNotify; a short pause avoids the first press using the old map.
        Thread.Sleep(12);
        return keycode;
    }

    private void SetKeycodeMapping(byte keycode, uint keysym)
    {
        int per = Math.Max(1, _keysymsPerKeycode);
        nuint* syms = stackalloc nuint[per];
        for (int i = 0; i < per; i++) syms[i] = i < 2 ? keysym : 0;
        Xlib.XChangeKeyboardMapping(_conn.Display, keycode, per, syms, 1);
    }

    private void ReloadKeymap()
    {
        var map = new Dictionary<uint, (byte, int)>();
        var spare = new List<byte>();
        lock (_conn.Sync)
        {
            Xlib.XDisplayKeycodes(_conn.Display, out int min, out int max);
            _minKeycode = min;
            int count = max - min + 1;
            IntPtr p = Xlib.XGetKeyboardMapping(_conn.Display, (byte)min, count, out int per);
            if (p == IntPtr.Zero) return;
            try
            {
                _keysymsPerKeycode = per;
                var syms = (nuint*)p;
                // Walk from high keycodes down so spare keycodes come from the top of the range.
                for (int k = 0; k < count; k++)
                {
                    bool empty = true;
                    for (int level = 0; level < per; level++)
                    {
                        uint sym = (uint)syms[k * per + level];
                        if (sym == 0) continue;
                        empty = false;
                        if (level <= 1 && !map.ContainsKey(sym))
                            map[sym] = ((byte)(min + k), level);
                    }
                    if (empty && min + k > 8) spare.Add((byte)(min + k));
                }
            }
            finally
            {
                Xlib.XFree(p);
            }
        }
        spare.Reverse();
        _keymap = map;
        // Keep any keycode currently remapped by Benson out of the spare list order change.
        _spareKeycodes = spare;
        _keymapLoadedAt = Environment.TickCount64;
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { EndTyping(); } catch { }
        _disposed = true;
    }
}
