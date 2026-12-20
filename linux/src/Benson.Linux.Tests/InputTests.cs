using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Linux.Platform.Input;
using NUnit.Framework;

namespace Benson.Linux.Tests;

[SetUpFixture]
public sealed class LinuxHostSetup
{
    [OneTimeSetUp]
    public void UseLinux() => Benson.Core.HostPlatform.Use(Benson.Core.HostOs.Linux);
}

[TestFixture]
public sealed class KeySymsTests
{
    [TestCase("enter", 0xff0dU)]
    [TestCase("Return", 0xff0dU)]
    [TestCase("esc", 0xff1bU)]
    [TestCase("tab", 0xff09U)]
    [TestCase("backspace", 0xff08U)]
    [TestCase("delete", 0xffffU)]
    [TestCase("pagedown", 0xff56U)]
    [TestCase("up", 0xff52U)]
    [TestCase("f1", 0xffbeU)]
    [TestCase("F12", 0xffc9U)]
    [TestCase("space", 0x20U)]
    [TestCase("a", 0x61U)]
    [TestCase("C", 0x63U)]
    [TestCase("7", 0x37U)]
    [TestCase("/", 0x2fU)]
    [TestCase("comma", 0x2cU)]
    [TestCase("volumeup", 0x1008FF13U)]
    public void MapsKeyNames(string token, uint expected)
    {
        Assert.That(KeySyms.TryMapKey(token, out uint k), Is.True);
        Assert.That(k, Is.EqualTo(expected));
    }

    [Test]
    public void MapsModifiers_CmdMeansCtrl_WinMeansSuper()
    {
        Assert.That(KeySyms.TryMapModifier("cmd", out var cmd) && cmd == KeySyms.ControlL);
        Assert.That(KeySyms.TryMapModifier("ctrl", out var ctrl) && ctrl == KeySyms.ControlL);
        Assert.That(KeySyms.TryMapModifier("option", out var alt) && alt == KeySyms.AltL);
        Assert.That(KeySyms.TryMapModifier("win", out var win) && win == KeySyms.SuperL);
        Assert.That(KeySyms.TryMapModifier("super", out var sup) && sup == KeySyms.SuperL);
        Assert.That(KeySyms.TryMapModifier("x", out _), Is.False);
    }

    [Test]
    public void UnicodeCodePoints_UseLatin1OrTheUnicodeKeysymRange()
    {
        Assert.That(KeySyms.ForCodePoint('A'), Is.EqualTo(0x41u));
        Assert.That(KeySyms.ForCodePoint('é'), Is.EqualTo(0xe9u));
        Assert.That(KeySyms.ForCodePoint('€'), Is.EqualTo(0x010020ACu));
        Assert.That(KeySyms.ForCodePoint(0x1F600), Is.EqualTo(0x0101F600u));
        Assert.That(KeySyms.ForCodePoint('\n'), Is.EqualTo(KeySyms.Return));
        Assert.That(KeySyms.ForCodePoint('\u0001'), Is.EqualTo(0u));
    }

    [Test]
    public void ParsesChords_LikeTheWindowsApp()
    {
        var (mods, keys) = KeySyms.ParseChord(["ctrl+shift+t"]);
        Assert.That(mods, Is.EqualTo(new[] { KeySyms.ControlL, KeySyms.ShiftL }));
        Assert.That(keys, Is.EqualTo(new[] { 0x74u }));

        var (m2, k2) = KeySyms.ParseChord(["cmd", "+"]);
        Assert.That(m2, Does.Contain(KeySyms.ControlL));
        Assert.That(m2, Does.Contain(KeySyms.ShiftL));
        Assert.That(k2, Is.EqualTo(new[] { (uint)'=' }));
    }

    [Test]
    public void CodePoints_KeepSurrogatePairsAndNormalizeNewlines()
    {
        var cps = KeySyms.CodePoints("a\r\nb\u00e9\U0001F600").ToList();
        Assert.That(cps, Is.EqualTo(new[] { 'a', '\n', 'b', 0xe9, 0x1F600 }));
    }
}

/// <summary>Records what the injector asks the backend to do.</summary>
internal sealed class RecordingBackend : IInputBackend
{
    public readonly List<string> Events = [];
    public PointD Pointer = new(100, 100);
    public bool Caps;
    public string Name => "recording";
    public bool IsAvailable => true;
    public PointD PointerPosition() => Pointer;
    public void MovePointer(PointD point) { Pointer = point; lock (Events) Events.Add($"move {point.X:0},{point.Y:0}"); }
    public void Button(int button, bool down) { lock (Events) Events.Add($"button {button} {(down ? "down" : "up")}"); }
    public void Scroll(int verticalClicks, int horizontalClicks) { lock (Events) Events.Add($"scroll {verticalClicks} {horizontalClicks}"); }
    public void Key(uint keysym, bool down) { lock (Events) Events.Add($"key {keysym:x} {(down ? "down" : "up")}"); }
    public void TypeCodePoint(int codePoint) { lock (Events) Events.Add($"char {char.ConvertFromUtf32(codePoint)}"); }
    public void EndTyping() { }
    public void Flush() { }
    public bool IsCapsLockOn() => Caps;
    public void Dispose() { }
}

internal sealed class FakeMonitor : IInputMonitor
{
    public string Name => "fake";
    public bool SeesGlobalInput => true;
    public bool ReportPointerMotion { get; set; }
    public event Action<MonitorKey, bool>? KeyChanged;
    public event Action<PointD>? HumanPointerMoved;
    public event Action<PointD>? HumanButtonPressed;
    public event Action<HotkeyId>? HotkeyPressed;
    public IReadOnlyList<HotkeyBinding> Bindings { get; private set; } = [];
    public void Start() { }
    public void Stop() { }
    public IReadOnlyList<HotkeyId> SetHotkeys(IReadOnlyList<HotkeyBinding> bindings)
    {
        Bindings = bindings;
        return [];
    }
    public void Key(MonitorKey k, bool down) => KeyChanged?.Invoke(k, down);
    public void Move(PointD p) => HumanPointerMoved?.Invoke(p);
    public void Click(PointD p) => HumanButtonPressed?.Invoke(p);
    public void Hotkey(HotkeyId id) => HotkeyPressed?.Invoke(id);
    public void Dispose() { }
}

[TestFixture]
public sealed class LinuxInputInjectorTests
{
    private static async Task<bool> Eventually(Func<bool> cond, int ms = 1500)
    {
        for (int waited = 0; waited < ms; waited += 20)
        {
            if (cond()) return true;
            await Task.Delay(20);
        }
        return cond();
    }

    [Test]
    public void Hotkey_PressesModifiersFirstAndReleasesInReverse()
    {
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, null);
        input.PressHotkey(["ctrl", "shift", "t"]);
        Assert.That(backend.Events, Is.EqualTo(new[]
        {
            "key ffe3 down", "key ffe1 down", "key 74 down", "key 74 up", "key ffe1 up", "key ffe3 up"
        }));
    }

    [Test]
    public async Task Typing_InChatApps_TurnsNewlinesIntoShiftEnter()
    {
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, null);
        input.SetFrontmostProvider(() => ("Slack", "slack", "general"));
        await input.TypeTextAsync("hi\nthere");
        Assert.That(backend.Events, Is.EqualTo(new[]
        {
            "char h", "char i", "key ffe1 down", "key ff0d down", "key ff0d up", "key ffe1 up", "char t", "char h", "char e", "char r", "char e"
        }));
    }

    [Test]
    public async Task Typing_InEditors_KeepsEnter_AndTurnsCapsLockOffWhileTyping()
    {
        var backend = new RecordingBackend { Caps = true };
        using var input = new LinuxInputInjector(backend, null);
        input.SetFrontmostProvider(() => ("Text Editor", "gnome-text-editor", "notes.txt"));
        await input.TypeTextAsync("a\nb");
        Assert.That(backend.Events.First(), Is.EqualTo("key ffe5 down"));
        Assert.That(backend.Events, Does.Contain("key ff0d down"));
        Assert.That(backend.Events.Last(), Is.EqualTo("key ffe5 up"));
        Assert.That(backend.Events.Count(e => e == "key ffe1 down"), Is.Zero);
    }

    [Test]
    public async Task Typing_IsBlockedInSecureFields()
    {
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, null);
        input.SetSecureInputProvider(() => true);
        await input.TypeTextAsync("hunter2");
        Assert.That(backend.Events, Is.Empty);
    }

    [Test]
    public async Task Click_GlidesThenPressesAndReleases()
    {
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, null);
        await input.ClickAsync(new PointD(600, 400), rightClick: true);
        Assert.That(backend.Pointer, Is.EqualTo(new PointD(600, 400)));
        Assert.That(backend.Events.TakeLast(2), Is.EqualTo(new[] { "button 3 down", "button 3 up" }));
        Assert.That(backend.Events.Count(e => e.StartsWith("move", StringComparison.Ordinal)), Is.GreaterThan(1));
    }

    [Test]
    public void ScrollConvertsLinesToWheelClicks()
    {
        Assert.That(LinuxInputInjector.LinesToWheelClicks(0), Is.Zero);
        Assert.That(LinuxInputInjector.LinesToWheelClicks(1), Is.EqualTo(1));
        Assert.That(LinuxInputInjector.LinesToWheelClicks(-6), Is.EqualTo(-2));
        Assert.That(LinuxInputInjector.LinesToWheelClicks(18), Is.EqualTo(6));
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, null);
        input.Scroll(0, -6);
        Assert.That(backend.Events, Is.EqualTo(new[] { "scroll -2 0" }));
    }

    [Test]
    public void WheelPlan_IsFrontLoadedAndSumsExactly()
    {
        var plan = LinuxInputInjector.WheelPlan(0, -10, 4);
        Assert.That(plan.Sum(p => p.Y), Is.EqualTo(-10));
        Assert.That(Math.Abs(plan[0].Y), Is.GreaterThanOrEqualTo(Math.Abs(plan[^1].Y)));
    }

    [Test]
    public async Task EscTwice_Aborts_ButNotWhenSlowOrModified()
    {
        var monitor = new FakeMonitor();
        using var input = new LinuxInputInjector(new RecordingBackend(), monitor);
        int aborts = 0;
        input.DoubleEscapeAbort += () => Interlocked.Increment(ref aborts);
        monitor.Key(MonitorKey.Escape, true);
        monitor.Key(MonitorKey.Escape, false);
        monitor.Key(MonitorKey.Escape, true);
        Assert.That(await Eventually(() => Volatile.Read(ref aborts) == 1), Is.True);

        monitor.Key(MonitorKey.Escape, true);
        await Task.Delay(400);
        monitor.Key(MonitorKey.Escape, true);
        await Task.Delay(100);
        Assert.That(Volatile.Read(ref aborts), Is.EqualTo(1));
    }

    [Test]
    public async Task HumanMouseMove_PausesOnlyWhileActingAndFarFromBensonsPointer()
    {
        var monitor = new FakeMonitor();
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, monitor);
        int overrides = 0;
        input.HumanMouseOverride += () => Interlocked.Increment(ref overrides);

        monitor.Move(new PointD(900, 900));
        await Task.Delay(50);
        Assert.That(Volatile.Read(ref overrides), Is.Zero, "not acting yet");

        ulong token = input.BeginAgentActing();
        Assert.That(monitor.ReportPointerMotion, Is.True);
        await input.ClickAsync(new PointD(100, 100));
        await Task.Delay(60);
        monitor.Move(new PointD(110, 105));
        await Task.Delay(50);
        Assert.That(Volatile.Read(ref overrides), Is.Zero, "small jitter near Benson's pointer");
        monitor.Move(new PointD(500, 500));
        Assert.That(await Eventually(() => Volatile.Read(ref overrides) == 1), Is.True);
        Assert.That(input.IsCurrentlyActing, Is.False);
        input.EndAgentActing(token);
    }

    [Test]
    public async Task PushToTalk_RightAltDownAndUp()
    {
        var monitor = new FakeMonitor();
        using var input = new LinuxInputInjector(new RecordingBackend(), monitor);
        input.UpdateHotkeys(CommandBarHotkey.CtrlShiftSpace, AbortHotkey.CtrlEsc, PushToTalkTrigger.RightAlt);
        int down = 0, up = 0;
        input.PushToTalkDown += () => Interlocked.Increment(ref down);
        input.PushToTalkUp += () => Interlocked.Increment(ref up);
        monitor.Key(MonitorKey.AltRight, true);
        monitor.Key(MonitorKey.AltRight, false);
        Assert.That(await Eventually(() => Volatile.Read(ref down) == 1 && Volatile.Read(ref up) == 1), Is.True);
    }

    [Test]
    public async Task Hotkeys_AreRegisteredWithTheMonitor_AndFireTheirEvents()
    {
        var monitor = new FakeMonitor();
        using var input = new LinuxInputInjector(new RecordingBackend(), monitor);
        input.UpdateHotkeys(CommandBarHotkey.AltJ, AbortHotkey.AltEsc, PushToTalkTrigger.Off);
        input.StartHardwareMonitor();
        Assert.That(monitor.Bindings.Select(b => b.Display), Is.EqualTo(new[] { "Alt + J", "Alt + Esc" }));

        int bars = 0, aborts = 0;
        input.ManualWakeHotkey += () => Interlocked.Increment(ref bars);
        input.DoubleEscapeAbort += () => Interlocked.Increment(ref aborts);
        monitor.Hotkey(HotkeyId.CommandBar);
        monitor.Hotkey(HotkeyId.Abort);
        Assert.That(await Eventually(() => Volatile.Read(ref bars) == 1 && Volatile.Read(ref aborts) == 1), Is.True);
    }

    [Test]
    public void HotkeyBindings_ForEachSetting()
    {
        var b = LinuxInputInjector.HotkeyBindingsFor(CommandBarHotkey.CtrlShiftSpace, AbortHotkey.DoubleEscOnly);
        Assert.That(b, Has.Count.EqualTo(1));
        Assert.That(b[0].Display, Is.EqualTo("Ctrl + Shift + Space"));
        var c = LinuxInputInjector.HotkeyBindingsFor(CommandBarHotkey.AltSpace, AbortHotkey.CtrlEsc);
        Assert.That(c.Select(x => x.Display), Is.EqualTo(new[] { "Alt + Space", "Ctrl + Esc" }));
    }

    [Test]
    public void MediaKeysUseXf86Keysyms()
    {
        var backend = new RecordingBackend();
        using var input = new LinuxInputInjector(backend, null);
        input.PostMediaKey(MediaKeyKind.VolumeUp, 2);
        Assert.That(backend.Events.Count(e => e == "key 1008ff13 down"), Is.EqualTo(2));
    }
}
