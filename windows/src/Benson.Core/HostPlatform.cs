namespace Benson.Core;

public enum HostOs
{
    Windows,
    Linux
}

/// <summary>
/// Which desktop app is hosting the shared core. The Windows app never changes it; the Linux app
/// calls <see cref="Use"/> once at startup. Only user-facing and model-facing wording depends on it
/// (prompt text, MCP server name, labels), never safety policy.
/// </summary>
public static class HostPlatform
{
    private static volatile HostOs _current = HostOs.Windows;

    public static HostOs Current => _current;

    public static bool IsLinux => _current == HostOs.Linux;

    public static void Use(HostOs os) => _current = os;

    public static string OsName => IsLinux ? "Linux" : "Windows";

    /// <summary>Short name of the accessibility API the element IDs come from.</summary>
    public static string AccessibilityApiName => IsLinux ? "AT-SPI" : "UIA";

    public static string ShellName => IsLinux ? "bash" : "PowerShell";

    /// <summary>The app opened by "open a terminal".</summary>
    public static string TerminalAppName => IsLinux ? "Terminal" : "Windows Terminal";
}
