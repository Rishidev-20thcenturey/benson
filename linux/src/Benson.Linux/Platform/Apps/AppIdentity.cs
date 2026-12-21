namespace Benson.Linux.Platform.Apps;

/// <summary>
/// Names a running app the way the shared core expects (for example "Google Chrome" and "chrome"),
/// from its window class, executable and desktop entry. The privacy and safety policies match on these names.
/// </summary>
public static class AppIdentity
{
    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["google-chrome"] = "Google Chrome",
        ["google-chrome-stable"] = "Google Chrome",
        ["chrome"] = "Google Chrome",
        ["chromium"] = "Chromium",
        ["chromium-browser"] = "Chromium",
        ["firefox"] = "Firefox",
        ["firefox-esr"] = "Firefox",
        ["navigator"] = "Firefox",
        ["brave-browser"] = "Brave Browser",
        ["brave"] = "Brave Browser",
        ["microsoft-edge"] = "Microsoft Edge",
        ["msedge"] = "Microsoft Edge",
        ["vivaldi-stable"] = "Vivaldi",
        ["opera"] = "Opera",
        ["code"] = "Visual Studio Code",
        ["code-oss"] = "Visual Studio Code",
        ["gnome-terminal-server"] = "Terminal",
        ["gnome-terminal"] = "Terminal",
        ["kgx"] = "Console",
        ["ptyxis"] = "Terminal",
        ["konsole"] = "Konsole",
        ["xfce4-terminal"] = "Xfce Terminal",
        ["nautilus"] = "Files",
        ["org.gnome.nautilus"] = "Files",
        ["dolphin"] = "Dolphin",
        ["thunar"] = "Thunar",
        ["nemo"] = "Nemo",
        ["gnome-text-editor"] = "Text Editor",
        ["gedit"] = "Text Editor",
        ["thunderbird"] = "Thunderbird",
        ["evolution"] = "Evolution",
        ["libreoffice"] = "LibreOffice",
        ["soffice"] = "LibreOffice",
        ["soffice.bin"] = "LibreOffice",
        ["libreoffice-writer"] = "LibreOffice Writer",
        ["libreoffice-calc"] = "LibreOffice Calc",
        ["libreoffice-impress"] = "LibreOffice Impress",
        ["gimp"] = "GIMP",
        ["vlc"] = "VLC",
        ["slack"] = "Slack",
        ["discord"] = "Discord",
        ["telegram-desktop"] = "Telegram",
        ["signal-desktop"] = "Signal",
        ["spotify"] = "Spotify",
        ["keepassxc"] = "KeePassXC",
        ["1password"] = "1Password",
        ["bitwarden"] = "Bitwarden",
        ["seahorse"] = "Passwords and Keys",
        ["gnome-control-center"] = "Settings",
        ["systemsettings"] = "System Settings",
        ["gnome-calculator"] = "Calculator",
        ["org.gnome.calculator"] = "Calculator",
        ["benson"] = "Benson"
    };

    /// <summary>The executable's file name for a process, or its short name when /proc/pid/exe is not readable.</summary>
    public static string ProcessName(int pid)
    {
        if (pid <= 0) return string.Empty;
        try
        {
            var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
            if (!string.IsNullOrEmpty(target))
            {
                string name = Path.GetFileName(target.Replace(" (deleted)", string.Empty, StringComparison.Ordinal));
                if (name.Length > 0) return name;
            }
        }
        catch
        {
        }
        try
        {
            return File.ReadAllText($"/proc/{pid}/comm").Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Friendly app name: a known name, else the matching desktop entry's name, else the window class.
    /// </summary>
    public static string FriendlyName(string? wmInstance, string? wmClass, string? processName, IEnumerable<DesktopEntry>? entries)
    {
        foreach (var candidate in new[] { processName, wmInstance, wmClass })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && KnownNames.TryGetValue(candidate.Trim(), out var known))
                return known;
        }
        if (!string.IsNullOrWhiteSpace(processName) && processName.StartsWith("libreoffice", StringComparison.OrdinalIgnoreCase))
            return "LibreOffice";

        if (entries is not null)
        {
            string cls = DesktopEntries.Normalize(wmClass);
            string inst = DesktopEntries.Normalize(wmInstance);
            string exe = DesktopEntries.Normalize(processName);
            DesktopEntry? best = null;
            int bestScore = 0;
            foreach (var e in entries)
            {
                int score = 0;
                string wm = DesktopEntries.Normalize(e.StartupWmClass);
                if (wm.Length > 0 && (wm == cls || wm == inst)) score = 3;
                else if (exe.Length > 0 && DesktopEntries.Normalize(e.ExecutableName) == exe) score = 2;
                else if (cls.Length > 0 && DesktopEntries.Normalize(Path.GetFileNameWithoutExtension(e.Id)).EndsWith(cls, StringComparison.Ordinal)) score = 1;
                if (score > bestScore && !e.NoDisplay)
                {
                    best = e;
                    bestScore = score;
                }
            }
            if (best is not null) return best.Name;
        }

        if (!string.IsNullOrWhiteSpace(wmClass)) return Prettify(wmClass);
        if (!string.IsNullOrWhiteSpace(processName)) return Prettify(processName);
        return string.Empty;
    }

    private static string Prettify(string raw)
    {
        string s = raw.Trim();
        int dot = s.LastIndexOf('.');
        if (dot > 0 && dot < s.Length - 1 && s.Count(c => c == '.') >= 2) s = s[(dot + 1)..]; // org.gnome.Maps -> Maps
        s = s.Replace('-', ' ').Replace('_', ' ');
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    }
}
