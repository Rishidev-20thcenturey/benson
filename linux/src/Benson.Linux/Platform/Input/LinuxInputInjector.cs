using Benson.Core.Abstractions;
using Benson.Core.Models;

namespace Benson.Linux.Platform.Input;

/// <summary>
/// Benson's hands on Linux. Same behaviour as the Windows injector (eased glides, click bursts,
/// chat-safe newlines, human-takeover detection, Esc twice, push-to-talk) on top of a backend:
/// XTest on X11 or the RemoteDesktop portal on Wayland.
/// </summary>
internal sealed class LinuxInputInjector : IInputInjector
{
    private static readonly uint[] AllModifiers =
    [
        KeySyms.ShiftL, 0xffe2, KeySyms.ControlL, KeySyms.ControlR, KeySyms.AltL, KeySyms.AltR, KeySyms.SuperL, 0xffec, KeySyms.IsoLevel3Shift
    ];

    private readonly IInputBackend _backend;
    private readonly IInputMonitor? _monitor;
    private readonly object _stateLock = new();
    private readonly object _typingLock = new();
    private volatile Func<bool> _secureInputProvider = static () => false;
    private volatile Func<(string App, string Process, string Title)>? _frontmostProvider;

    private bool _isAgentActing;
    private ulong _actingGeneration;
    private PointD? _lastSyntheticPoint;
    private long _lastSyntheticTickMs;
    private long _lastEscapeTickMs;
    private bool _monitorStarted;
    private bool _disposed;

    private CommandBarHotkey _commandBarHotkey = CommandBarHotkey.CtrlShiftSpace;
    private AbortHotkey _abortHotkey = AbortHotkey.AltEsc;
    private PushToTalkTrigger _pttTrigger = PushToTalkTrigger.Off;
    private bool _pttIsDown;
    private bool _rightCtrlHeld, _rightAltHeld, _f13Held, _leftCtrlHeld, _leftAltHeld, _superHeld;

    public event Action? DoubleEscapeAbort;
    public event Action? ManualWakeHotkey;
    public event Action? HumanMouseOverride;
    public event Action<PointD>? CursorGlideFrame;
    public event Action? PushToTalkDown;
    public event Action? PushToTalkUp;
    public event Action<PointD>? UserClickObserved;

    /// <summary>Shortcuts the desktop refused because another app owns them. They still work passively on X11.</summary>
    public IReadOnlyList<HotkeyId> RefusedHotkeys { get; private set; } = Array.Empty<HotkeyId>();

    public string BackendName => _backend.Name;
    public string? MonitorName => _monitor?.Name;
    public bool HasGlobalMonitor => _monitor?.SeesGlobalInput == true;
    public bool IsAvailable => _backend.IsAvailable;

    public LinuxInputInjector(IInputBackend backend, IInputMonitor? monitor)
    {
        _backend = backend;
        _monitor = monitor;
        if (_monitor is not null)
        {
            _monitor.KeyChanged += OnKeyChanged;
            _monitor.HumanPointerMoved += OnHumanPointerMoved;
            _monitor.HumanButtonPressed += OnHumanButton;
            _monitor.HotkeyPressed += OnHotkey;
        }
    }

    public void SetSecureInputProvider(Func<bool> provider) => _secureInputProvider = provider ?? (static () => false);

    public void SetFrontmostProvider(Func<(string App, string Process, string Title)> provider) => _frontmostProvider = provider;

    private bool IsSecureInputActive()
    {
        try { return _secureInputProvider(); }
        catch { return true; }
    }

    public bool IsCurrentlyActing
    {
        get { lock (_stateLock) return _isAgentActing; }
    }

    public ulong BeginAgentActing()
    {
        lock (_stateLock)
        {
            _actingGeneration++;
            _isAgentActing = true;
            if (_monitor is not null) _monitor.ReportPointerMotion = true;
            return _actingGeneration;
        }
    }

    public void EndAgentActing(ulong token)
    {
        lock (_stateLock)
        {
            if (_actingGeneration != token) return;
            _isAgentActing = false;
            _lastSyntheticPoint = null;
            if (_monitor is not null) _monitor.ReportPointerMotion = false;
        }
    }

    public void SetAgentActing(bool acting)
    {
        lock (_stateLock)
        {
            _actingGeneration++;
            _isAgentActing = acting;
            if (!acting) _lastSyntheticPoint = null;
            if (_monitor is not null) _monitor.ReportPointerMotion = acting;
        }
    }

    public void UpdateHotkeys(CommandBarHotkey commandBar, AbortHotkey abort, PushToTalkTrigger pushToTalk)
    {
        bool emitPttUp = false;
        lock (_stateLock)
        {
            _commandBarHotkey = commandBar;
            _abortHotkey = abort;
            _pttTrigger = pushToTalk;
            if (pushToTalk == PushToTalkTrigger.Off && _pttIsDown)
            {
                _pttIsDown = false;
                emitPttUp = true;
            }
        }
        if (emitPttUp) Dispatch(PushToTalkUp);
        if (_monitor is not null && _monitorStarted)
            RefusedHotkeys = _monitor.SetHotkeys(HotkeyBindingsFor(commandBar, abort));
    }

    public static IReadOnlyList<HotkeyBinding> HotkeyBindingsFor(CommandBarHotkey commandBar, AbortHotkey abort)
    {
        var list = new List<HotkeyBinding>(2)
        {
            commandBar switch
            {
                CommandBarHotkey.AltSpace => new HotkeyBinding(HotkeyId.CommandBar, KeySyms.Space, Ctrl: false, Alt: true, Shift: false, Super: false),
                CommandBarHotkey.CtrlSpace => new HotkeyBinding(HotkeyId.CommandBar, KeySyms.Space, Ctrl: true, Alt: false, Shift: false, Super: false),
                CommandBarHotkey.AltJ => new HotkeyBinding(HotkeyId.CommandBar, 'j', Ctrl: false, Alt: true, Shift: false, Super: false),
                _ => new HotkeyBinding(HotkeyId.CommandBar, KeySyms.Space, Ctrl: true, Alt: false, Shift: true, Super: false)
            }
        };
        switch (abort)
        {
            case AbortHotkey.AltEsc:
                list.Add(new HotkeyBinding(HotkeyId.Abort, KeySyms.Escape, Ctrl: false, Alt: true, Shift: false, Super: false));
                break;
            case AbortHotkey.CtrlEsc:
                list.Add(new HotkeyBinding(HotkeyId.Abort, KeySyms.Escape, Ctrl: true, Alt: false, Shift: false, Super: false));
                break;
        }
        return list;
    }

    public void StartHardwareMonitor()
    {
        if (_monitor is null || _disposed) return;
        lock (_stateLock)
        {
            if (_monitorStarted) return;
            _monitorStarted = true;
        }
        try
        {
            _monitor.Start();
            RefusedHotkeys = _monitor.SetHotkeys(HotkeyBindingsFor(_commandBarHotkey, _abortHotkey));
        }
        catch
        {
            lock (_stateLock) _monitorStarted = false;
        }
    }

    public void StopHardwareMonitor()
    {
        if (_monitor is null) return;
        lock (_stateLock)
        {
            if (!_monitorStarted) return;
            _monitorStarted = false;
        }
        try { _monitor.Stop(); } catch { }
    }

    public PointD CurrentMouseLocation()
    {
        try { return _backend.PointerPosition(); }
        catch { return PointD.Zero; }
    }

    public Task GlideMouseAsync(PointD target, CancellationToken ct = default) =>
        GlideMouseInternalAsync(target, maxDurationMs: 38, ct);

    public async Task ClickAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default)
    {
        await GlideMouseInternalAsync(point, maxDurationMs: 38, ct).ConfigureAwait(false);
        await Task.Delay(6, ct).ConfigureAwait(false);
        await PerformClickBurstAsync(point, rightClick, doubleClick, ct).ConfigureAwait(false);
    }

    public async Task ClickPreservingCursorAsync(PointD point, bool rightClick = false, bool doubleClick = false, CancellationToken ct = default)
    {
        PointD saved = CurrentMouseLocation();
        EmitGlideFrame(point);
        MoveMouseImmediate(point);
        await Task.Delay(6, ct).ConfigureAwait(false);
        await PerformClickBurstAsync(point, rightClick, doubleClick, ct).ConfigureAwait(false);
        await Task.Delay(25, ct).ConfigureAwait(false);
        MoveMouseImmediate(saved);
    }

    public async Task HoverAsync(PointD point, bool preserveCursor = false, CancellationToken ct = default)
    {
        if (preserveCursor)
        {
            PointD saved = CurrentMouseLocation();
            EmitGlideFrame(point);
            MoveMouseImmediate(point);
            await Task.Delay(140, ct).ConfigureAwait(false);
            MoveMouseImmediate(saved);
            return;
        }
        await GlideMouseInternalAsync(point, maxDurationMs: 38, ct).ConfigureAwait(false);
    }

    public async Task DragAsync(PointD start, PointD end, bool preserveCursor = false, CancellationToken ct = default)
    {
        PointD saved = preserveCursor ? CurrentMouseLocation() : PointD.Zero;
        if (preserveCursor)
        {
            EmitGlideFrame(start);
            MoveMouseImmediate(start);
            await Task.Delay(14, ct).ConfigureAwait(false);
        }
        else
        {
            await GlideMouseInternalAsync(start, maxDurationMs: 80, ct).ConfigureAwait(false);
            await Task.Delay(18, ct).ConfigureAwait(false);
        }

        PointD lastPoint = start;
        bool leftDown = false;
        try
        {
            RecordSyntheticPoint(start);
            _backend.Button(1, true);
            leftDown = true;
            await Task.Delay(45, ct).ConfigureAwait(false);

            const int steps = 14;
            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                double t = (double)i / steps;
                var p = new PointD(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t);
                lastPoint = p;
                MoveMouseImmediate(p);
                EmitGlideFrame(p);
                await Task.Delay(12, ct).ConfigureAwait(false);
            }

            lastPoint = end;
            await Task.Delay(35, ct).ConfigureAwait(false);
            RecordSyntheticPoint(end);
            _backend.Button(1, false);
            leftDown = false;
        }
        finally
        {
            if (leftDown)
            {
                try
                {
                    RecordSyntheticPoint(lastPoint);
                    _backend.Button(1, false);
                }
                catch { }
            }
        }

        if (preserveCursor)
        {
            await Task.Delay(25, ct).ConfigureAwait(false);
            MoveMouseImmediate(saved);
        }
    }

    /// <summary>Line counts become wheel clicks: one click is about three lines in GTK, Qt and Chromium.</summary>
    public static int LinesToWheelClicks(int lines) =>
        lines == 0 ? 0 : Math.Sign(lines) * Math.Max(1, (int)Math.Round(Math.Abs(lines) / 3.0));

    /// <summary>One wheel click scrolls roughly 50 px in GTK and Chromium on Linux.</summary>
    public const double PixelsPerWheelClick = 50.0;

    public void Scroll(int dx, int dy, PointD? at = null, bool preserveCursor = false)
    {
        PointD saved = PointD.Zero;
        bool moved = false;
        if (at is { } pt)
        {
            if (preserveCursor)
            {
                saved = CurrentMouseLocation();
                EmitGlideFrame(pt);
                moved = true;
            }
            MoveMouseImmediate(pt);
            Thread.Sleep(8);
        }

        _backend.Scroll(LinesToWheelClicks(dy), LinesToWheelClicks(dx));

        if (moved && preserveCursor)
        {
            Thread.Sleep(15);
            MoveMouseImmediate(saved);
        }
    }

    public Task ScrollSmoothAsync(int dxPixels, int dyPixels, int steps, PointD? at = null, CancellationToken ct = default) =>
        ScrollSmoothAsync(dxPixels, dyPixels, steps, at, preserveCursor: false, ct);

    public async Task ScrollSmoothAsync(int dxPixels, int dyPixels, int steps, PointD? at, bool preserveCursor, CancellationToken ct = default)
    {
        PointD saved = PointD.Zero;
        bool moved = false;
        if (at is { } pt)
        {
            if (preserveCursor)
            {
                saved = CurrentMouseLocation();
                moved = true;
            }
            MoveMouseImmediate(pt);
            await Task.Delay(6, ct).ConfigureAwait(false);
        }

        int totalX = (int)Math.Round(dxPixels / PixelsPerWheelClick);
        int totalY = (int)Math.Round(dyPixels / PixelsPerWheelClick);
        if (totalX == 0 && dxPixels != 0) totalX = Math.Sign(dxPixels);
        if (totalY == 0 && dyPixels != 0) totalY = Math.Sign(dyPixels);
        var plan = WheelPlan(totalX, totalY, Math.Max(1, steps));

        try
        {
            for (int i = 0; i < plan.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (cx, cy) = plan[i];
                if (cx != 0 || cy != 0) _backend.Scroll(cy, cx);
                if (i < plan.Count - 1) await Task.Delay(11, ct).ConfigureAwait(false);
            }
            if (moved && preserveCursor) await Task.Delay(15, ct).ConfigureAwait(false);
        }
        finally
        {
            if (moved && preserveCursor) MoveMouseImmediate(saved);
        }
    }

    /// <summary>Front-loaded split of wheel clicks across steps (larger first, like a flick), summing exactly to the totals.</summary>
    public static List<(int X, int Y)> WheelPlan(int totalX, int totalY, int steps)
    {
        int count = Math.Clamp(steps, 1, 60);
        double denom = count * (count + 1) / 2.0;
        int remX = totalX, remY = totalY;
        var plan = new List<(int, int)>(count);
        for (int i = 0; i < count; i++)
        {
            double weight = (count - i) / denom;
            int cx = i == count - 1 ? remX : (int)Math.Round(totalX * weight);
            int cy = i == count - 1 ? remY : (int)Math.Round(totalY * weight);
            remX -= cx;
            remY -= cy;
            plan.Add((cx, cy));
        }
        return plan;
    }

    public async Task TypeTextAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text) || text.Contains('\0')) return;
        if (IsSecureInputActive()) return;
        bool remapNewlines = text.IndexOfAny(['\n', '\r']) >= 0 && IsForegroundChatContext();
        await TypeCoreAsync(text, remapNewlines, ct).ConfigureAwait(false);
    }

    /// <summary>Typing over a selection replaces it in every toolkit, so this types rather than pasting.</summary>
    public Task PasteReplacingSelectionAsync(string text, CancellationToken ct = default) => TypeTextAsync(text, ct);

    private async Task TypeCoreAsync(string text, bool remapNewlinesToShiftEnter, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            lock (_typingLock)
            {
                bool capsWasOn = false;
                try
                {
                    capsWasOn = _backend.IsCapsLockOn();
                    if (capsWasOn) TapKeysym(KeySyms.CapsLock);
                    int n = 0;
                    foreach (int cp in KeySyms.CodePoints(text))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (IsSecureInputActive()) return;
                        if (cp == '\n')
                        {
                            _backend.EndTyping();
                            if (remapNewlinesToShiftEnter) PressHotkey(["shift", "return"]);
                            else TapKeysym(KeySyms.Return);
                            Thread.Sleep(20);
                            continue;
                        }
                        _backend.TypeCodePoint(cp);
                        if (++n % 20 == 0) Thread.Sleep(3);
                    }
                }
                finally
                {
                    try { _backend.EndTyping(); } catch { }
                    if (capsWasOn)
                    {
                        try { TapKeysym(KeySyms.CapsLock); } catch { }
                    }
                }
            }
        }, ct).ConfigureAwait(false);
    }

    private bool IsForegroundChatContext()
    {
        try
        {
            var front = _frontmostProvider?.Invoke();
            if (front is not { } f) return false;
            return ChatNewlinePolicy.ShouldRemapNewlineToShiftEnter(f.App, f.Process, f.Title);
        }
        catch
        {
            return false;
        }
    }

    private void TapKeysym(uint keysym)
    {
        _backend.Key(keysym, true);
        Thread.Sleep(8);
        _backend.Key(keysym, false);
        _backend.EndTyping();
    }

    public void PressKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) && key != " ") return;
        string token = key.Trim();
        if (token.Contains('+') && token.Length > 1)
        {
            PressHotkey([token]);
            return;
        }
        if (KeySyms.TryMapKey(key, out uint keysym))
        {
            _backend.Key(keysym, true);
            Thread.Sleep(10);
            _backend.Key(keysym, false);
            _backend.EndTyping();
            return;
        }
        if (key.Length == 1)
        {
            _backend.TypeCodePoint(key[0]);
            _backend.EndTyping();
        }
    }

    public void PressHotkey(IReadOnlyList<string> keys)
    {
        var (mods, regulars) = KeySyms.ParseChord(keys);
        if (mods.Count == 0 && regulars.Count == 0) return;
        try
        {
            foreach (uint m in mods) _backend.Key(m, true);
            if (mods.Count > 0) Thread.Sleep(8);
            foreach (uint k in regulars)
            {
                _backend.Key(k, true);
                Thread.Sleep(10);
                _backend.Key(k, false);
            }
            if (mods.Count > 0) Thread.Sleep(8);
        }
        finally
        {
            for (int i = mods.Count - 1; i >= 0; i--) _backend.Key(mods[i], false);
            _backend.EndTyping();
        }
    }

    public void PostMediaKey(MediaKeyKind kind, int repeat = 1)
    {
        uint keysym = KeySyms.ForMediaKey(kind);
        if (keysym == 0) return;
        int count = Math.Clamp(repeat, 1, 10);
        for (int i = 0; i < count; i++)
        {
            _backend.Key(keysym, true);
            Thread.Sleep(12);
            _backend.Key(keysym, false);
            if (i < count - 1) Thread.Sleep(18);
        }
        _backend.EndTyping();
    }

    public void ReleaseAllModifiers()
    {
        foreach (uint m in AllModifiers)
        {
            try { _backend.Key(m, false); } catch { }
        }
        try { _backend.Flush(); } catch { }
    }

    // ---- monitor events ----

    private void OnKeyChanged(MonitorKey key, bool down)
    {
        int pttTransition = 0;
        bool triggerAbort = false;
        lock (_stateLock)
        {
            switch (key)
            {
                case MonitorKey.ControlRight: _rightCtrlHeld = down; break;
                case MonitorKey.ControlLeft: _leftCtrlHeld = down; break;
                case MonitorKey.AltRight: _rightAltHeld = down; break;
                case MonitorKey.AltLeft: _leftAltHeld = down; break;
                case MonitorKey.SuperLeft or MonitorKey.SuperRight: _superHeld = down; break;
                case MonitorKey.F13: _f13Held = down; break;
            }

            if (_pttTrigger != PushToTalkTrigger.Off)
            {
                bool desired = _pttTrigger switch
                {
                    PushToTalkTrigger.RightAlt => _rightAltHeld && !_rightCtrlHeld && !_superHeld,
                    PushToTalkTrigger.RightCtrlAlt => _rightCtrlHeld && _rightAltHeld,
                    PushToTalkTrigger.F13Key => _f13Held,
                    _ => false
                };
                if (desired && !_pttIsDown) { _pttIsDown = true; pttTransition = 1; }
                else if (!desired && _pttIsDown) { _pttIsDown = false; pttTransition = -1; }
            }

            if (down && key == MonitorKey.Escape)
            {
                bool modified = _leftAltHeld || _rightAltHeld || _leftCtrlHeld || _rightCtrlHeld;
                if (!modified)
                {
                    long now = Environment.TickCount64;
                    long prev = _lastEscapeTickMs;
                    _lastEscapeTickMs = now;
                    if (prev > 0 && now - prev < 350)
                    {
                        triggerAbort = true;
                        _lastEscapeTickMs = 0;
                    }
                }
            }
        }

        if (pttTransition == 1) Dispatch(PushToTalkDown);
        else if (pttTransition == -1) Dispatch(PushToTalkUp);
        if (triggerAbort) FireAbort();
    }

    private void OnHotkey(HotkeyId id)
    {
        switch (id)
        {
            case HotkeyId.CommandBar:
                Dispatch(ManualWakeHotkey);
                break;
            case HotkeyId.Abort:
                lock (_stateLock) _lastEscapeTickMs = 0;
                FireAbort();
                break;
        }
    }

    private void FireAbort()
    {
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try { ReleaseAllModifiers(); } catch { }
            try { DoubleEscapeAbort?.Invoke(); } catch { }
        }, null);
    }

    private void OnHumanPointerMoved(PointD pt)
    {
        bool fire = false;
        lock (_stateLock)
        {
            if (!_isAgentActing) return;
            long now = Environment.TickCount64;
            if (now - _lastSyntheticTickMs > 35 && _lastSyntheticPoint is { } sp && pt.DistanceTo(sp) > 65.0)
            {
                _isAgentActing = false;
                if (_monitor is not null) _monitor.ReportPointerMotion = false;
                fire = true;
            }
        }
        if (fire) Dispatch(HumanMouseOverride);
    }

    private void OnHumanButton(PointD pt)
    {
        var handler = UserClickObserved;
        if (handler is null) return;
        ThreadPool.UnsafeQueueUserWorkItem(_ => { try { handler(pt); } catch { } }, null);
    }

    // ---- pointer helpers ----

    private async Task GlideMouseInternalAsync(PointD target, int maxDurationMs, CancellationToken ct)
    {
        PointD start = CurrentMouseLocation();
        double dist = start.DistanceTo(target);
        int durationMs = ScaledGlideDurationMs(dist, maxDurationMs);
        if (durationMs <= 0)
        {
            MoveMouseImmediate(target);
            EmitGlideFrame(target);
            return;
        }

        int steps = Math.Clamp((int)(dist / 130.0) + 3, 3, 9);
        int stepMs = Math.Max(3, durationMs / steps);
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = (double)i / steps;
            double u = 1.0 - t;
            double eased = 1.0 - (u * u * u);
            var pt = new PointD(start.X + (target.X - start.X) * eased, start.Y + (target.Y - start.Y) * eased);
            MoveMouseImmediate(pt);
            EmitGlideFrame(pt);
            if (i < steps) await Task.Delay(stepMs, ct).ConfigureAwait(false);
        }
    }

    public static int ScaledGlideDurationMs(double distance, int maxDurationMs)
    {
        if (distance < 18.0 || maxDurationMs <= 0) return 0;
        int floorMs = Math.Min(12, maxDurationMs);
        double frac = Math.Clamp((distance - 18.0) / 560.0, 0.0, 1.0);
        int scaled = (int)Math.Round(floorMs + frac * (maxDurationMs - floorMs));
        return Math.Clamp(scaled, floorMs, maxDurationMs);
    }

    private async Task PerformClickBurstAsync(PointD point, bool rightClick, bool doubleClick, CancellationToken ct)
    {
        int button = rightClick ? 3 : 1;
        int clicks = doubleClick ? 2 : 1;
        for (int i = 0; i < clicks; i++)
        {
            ct.ThrowIfCancellationRequested();
            RecordSyntheticPoint(point);
            _backend.Button(button, true);
            await Task.Delay(28, ct).ConfigureAwait(false);
            _backend.Button(button, false);
            if (i < clicks - 1) await Task.Delay(24, ct).ConfigureAwait(false);
        }
    }

    private void MoveMouseImmediate(PointD point)
    {
        RecordSyntheticPoint(point);
        _backend.MovePointer(point);
    }

    private void RecordSyntheticPoint(PointD pt)
    {
        lock (_stateLock)
        {
            _lastSyntheticPoint = pt;
            _lastSyntheticTickMs = Environment.TickCount64;
        }
    }

    private void EmitGlideFrame(PointD pt)
    {
        var handler = CursorGlideFrame;
        if (handler is null) return;
        try { handler(pt); } catch { }
    }

    private static void Dispatch(Action? handler)
    {
        if (handler is null) return;
        ThreadPool.UnsafeQueueUserWorkItem(_ => { try { handler(); } catch { } }, null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_monitor is not null)
        {
            _monitor.KeyChanged -= OnKeyChanged;
            _monitor.HumanPointerMoved -= OnHumanPointerMoved;
            _monitor.HumanButtonPressed -= OnHumanButton;
            _monitor.HotkeyPressed -= OnHotkey;
            try { _monitor.Dispose(); } catch { }
        }
        try { _backend.Dispose(); } catch { }
    }
}
