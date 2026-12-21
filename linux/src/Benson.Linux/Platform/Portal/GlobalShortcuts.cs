using Benson.Core.Models;
using Benson.Linux.Platform.DBus;
using Benson.Linux.Platform.Input;
using Benson.Linux.Platform.Tools;
using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform.Portal;

/// <summary>
/// Global shortcuts on Wayland through the GlobalShortcuts portal (GNOME 48 and later, KDE Plasma 5.27 and
/// later). The desktop shows its own dialog to confirm the keys. Only shortcuts are available this way:
/// Wayland does not let an app watch other keys or the mouse.
/// </summary>
internal sealed class PortalShortcutsMonitor : IInputMonitor
{
    private const string Iface = "org.freedesktop.portal.GlobalShortcuts";
    private DBusConnection? _bus;
    private string? _session;
    private IDisposable? _activated;

    public string Name => "Wayland (GlobalShortcuts portal)";
    public bool SeesGlobalInput => false;
    public bool ReportPointerMotion { get; set; }

    public event Action<MonitorKey, bool>? KeyChanged { add { } remove { } }
    public event Action<PointD>? HumanPointerMoved { add { } remove { } }
    public event Action<PointD>? HumanButtonPressed { add { } remove { } }
    public event Action<HotkeyId>? HotkeyPressed;

    public static async Task<bool> IsSupportedAsync()
    {
        using var bus = await DBusConnection.ConnectSessionAsync().ConfigureAwait(false);
        return bus is not null && await PortalRequests.GetVersionAsync(bus, Iface).ConfigureAwait(false) is > 0;
    }

    public void Start()
    {
        try { StartAsync().Wait(TimeSpan.FromSeconds(20)); } catch { }
    }

    private async Task StartAsync()
    {
        _bus ??= await DBusConnection.ConnectSessionAsync().ConfigureAwait(false);
        if (_bus is null || _session is not null) return;
        var created = await PortalRequests.CallAsync(_bus, Iface, "CreateSession", "a{sv}", (ref MessageWriter _) => { },
            [new PortalOption("session_handle_token", PortalRequests.NewToken("bensonkeys"))], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        if (created is not { Ok: true } || !created.Results.TryGetValue("session_handle", out var h)) return;
        if (h.Type == VariantValueType.Variant) h = h.GetVariantValue();
        _session = h.Type == VariantValueType.ObjectPath ? h.GetObjectPathAsString() : h.GetString();
        var rule = new MatchRule { Type = MessageType.Signal, Interface = Iface, Member = "Activated" };
        _activated = await _bus.WatchSignalAsync(rule, static (Message m, object? _) =>
        {
            var r = m.GetBodyReader();
            string session = r.ReadObjectPathAsString();
            string id = r.ReadString();
            return (session, id);
        }, e =>
        {
            if (e.session != _session) return;
            if (e.id == "command-bar") HotkeyPressed?.Invoke(HotkeyId.CommandBar);
            else if (e.id == "stop") HotkeyPressed?.Invoke(HotkeyId.Abort);
        }).ConfigureAwait(false);
    }

    public IReadOnlyList<HotkeyId> SetHotkeys(IReadOnlyList<HotkeyBinding> bindings)
    {
        if (_bus is null || _session is null) return bindings.Select(b => b.Id).ToList();
        try
        {
            var bus = _bus;
            string session = _session;
            var ok = PortalRequests.CallAsync(bus, Iface, "BindShortcuts", "oa(sa{sv})sa{sv}",
                (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(session);
                    var arr = w.WriteArrayStart(DBusType.Struct);
                    foreach (var b in bindings)
                    {
                        w.WriteStructureStart();
                        w.WriteString(b.Id == HotkeyId.CommandBar ? "command-bar" : "stop");
                        PortalRequests.WriteOptions(ref w,
                        [
                            new PortalOption("description", b.Id == HotkeyId.CommandBar ? "Open Benson's command bar" : "Stop Benson"),
                            new PortalOption("preferred_trigger", PortalTrigger(b))
                        ]);
                    }
                    w.WriteArrayEnd(arr);
                    w.WriteString(string.Empty);
                }, [], TimeSpan.FromMinutes(2)).GetAwaiter().GetResult();
            return ok is { Ok: true } ? Array.Empty<HotkeyId>() : bindings.Select(b => b.Id).ToList();
        }
        catch
        {
            return bindings.Select(b => b.Id).ToList();
        }
    }

    /// <summary>Shortcut in the portal's trigger syntax (XDG shortcuts spec), for example CTRL+SHIFT+space.</summary>
    public static string PortalTrigger(HotkeyBinding b)
    {
        var parts = new List<string>();
        if (b.Ctrl) parts.Add("CTRL");
        if (b.Alt) parts.Add("ALT");
        if (b.Shift) parts.Add("SHIFT");
        if (b.Super) parts.Add("LOGO");
        parts.Add(b.Keysym switch
        {
            KeySyms.Space => "space",
            KeySyms.Escape => "Escape",
            _ => ((char)b.Keysym).ToString()
        });
        return string.Join("+", parts);
    }

    public void Stop()
    {
        _activated?.Dispose();
        _activated = null;
    }

    public void Dispose()
    {
        Stop();
        _bus?.Dispose();
    }
}

/// <summary>
/// GNOME custom keyboard shortcuts that run "benson --command-bar" and "benson --stop". This is how the
/// shortcuts work on GNOME releases without the GlobalShortcuts portal, and it works on X11 too.
/// </summary>
internal static class GnomeShortcuts
{
    public const string ListSchema = "org.gnome.settings-daemon.plugins.media-keys";
    public const string ItemSchema = "org.gnome.settings-daemon.plugins.media-keys.custom-keybinding";
    public const string BasePath = "/org/gnome/settings-daemon/plugins/media-keys/custom-keybindings/";

    public static readonly (string Id, string Name, string Flag, string Binding)[] Shortcuts =
    [
        ("benson-command-bar", "Benson: command bar", "--command-bar", "<Control><Shift>space"),
        ("benson-stop", "Benson: stop", "--stop", "<Control><Alt>Escape")
    ];

    /// <summary>Parses a gsettings string array such as "['/a/', '/b/']" or "@as []".</summary>
    public static List<string> ParseList(string value)
    {
        var result = new List<string>();
        string v = (value ?? string.Empty).Trim();
        if (v.StartsWith("@as", StringComparison.Ordinal)) v = v[3..].Trim();
        v = v.Trim('[', ']');
        foreach (var part in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string item = part.Trim('\'', '"');
            if (item.Length > 0) result.Add(item);
        }
        return result;
    }

    public static string FormatList(IEnumerable<string> items) =>
        "[" + string.Join(", ", items.Select(i => $"'{i.Replace("'", string.Empty, StringComparison.Ordinal)}'")) + "]";

    /// <summary>The list with Benson's entries added once, keeping every existing entry and its order.</summary>
    public static List<string> WithBensonEntries(IReadOnlyList<string> existing)
    {
        var list = existing.ToList();
        foreach (var s in Shortcuts)
        {
            string path = BasePath + s.Id + "/";
            if (!list.Contains(path)) list.Add(path);
        }
        return list;
    }

    public static async Task<(bool Ok, string Detail)> InstallAsync(string executable)
    {
        string? gsettings = ProcessRunner.FindOnPath("gsettings");
        if (gsettings is null) return (false, "gsettings is not available on this desktop.");
        var current = await ProcessRunner.RunAsync(gsettings, ["get", ListSchema, "custom-keybindings"], TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (current.ExitCode != 0) return (false, "This desktop does not use GNOME keyboard shortcuts.");
        var list = WithBensonEntries(ParseList(current.Stdout));
        var set = await ProcessRunner.RunAsync(gsettings, ["set", ListSchema, "custom-keybindings", FormatList(list)], TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (set.ExitCode != 0) return (false, "Could not update the shortcut list.");
        foreach (var s in Shortcuts)
        {
            string schema = $"{ItemSchema}:{BasePath}{s.Id}/";
            await ProcessRunner.RunAsync(gsettings, ["set", schema, "name", s.Name], TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await ProcessRunner.RunAsync(gsettings, ["set", schema, "command", $"{Autostart.QuoteExec(executable)} {s.Flag}"], TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await ProcessRunner.RunAsync(gsettings, ["set", schema, "binding", s.Binding], TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        return (true, "Added Ctrl + Shift + Space (command bar) and Ctrl + Alt + Esc (stop) to GNOME's keyboard shortcuts.");
    }
}
