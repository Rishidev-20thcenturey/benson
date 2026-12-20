namespace Benson.Linux.Platform;

public enum DisplayServer
{
    X11,
    Wayland,
    None
}

/// <summary>Which input and capture backend Benson uses for this session.</summary>
public enum BackendKind
{
    /// <summary>XTest input, XGetImage capture, XInput2 monitoring.</summary>
    X11,
    /// <summary>xdg-desktop-portal RemoteDesktop input and ScreenCast capture (Wayland).</summary>
    Portal,
    /// <summary>No graphical session (for example an SSH shell).</summary>
    None
}

/// <summary>The desktop session Benson runs in, read from the standard environment variables.</summary>
public sealed record LinuxSession(
    DisplayServer Server,
    bool HasXDisplay,
    string Desktop,
    string? SessionType,
    BackendKind Backend)
{
    public bool IsWayland => Server == DisplayServer.Wayland;
    public bool IsGnome => Desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase) || Desktop.Contains("UNITY", StringComparison.OrdinalIgnoreCase);
    public bool IsKde => Desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase);

    public string Describe()
    {
        string server = Server switch
        {
            DisplayServer.X11 => "X11",
            DisplayServer.Wayland => HasXDisplay ? "Wayland (with XWayland)" : "Wayland",
            _ => "no display"
        };
        string desktop = Desktop.Length > 0 ? Desktop : "unknown desktop";
        return $"{desktop} on {server}";
    }

    public static LinuxSession Current() => Detect(Environment.GetEnvironmentVariable);

    /// <summary>
    /// XDG_SESSION_TYPE decides, then WAYLAND_DISPLAY and DISPLAY. BENSON_BACKEND=x11 or portal overrides the
    /// backend (x11 on a Wayland session only reaches XWayland apps).
    /// </summary>
    public static LinuxSession Detect(Func<string, string?> env)
    {
        string? sessionType = Trimmed(env("XDG_SESSION_TYPE"))?.ToLowerInvariant();
        bool hasWayland = !string.IsNullOrEmpty(Trimmed(env("WAYLAND_DISPLAY")));
        bool hasX = !string.IsNullOrEmpty(Trimmed(env("DISPLAY")));
        string desktop = Trimmed(env("XDG_CURRENT_DESKTOP")) ?? Trimmed(env("XDG_SESSION_DESKTOP")) ?? Trimmed(env("DESKTOP_SESSION")) ?? string.Empty;

        DisplayServer server = sessionType switch
        {
            "wayland" => DisplayServer.Wayland,
            "x11" => hasX ? DisplayServer.X11 : DisplayServer.None,
            _ => hasWayland ? DisplayServer.Wayland : hasX ? DisplayServer.X11 : DisplayServer.None
        };

        BackendKind backend = server switch
        {
            DisplayServer.X11 => BackendKind.X11,
            DisplayServer.Wayland => BackendKind.Portal,
            _ => BackendKind.None
        };

        switch (Trimmed(env("BENSON_BACKEND"))?.ToLowerInvariant())
        {
            case "x11" when hasX:
                backend = BackendKind.X11;
                break;
            case "portal" when server != DisplayServer.None:
                backend = BackendKind.Portal;
                break;
        }

        return new LinuxSession(server, hasX, desktop, sessionType, backend);
    }

    private static string? Trimmed(string? s)
    {
        var t = (s ?? string.Empty).Trim();
        return t.Length == 0 ? null : t;
    }
}
