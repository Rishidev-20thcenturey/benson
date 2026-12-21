using Benson.Linux.Platform.DBus;
using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform;

/// <summary>
/// Screen lock and sleep notifications, so listening pauses while the computer is locked or asleep:
/// the screensaver's ActiveChanged signal (GNOME, KDE, Xfce, Cinnamon, MATE) and logind's PrepareForSleep.
/// </summary>
internal sealed class SessionEvents : IDisposable
{
    private readonly List<IDisposable> _subscriptions = new();
    private DBusConnection? _session;
    private DBusConnection? _system;

    public event Action<bool>? LockChanged;
    public event Action<bool>? SleepChanged;

    public async Task StartAsync()
    {
        try
        {
            _session = await DBusConnection.ConnectSessionAsync().ConfigureAwait(false);
            if (_session is not null)
            {
                foreach (var iface in new[] { "org.gnome.ScreenSaver", "org.freedesktop.ScreenSaver", "org.cinnamon.ScreenSaver", "org.mate.ScreenSaver", "org.xfce.ScreenSaver" })
                {
                    var rule = new MatchRule { Type = MessageType.Signal, Interface = iface, Member = "ActiveChanged" };
                    _subscriptions.Add(await _session.WatchSignalAsync(rule, static (Message m, object? _) => m.GetBodyReader().ReadBool(),
                        active => LockChanged?.Invoke(active)).ConfigureAwait(false));
                }
            }
        }
        catch
        {
        }
        try
        {
            _system = await DBusConnection.ConnectSystemAsync().ConfigureAwait(false);
            if (_system is not null)
            {
                var rule = new MatchRule { Type = MessageType.Signal, Interface = "org.freedesktop.login1.Manager", Member = "PrepareForSleep" };
                _subscriptions.Add(await _system.WatchSignalAsync(rule, static (Message m, object? _) => m.GetBodyReader().ReadBool(),
                    sleeping => SleepChanged?.Invoke(sleeping)).ConfigureAwait(false));
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        foreach (var s in _subscriptions)
        {
            try { s.Dispose(); } catch { }
        }
        _subscriptions.Clear();
        _session?.Dispose();
        _system?.Dispose();
    }
}

/// <summary>Launch at login through an XDG autostart entry (~/.config/autostart/benson.desktop).</summary>
internal static class Autostart
{
    public static string EntryPath
    {
        get
        {
            string config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
                ? c
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(config, "autostart", "benson.desktop");
        }
    }

    public static bool IsEnabled => File.Exists(EntryPath);

    public static string DesktopEntry(string executable, string iconPath) => string.Join('\n',
        "[Desktop Entry]",
        "Type=Application",
        "Name=Benson",
        "Comment=Voice and vision desktop agent",
        $"Exec={QuoteExec(executable)}",
        $"Icon={iconPath}",
        "Terminal=false",
        "Categories=Utility;Accessibility;",
        "X-GNOME-Autostart-enabled=true",
        string.Empty);

    /// <summary>Quotes a path for an Exec line (Desktop Entry spec: double quotes, escape " ` $ \).</summary>
    public static string QuoteExec(string path)
    {
        var escaped = path.Replace("\\", "\\\\", StringComparison.Ordinal)
                          .Replace("\"", "\\\"", StringComparison.Ordinal)
                          .Replace("`", "\\`", StringComparison.Ordinal)
                          .Replace("$", "\\$", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                if (File.Exists(EntryPath)) File.Delete(EntryPath);
                return true;
            }
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(EntryPath)!);
            string icon = Path.Combine(AppContext.BaseDirectory, "Resources", "benson.png");
            File.WriteAllText(EntryPath, DesktopEntry(exe, icon));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
