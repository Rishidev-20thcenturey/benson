using Benson.Core.Models;

namespace Benson.Linux.Platform.Input;

/// <summary>Low-level synthetic input. X11 uses XTest; Wayland uses the RemoteDesktop portal.</summary>
internal interface IInputBackend : IDisposable
{
    string Name { get; }
    bool IsAvailable { get; }
    PointD PointerPosition();
    void MovePointer(PointD point);
    /// <summary>1 = left, 2 = middle, 3 = right.</summary>
    void Button(int button, bool down);
    /// <summary>Wheel clicks. Positive vertical scrolls up, positive horizontal scrolls left (the Windows convention).</summary>
    void Scroll(int verticalClicks, int horizontalClicks);
    void Key(uint keysym, bool down);
    /// <summary>Types one character, adding Shift or a temporary key mapping when the layout needs it.</summary>
    void TypeCodePoint(int codePoint);
    /// <summary>Called after a burst of typing so temporary key mappings can be restored.</summary>
    void EndTyping();
    void Flush();
    bool IsCapsLockOn();
}

/// <summary>Global input observation: hotkeys, Esc twice, push-to-talk and human mouse movement.</summary>
internal interface IInputMonitor : IDisposable
{
    string Name { get; }
    /// <summary>True when the monitor sees input from every app (X11), false when only some events arrive (Wayland).</summary>
    bool SeesGlobalInput { get; }
    /// <summary>Pointer movement is only reported while this is true (it is only needed while Benson acts).</summary>
    bool ReportPointerMotion { get; set; }
    event Action<MonitorKey, bool>? KeyChanged;
    event Action<PointD>? HumanPointerMoved;
    event Action<PointD>? HumanButtonPressed;
    event Action<HotkeyId>? HotkeyPressed;
    void Start();
    void Stop();
    /// <summary>Registers the global shortcuts. Returns the ones the desktop refused (taken by another app).</summary>
    IReadOnlyList<HotkeyId> SetHotkeys(IReadOnlyList<HotkeyBinding> bindings);
}

internal enum MonitorKey
{
    Other,
    Escape,
    ControlLeft,
    ControlRight,
    AltLeft,
    AltRight,
    ShiftLeft,
    ShiftRight,
    SuperLeft,
    SuperRight,
    F13
}

internal enum HotkeyId
{
    CommandBar,
    Abort
}

/// <summary>A global shortcut: one key plus exact modifiers.</summary>
internal sealed record HotkeyBinding(HotkeyId Id, uint Keysym, bool Ctrl, bool Alt, bool Shift, bool Super)
{
    public string Display
    {
        get
        {
            var parts = new List<string>(4);
            if (Ctrl) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            if (Super) parts.Add("Super");
            parts.Add(Keysym switch
            {
                KeySyms.Space => "Space",
                KeySyms.Escape => "Esc",
                _ => Keysym is >= 0x20 and <= 0x7e ? ((char)Keysym).ToString().ToUpperInvariant() : $"0x{Keysym:x}"
            });
            return string.Join(" + ", parts);
        }
    }
}
