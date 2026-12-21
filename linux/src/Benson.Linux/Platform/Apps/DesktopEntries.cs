using System.Text;

namespace Benson.Linux.Platform.Apps;

/// <summary>An application from a freedesktop .desktop file.</summary>
public sealed record DesktopEntry(
    string Id,
    string Path,
    string Name,
    string? GenericName,
    string Exec,
    string? TryExec,
    string? StartupWmClass,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Keywords,
    bool NoDisplay,
    bool Terminal)
{
    /// <summary>The program the Exec line runs, without its path (for example "firefox").</summary>
    public string ExecutableName
    {
        get
        {
            var argv = DesktopEntries.ParseExec(Exec);
            if (argv.Count == 0) return string.Empty;
            int i = 0;
            // Skip wrappers such as "env FOO=1 app" and "flatpak run org.app.Id".
            if (System.IO.Path.GetFileName(argv[0]) == "env")
            {
                i = 1;
                while (i < argv.Count && argv[i].Contains('=')) i++;
            }
            if (i < argv.Count && System.IO.Path.GetFileName(argv[i]) == "flatpak" && argv.Count > i + 2 && argv[i + 1] == "run")
            {
                string appId = argv.Skip(i + 2).FirstOrDefault(a => !a.StartsWith('-')) ?? string.Empty;
                return appId.Split('.').LastOrDefault()?.ToLowerInvariant() ?? string.Empty;
            }
            return i < argv.Count ? System.IO.Path.GetFileName(argv[i]) : string.Empty;
        }
    }
}

/// <summary>Parses and searches .desktop files. Pure functions are unit-tested.</summary>
public static class DesktopEntries
{
    /// <summary>Directories searched for .desktop files, highest priority first (user, flatpak, snap, system).</summary>
    public static List<string> SearchDirectories()
    {
        var dirs = new List<string>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } dh ? dh : System.IO.Path.Combine(home, ".local", "share");
        dirs.Add(System.IO.Path.Combine(dataHome, "applications"));
        dirs.Add(System.IO.Path.Combine(dataHome, "flatpak", "exports", "share", "applications"));
        dirs.Add("/var/lib/flatpak/exports/share/applications");
        dirs.Add("/var/lib/snapd/desktop/applications");
        string dataDirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } dd ? dd : "/usr/local/share:/usr/share";
        foreach (var d in dataDirs.Split(':', StringSplitOptions.RemoveEmptyEntries))
            dirs.Add(System.IO.Path.Combine(d, "applications"));
        return dirs.Distinct(StringComparer.Ordinal).ToList();
    }

    public static List<DesktopEntry> LoadAll()
    {
        var byId = new Dictionary<string, DesktopEntry>(StringComparer.Ordinal);
        foreach (var dir in SearchDirectories())
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.desktop", SearchOption.AllDirectories); }
            catch { continue; }
            foreach (var file in files)
            {
                string id = System.IO.Path.GetRelativePath(dir, file).Replace('/', '-');
                if (byId.ContainsKey(id)) continue; // earlier directories win
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 256 * 1024) continue;
                    var entry = Parse(id, file, File.ReadAllText(file));
                    if (entry is not null) byId[id] = entry;
                }
                catch
                {
                }
            }
        }
        return byId.Values.ToList();
    }

    /// <summary>Parses the [Desktop Entry] group. Returns null for hidden entries and non-applications.</summary>
    public static DesktopEntry? Parse(string id, string path, string content)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        bool inMain = false;
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[')
            {
                inMain = line.Trim() == "[Desktop Entry]";
                continue;
            }
            if (!inMain) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            // Unlocalized keys only (Name, not Name[de]).
            if (key.Contains('[')) continue;
            values.TryAdd(key, value);
        }

        if (!values.TryGetValue("Type", out var type) || type != "Application") return null;
        if (values.TryGetValue("Hidden", out var hidden) && hidden.Equals("true", StringComparison.OrdinalIgnoreCase)) return null;
        if (!values.TryGetValue("Name", out var name) || name.Length == 0) return null;
        if (!values.TryGetValue("Exec", out var exec) || exec.Length == 0) return null;

        static IReadOnlyList<string> List(Dictionary<string, string> v, string k) =>
            v.TryGetValue(k, out var s) ? s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];

        return new DesktopEntry(
            Id: id,
            Path: path,
            Name: Unescape(name),
            GenericName: values.TryGetValue("GenericName", out var gn) ? Unescape(gn) : null,
            Exec: exec,
            TryExec: values.TryGetValue("TryExec", out var te) ? te : null,
            StartupWmClass: values.TryGetValue("StartupWMClass", out var wm) ? wm : null,
            Categories: List(values, "Categories"),
            Keywords: List(values, "Keywords"),
            NoDisplay: values.TryGetValue("NoDisplay", out var nd) && nd.Equals("true", StringComparison.OrdinalIgnoreCase),
            Terminal: values.TryGetValue("Terminal", out var term) && term.Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    private static string Unescape(string s) =>
        s.Replace("\\s", " ", StringComparison.Ordinal)
         .Replace("\\n", " ", StringComparison.Ordinal)
         .Replace("\\t", " ", StringComparison.Ordinal)
         .Replace("\\\\", "\\", StringComparison.Ordinal);

    /// <summary>
    /// Splits an Exec value into argv following the Desktop Entry spec: double-quoted arguments with
    /// backslash escapes, and field codes (%f, %u, %U and so on) removed. %% becomes a literal %.
    /// </summary>
    public static List<string> ParseExec(string exec)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;
        string s = exec ?? string.Empty;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inQuotes)
            {
                if (c == '\\' && i + 1 < s.Length && "\"`$\\".Contains(s[i + 1]))
                {
                    current.Append(s[++i]);
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
                continue;
            }
            if (c == '"')
            {
                inQuotes = true;
                hasToken = true;
                continue;
            }
            if (c == ' ' || c == '\t')
            {
                if (hasToken) { args.Add(current.ToString()); current.Clear(); hasToken = false; }
                continue;
            }
            if (c == '%' && i + 1 < s.Length)
            {
                char code = s[i + 1];
                i++;
                if (code == '%') { current.Append('%'); hasToken = true; }
                // Every other field code is dropped: Benson launches apps without files or URLs.
                continue;
            }
            current.Append(c);
            hasToken = true;
        }
        if (hasToken) args.Add(current.ToString());
        return args.Where(a => a.Length > 0).ToList();
    }

    /// <summary>Lowercase letters and digits only, for fuzzy app-name matching.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.ToLowerInvariant())
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>
    /// Scores how well an entry matches a spoken or typed app name (0 = no match). Exact name beats
    /// executable and WM class, which beat prefixes, generic names and keywords.
    /// </summary>
    public static int MatchScore(DesktopEntry e, string query)
    {
        string q = Normalize(query);
        if (q.Length == 0) return 0;
        string name = Normalize(e.Name);
        string exe = Normalize(e.ExecutableName);
        string wm = Normalize(e.StartupWmClass);
        string id = Normalize(e.Id.EndsWith(".desktop", StringComparison.Ordinal) ? e.Id[..^8] : e.Id);
        int score = 0;
        if (name == q) score = 100;
        else if (exe == q || wm == q) score = 90;
        else if (id == q || id.EndsWith(q, StringComparison.Ordinal)) score = 80;
        else if (name.StartsWith(q, StringComparison.Ordinal) && q.Length >= 3) score = 70;
        else if (Normalize(e.GenericName) == q) score = 60;
        else if (q.Length >= 4 && name.Contains(q, StringComparison.Ordinal)) score = 50;
        else if (e.Keywords.Any(k => Normalize(k) == q)) score = 40;
        if (score > 0 && e.NoDisplay) score -= 30;
        return Math.Max(0, score);
    }

    public static DesktopEntry? FindBest(IEnumerable<DesktopEntry> entries, string query)
    {
        DesktopEntry? best = null;
        int bestScore = 0;
        foreach (var e in entries)
        {
            int s = MatchScore(e, query);
            if (s > bestScore)
            {
                best = e;
                bestScore = s;
            }
        }
        return bestScore >= 40 ? best : null;
    }

    /// <summary>Entries that can serve "open a terminal", preferring the desktop's own terminal.</summary>
    public static DesktopEntry? FindTerminal(IReadOnlyList<DesktopEntry> entries, string? currentDesktop)
    {
        string[] preferred = (currentDesktop ?? string.Empty).ToUpperInvariant() switch
        {
            var d when d.Contains("KDE") => ["org.kde.konsole.desktop", "konsole.desktop"],
            var d when d.Contains("XFCE") => ["xfce4-terminal.desktop", "xfce4-terminal-emulator.desktop"],
            var d when d.Contains("MATE") => ["mate-terminal.desktop"],
            var d when d.Contains("X-CINNAMON") || d.Contains("CINNAMON") => ["org.gnome.Terminal.desktop", "gnome-terminal.desktop"],
            var d when d.Contains("LXQT") => ["qterminal.desktop"],
            _ => ["org.gnome.Ptyxis.desktop", "org.gnome.Terminal.desktop", "gnome-terminal.desktop", "org.gnome.Console.desktop"]
        };
        foreach (var id in preferred)
        {
            var hit = entries.FirstOrDefault(e => e.Id == id);
            if (hit is not null) return hit;
        }
        return entries.FirstOrDefault(e => !e.NoDisplay && e.Categories.Contains("TerminalEmulator"));
    }

    /// <summary>Spoken aliases that name a kind of app rather than an app.</summary>
    public static string? AliasCategory(string query) => Normalize(query) switch
    {
        "terminal" or "windowsterminal" or "commandline" or "console" or "shell" or "commandprompt" => "terminal",
        "files" or "filemanager" or "fileexplorer" or "explorer" or "finder" => "files",
        "settings" or "systemsettings" or "controlpanel" or "preferences" => "settings",
        "browser" or "webbrowser" or "internet" => "browser",
        "texteditor" or "notepad" or "editor" => "editor",
        "calculator" or "calc" => "calculator",
        _ => null
    };
}

/// <summary>Installed apps, loaded lazily and refreshed at most once a minute. Shared by the accessibility and tools engines.</summary>
internal sealed class AppCatalog
{
    private readonly object _lock = new();
    private IReadOnlyList<DesktopEntry> _entries = Array.Empty<DesktopEntry>();
    private long _loadedAt = -1_000_000;

    public IReadOnlyList<DesktopEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                if (Environment.TickCount64 - _loadedAt > 60_000)
                {
                    try { _entries = DesktopEntries.LoadAll(); } catch { }
                    _loadedAt = Environment.TickCount64;
                }
                return _entries;
            }
        }
    }
}
