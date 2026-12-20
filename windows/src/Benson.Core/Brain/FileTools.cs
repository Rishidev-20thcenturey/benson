using System.Globalization;
using System.Text;
using Benson.Core.Security;

namespace Benson.Core.Brain;

public sealed record FoundFile(
    string Path,
    string Name,
    DateTimeOffset? Modified = null,
    long? SizeBytes = null);

public sealed record FileReadOutcome(bool Ok, string Text);

/// <summary>
/// Read-only local file tools (<c>find_files</c> and <c>read_file</c>) in pure <c>System.IO</c>:
/// - Refuses symlinks, reparse points, devices, FIFOs/non-seekable streams, and directories
/// - Enforces byte caps BEFORE opening/reading and again while streaming
/// - Hard-blocks Windows and Unix credential, browser profile, vault, history, and Benson/Jarvis paths
/// - Redacts detected secrets via <see cref="PrivacyRedactor"/> before truncation
/// - Honors <see cref="CancellationToken"/> across both search and read operations
/// </summary>
public static class FileTools
{
    public const int DefaultResultLimit = 12;
    public const int DefaultMaxChars = 8000;

    /// <summary>Plain-text and document files larger than this are refused before reading into memory.</summary>
    public const long MaxTextFileBytes = 5L * 1024 * 1024;

    /// <summary>PDF files larger than this are refused before opening.</summary>
    public const long MaxPdfBytes = 25L * 1024 * 1024;

    private const int MaxWalkDepth = 12;
    private const int MaxVisitedEntries = 25_000;

    /// <summary>
    /// Forward-slash normalized lowercase path fragments that mark credential stores, keys,
    /// browser profiles, shell histories, vaults, and Benson/Jarvis settings on Windows and Unix.
    /// </summary>
    public static readonly string[] BlockedPathFragments =
    [
        // Cross-platform / Unix / macOS
        "/.ssh/",
        "/.aws/",
        "/.gnupg/",
        "/.kube/",
        "/.docker/",
        "/.azure/",
        "/.config/gcloud/",
        "/.config/gh/",
        "/.zsh_history/",
        "/.bash_history/",
        "/.pypirc/",
        "/.cargo/credentials",
        "/.password-store/",
        "/library/keychains/",
        "/library/cookies/",
        "/library/application support/google/chrome/",
        "/library/application support/bravesoftware/",
        "/library/application support/firefox/",
        "/library/application support/arc/",
        "/library/application support/microsoft edge/",
        "/library/application support/benson/",
        "/library/application support/jarvis/",
        "/library/group containers/",
        "/library/preferences/com.kenveroworks.benson",
        "/library/preferences/com.jarvis.desktop",
        "/library/mail/",
        "/library/messages/",
        "/library/safari/",
        "/library/containers/com.apple.mail/",
        // Windows AppData, credential/DPAPI vaults, browsers, history, system hives
        "/appdata/local/benson/",
        "/appdata/roaming/benson/",
        "/appdata/local/jarvis/",
        "/appdata/roaming/jarvis/",
        "/appdata/local/google/chrome/",
        "/appdata/local/microsoft/edge/",
        "/appdata/local/bravesoftware/",
        "/appdata/roaming/mozilla/firefox/",
        "/appdata/local/mozilla/firefox/",
        "/appdata/local/arc/",
        "/appdata/local/packages/thebrowsercompany.arc",
        "/appdata/roaming/microsoft/credentials/",
        "/appdata/local/microsoft/credentials/",
        "/appdata/roaming/microsoft/vault/",
        "/appdata/local/microsoft/vault/",
        "/appdata/roaming/microsoft/protect/",
        "/appdata/local/microsoft/protect/",
        "/appdata/roaming/gnupg/",
        "/appdata/roaming/powershell/psreadline/",
        "/windows/system32/config/",
        "/windows/ntds/"
    ];

    public static readonly HashSet<string> BlockedFileNames = new(StringComparer.Ordinal)
    {
        ".env", ".netrc", "_netrc", ".npmrc", ".pypirc", ".git-credentials", ".pgpass",
        ".zsh_history", ".bash_history", "consolehost_history.txt",
        "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa",
        "credentials", "credentials.json", "credentials.toml",
        "login data", "logins.json", "key4.db", "cookies.sqlite",
        "cookies", "web data", "local state", "wallet.dat", "keychain-db", "ntuser.dat"
    };

    public static readonly HashSet<string> BlockedExtensions = new(StringComparer.Ordinal)
    {
        "keychain", "keychain-db", "pem", "key", "p12", "pfx", "kdbx", "kdb", "ppk", "asc", "gpg", "jks", "ovpn"
    };

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
    };

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "csv", "tsv", "json", "yaml", "yml", "xml", "log", "ini", "toml", "conf",
        "swift", "py", "js", "ts", "tsx", "jsx", "java", "kt", "c", "h", "cpp", "hpp", "cs", "go", "rs", "rb",
        "php", "sh", "zsh", "ps1", "bat", "cmd", "sql", "html", "htm", "css", "tex", "srt", "vtt", "plist", "strings"
    };

    private static readonly Dictionary<string, HashSet<string>> KindExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pdf"] = new(StringComparer.OrdinalIgnoreCase) { "pdf" },
        ["image"] = new(StringComparer.OrdinalIgnoreCase) { "png", "jpg", "jpeg", "gif", "webp", "bmp", "tif", "tiff", "heic", "svg" },
        ["photo"] = new(StringComparer.OrdinalIgnoreCase) { "png", "jpg", "jpeg", "heic", "webp", "tif", "tiff" },
        ["picture"] = new(StringComparer.OrdinalIgnoreCase) { "png", "jpg", "jpeg", "gif", "webp", "bmp", "heic" },
        ["screenshot"] = new(StringComparer.OrdinalIgnoreCase) { "png", "jpg", "jpeg", "webp" },
        ["audio"] = new(StringComparer.OrdinalIgnoreCase) { "mp3", "wav", "m4a", "flac", "ogg", "aac", "wma" },
        ["music"] = new(StringComparer.OrdinalIgnoreCase) { "mp3", "wav", "m4a", "flac", "ogg", "aac" },
        ["video"] = new(StringComparer.OrdinalIgnoreCase) { "mp4", "mov", "mkv", "avi", "webm", "wmv", "m4v" },
        ["movie"] = new(StringComparer.OrdinalIgnoreCase) { "mp4", "mov", "mkv", "avi", "webm", "m4v" },
        ["presentation"] = new(StringComparer.OrdinalIgnoreCase) { "ppt", "pptx", "key", "odp" },
        ["slides"] = new(StringComparer.OrdinalIgnoreCase) { "ppt", "pptx", "key", "odp" },
        ["spreadsheet"] = new(StringComparer.OrdinalIgnoreCase) { "xls", "xlsx", "csv", "tsv", "numbers", "ods" },
        ["text"] = new(StringComparer.OrdinalIgnoreCase) { "txt", "md", "markdown", "rtf", "log", "json", "yaml", "yml", "xml", "csv" },
        ["app"] = new(StringComparer.OrdinalIgnoreCase) { "exe", "app", "msi" },
        ["application"] = new(StringComparer.OrdinalIgnoreCase) { "exe", "app", "msi" }
    };

    private static readonly HashSet<string> SkippedWalkDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "appdata", "library", "node_modules", ".git", "bin", "obj", "$recycle.bin", "system volume information", "windows"
    };

    private static bool IsWindowsDrivePath(string s) =>
        s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/');

    private static bool IsUncOrDevicePrefix(string s) =>
        s.StartsWith(@"\\", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal);

    private static string ResolveLexicalPath(string rawAbsolute)
    {
        if (IsWindowsDrivePath(rawAbsolute))
        {
            char drive = char.ToUpperInvariant(rawAbsolute[0]);
            var rest = rawAbsolute[3..].Replace('/', '\\');
            var stack = new List<string>();
            foreach (var seg in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == "..")
                {
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                stack.Add(seg);
            }
            return $"{drive}:\\{string.Join("\\", stack)}";
        }

        // Unix absolute path
        var unixStack = new List<string>();
        foreach (var seg in rawAbsolute.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (unixStack.Count > 0) unixStack.RemoveAt(unixStack.Count - 1);
                continue;
            }
            unixStack.Add(seg);
        }
        return "/" + string.Join("/", unixStack);
    }

    private static string? ExpandRawToLexicalAbsolute(string? raw, string? homeDirectory = null)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.IndexOf('\0') >= 0)
            return null;

        if (IsUncOrDevicePrefix(trimmed))
            return null;

        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !uri.IsFile)
                return null;
            trimmed = uri.LocalPath;
            if (string.IsNullOrWhiteSpace(trimmed) || IsUncOrDevicePrefix(trimmed))
                return null;
        }

        if (trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = !string.IsNullOrEmpty(homeDirectory)
                ? homeDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                return null;
            var tail = trimmed.Length > 1 ? trimmed[2..] : string.Empty;
            var sep = IsWindowsDrivePath(home) ? "\\" : "/";
            trimmed = tail.Length == 0 ? home : home.TrimEnd('/', '\\') + sep + tail;
        }

        if (!IsWindowsDrivePath(trimmed) && !trimmed.StartsWith('/'))
            return null;

        return ResolveLexicalPath(trimmed);
    }

    private static string TryResolveExistingSymlinks(string lexicalPath)
    {
        // Only touch the filesystem when the path matches the host OS path style.
        bool matchesHostOs = OperatingSystem.IsWindows()
            ? IsWindowsDrivePath(lexicalPath)
            : lexicalPath.StartsWith('/');
        if (!matchesHostOs)
            return lexicalPath;

        try
        {
            // Resolve leaf symlink if present.
            if (File.Exists(lexicalPath) || Directory.Exists(lexicalPath) || new FileInfo(lexicalPath).LinkTarget is not null)
            {
                var target = File.ResolveLinkTarget(lexicalPath, returnFinalTarget: true);
                if (target is not null && !string.IsNullOrEmpty(target.FullName))
                    return ResolveLexicalPath(target.FullName);
            }

            // Also resolve any symlinked ancestor directory so symlinked parent folders into credential stores are caught.
            var suffixParts = new Stack<string>();
            var current = lexicalPath;
            while (!string.IsNullOrEmpty(current))
            {
                var parent = Path.GetDirectoryName(current);
                var leaf = Path.GetFileName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                    break;
                if (!string.IsNullOrEmpty(leaf))
                    suffixParts.Push(leaf);
                current = parent;

                if (Directory.Exists(current))
                {
                    var dirTarget = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                    if (dirTarget is not null && !string.IsNullOrEmpty(dirTarget.FullName))
                    {
                        var rebuilt = dirTarget.FullName;
                        while (suffixParts.Count > 0)
                            rebuilt = Path.Combine(rebuilt, suffixParts.Pop());
                        return ResolveLexicalPath(rebuilt);
                    }
                }
            }
        }
        catch
        {
            // Fall back to lexical path if link inspection fails due to permissions.
        }

        return lexicalPath;
    }

    /// <summary>
    /// Canonical absolute path for a model-supplied path (expands <c>~</c>, resolves <c>..</c> and symlinks).
    /// Returns <c>null</c> for empty, relative, null-byte, UNC, or device paths.
    /// </summary>
    public static string? NormalizedPath(string? raw, string? homeDirectory = null)
    {
        var lexical = ExpandRawToLexicalAbsolute(raw, homeDirectory);
        if (lexical is null)
            return null;
        return TryResolveExistingSymlinks(lexical);
    }

    /// <summary>
    /// Why a path may not be read, or <c>null</c> when allowed. Checked on both lexical and resolved paths
    /// so symlinks into credential stores are always caught.
    /// </summary>
    public static string? ReadBlockReason(string? resolvedPath)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath) || resolvedPath.IndexOf('\0') >= 0)
            return "Blocked: invalid file path.";

        var slashNorm = resolvedPath.Trim().Replace('\\', '/');
        var low = slashNorm.ToLowerInvariant();

        if (low.StartsWith("//", StringComparison.Ordinal))
            return "Blocked: network and device paths are not allowed.";

        if (low == "/dev" || low.StartsWith("/dev/", StringComparison.Ordinal) ||
            low == "/proc" || low.StartsWith("/proc/", StringComparison.Ordinal) ||
            low == "/sys" || low.StartsWith("/sys/", StringComparison.Ordinal))
        {
            return "Blocked: only regular files can be read (special devices, pipes, and sockets are not allowed).";
        }

        var padded = "/" + low.TrimStart('/') + "/";
        foreach (var frag in BlockedPathFragments)
        {
            if (padded.Contains(frag, StringComparison.Ordinal))
                return "Blocked: that location holds credentials, mail, browser data or app settings.";
        }

        var trimmedSlash = low.TrimEnd('/');
        int lastSep = trimmedSlash.LastIndexOf('/');
        var name = lastSep >= 0 ? trimmedSlash[(lastSep + 1)..] : trimmedSlash;
        int dot = name.LastIndexOf('.');
        var ext = dot > 0 && dot + 1 < name.Length ? name[(dot + 1)..] : string.Empty;
        var baseName = dot > 0 ? name[..dot] : name;

        if (WindowsReservedDeviceNames.Contains(name) || WindowsReservedDeviceNames.Contains(baseName))
            return "Blocked: only regular files can be read (Windows device names are not allowed).";

        if (BlockedFileNames.Contains(name) || BlockedExtensions.Contains(ext))
            return "Blocked: that file type holds keys or credentials.";

        if (name.StartsWith(".env", StringComparison.Ordinal))
            return "Blocked: environment files hold secrets.";

        return null;
    }

    /// <summary>
    /// Drops hidden files, AppData/Library locations, and anything <see cref="ReadBlockReason"/> would refuse.
    /// </summary>
    public static bool IsListable(string? path, string? homeDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (ReadBlockReason(path) is not null)
            return false;

        var norm = path.Replace('\\', '/');
        var low = norm.ToLowerInvariant();

        foreach (var segment in norm.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith('.'))
                return false;
        }

        var home = (!string.IsNullOrEmpty(homeDirectory)
            ? homeDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
        if (home.Length > 0)
        {
            if (low.StartsWith(home + "/library/", StringComparison.Ordinal) ||
                low.StartsWith(home + "/appdata/", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public static FileReadOutcome ReadFile(
        string? rawPath,
        int maxChars = DefaultMaxChars,
        bool redactSecrets = true,
        CancellationToken ct = default) =>
        ReadFileAsync(rawPath, maxChars, redactSecrets, ct).GetAwaiter().GetResult();

    /// <summary>
    /// Reads a regular text (or basic RTF) file safely in pure <c>System.IO</c>:
    /// refuses symlinks/reparse points, directories, devices, FIFOs, webarchives, binary blobs, oversized files,
    /// and blocked credential/browser/settings paths; enforces byte cap before reading and during streaming;
    /// redacts secrets via <see cref="PrivacyRedactor"/>; and honors <paramref name="ct"/>.
    /// </summary>
    public static async Task<FileReadOutcome> ReadFileAsync(
        string? rawPath,
        int maxChars = DefaultMaxChars,
        bool redactSecrets = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (maxChars <= 0)
            maxChars = DefaultMaxChars;

        var lexical = ExpandRawToLexicalAbsolute(rawPath);
        if (lexical is null)
            return new FileReadOutcome(false, "Give an absolute path (or one starting with ~).");

        if (ReadBlockReason(lexical) is { } lexicalReason)
            return new FileReadOutcome(false, lexicalReason);

        // Inspect direct path BEFORE following symlinks so symlinks/reparse points/directories/devices are refused.
        var directInfo = new FileInfo(lexical);
        if (directInfo.LinkTarget is not null)
            return new FileReadOutcome(false, "Blocked: only regular files can be read (symbolic links and reparse points are not allowed).");

        if (Directory.Exists(lexical))
        {
            try
            {
                var dirAttrs = File.GetAttributes(lexical);
                if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                    return new FileReadOutcome(false, "Blocked: only regular files can be read (symbolic links and reparse points are not allowed).");
            }
            catch { }
            return new FileReadOutcome(false, "Blocked: only regular files can be read (directories are not allowed).");
        }

        if (!directInfo.Exists)
            return new FileReadOutcome(false, $"No file at {lexical}.");

        FileAttributes attrs;
        try
        {
            attrs = directInfo.Attributes;
        }
        catch
        {
            return new FileReadOutcome(false, "Could not inspect that file (permission may be needed for this folder).");
        }

        if ((attrs & FileAttributes.ReparsePoint) != 0)
            return new FileReadOutcome(false, "Blocked: only regular files can be read (symbolic links and reparse points are not allowed).");

        if ((attrs & FileAttributes.Directory) != 0)
            return new FileReadOutcome(false, "Blocked: only regular files can be read (directories are not allowed).");

        if ((attrs & FileAttributes.Device) != 0)
            return new FileReadOutcome(false, "Blocked: only regular files can be read (special devices, pipes, and sockets are not allowed).");

        var resolved = TryResolveExistingSymlinks(lexical);
        if (ReadBlockReason(resolved) is { } resolvedReason)
            return new FileReadOutcome(false, resolvedReason);

        var ext = Path.GetExtension(resolved).TrimStart('.').ToLowerInvariant();
        if (ext == "webarchive")
            return new FileReadOutcome(false, "Web archive files (.webarchive) are not supported.");

        // Enforce byte cap BEFORE opening or reading any bytes.
        long fileSize;
        try
        {
            fileSize = directInfo.Length;
        }
        catch
        {
            return new FileReadOutcome(false, "Could not determine the size of that file.");
        }

        long maxBytes = ext == "pdf" ? MaxPdfBytes : MaxTextFileBytes;
        if (fileSize < 0)
            return new FileReadOutcome(false, "Could not determine the size of that file.");

        if (fileSize > maxBytes)
        {
            long sizeMb = Math.Max(1, fileSize / (1024 * 1024));
            long limitMb = maxBytes / (1024 * 1024);
            return new FileReadOutcome(false, $"That file is {sizeMb} MB, too large to read (limit is {limitMb} MB).");
        }

        byte[] data;
        try
        {
            await using var fs = new FileStream(
                resolved,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16_384,
                useAsync: true);

            if (!fs.CanSeek)
                return new FileReadOutcome(false, "Blocked: only regular files can be read (special devices, pipes, and sockets are not allowed).");

            if (fs.Length > maxBytes)
            {
                long sizeMb = Math.Max(1, fs.Length / (1024 * 1024));
                long limitMb = maxBytes / (1024 * 1024);
                return new FileReadOutcome(false, $"That file is {sizeMb} MB, too large to read (limit is {limitMb} MB).");
            }

            using var ms = new MemoryStream((int)Math.Min(fs.Length, 65_536));
            var buffer = new byte[16_384];
            long totalRead = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, (maxBytes + 1) - totalRead);
                if (toRead <= 0)
                    break;
                int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                totalRead += read;
                if (totalRead > maxBytes)
                {
                    long limitMb = maxBytes / (1024 * 1024);
                    return new FileReadOutcome(false, $"That file exceeds the {limitMb} MB read limit.");
                }
                ms.Write(buffer, 0, read);
            }
            data = ms.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new FileReadOutcome(false, "Could not read that file (permission may be needed for this folder).");
        }

        string MakeHeader(string source, bool truncated) =>
            $"FILE {resolved} ({source}{(truncated ? $", cut off at {maxChars} characters" : string.Empty)}):\n";

        if (ext == "rtf")
        {
            var rawRtf = DecodeUtf8StripBom(data);
            var extracted = ExtractPlainTextFromRtf(rawRtf);
            if (extracted is null)
                return new FileReadOutcome(false, "Could not read that document.");

            var (assembled, truncated) = WindowTextReaderHelpers.Assemble([extracted], maxChars, redactSecrets);
            if (string.IsNullOrWhiteSpace(assembled))
                return new FileReadOutcome(false, "That document has no text.");

            return new FileReadOutcome(true, MakeHeader("document", truncated) + assembled);
        }

        int sampleLen = Math.Min(4096, data.Length);
        bool hasNullByte = false;
        for (int i = 0; i < sampleLen; i++)
        {
            if (data[i] == 0)
            {
                hasNullByte = true;
                break;
            }
        }
        if (hasNullByte && !PlainTextExtensions.Contains(ext))
        {
            var label = string.IsNullOrEmpty(ext) ? "no extension" : ext;
            return new FileReadOutcome(false, $"That file is not text ({label}).");
        }

        var decoded = DecodeUtf8StripBom(data);
        var scrubbed = redactSecrets ? PrivacyRedactor.RedactText(decoded) : decoded;
        bool isTruncated = scrubbed.Length > maxChars;
        var body = isTruncated ? scrubbed[..maxChars] : scrubbed;
        if (string.IsNullOrWhiteSpace(body))
            return new FileReadOutcome(false, "That file is empty.");

        return new FileReadOutcome(true, MakeHeader("text", isTruncated) + body);
    }

    private static string DecodeUtf8StripBom(byte[] data)
    {
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(data);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    /// <summary>
    /// Extracts plain text from an RTF document without invoking WebKit/HTML parsers.
    /// Returns <c>null</c> if the content does not begin with a genuine <c>{\rtf</c> header.
    /// </summary>
    internal static string? ExtractPlainTextFromRtf(string raw)
    {
        var trimmed = (raw ?? string.Empty).TrimStart();
        if (!trimmed.StartsWith(@"{\rtf", StringComparison.OrdinalIgnoreCase))
            return null;

        var sb = new StringBuilder(trimmed.Length / 2);
        var skipStack = new Stack<bool>();
        bool skipGroup = false;
        int i = 0;
        int n = trimmed.Length;

        static bool IsSkippedDestination(string word) => word is
            "fonttbl" or "colortbl" or "stylesheet" or "info" or "pict" or "object" or "header" or "footer" or "generator" or "xmlnstbl";

        while (i < n)
        {
            char c = trimmed[i];
            if (c == '{')
            {
                skipStack.Push(skipGroup);
                i++;
                if (i + 1 < n && trimmed[i] == '\\' && trimmed[i + 1] == '*')
                {
                    skipGroup = true;
                    i += 2;
                }
                continue;
            }
            if (c == '}')
            {
                skipGroup = skipStack.Count > 0 && skipStack.Pop();
                i++;
                continue;
            }
            if (c == '\\')
            {
                i++;
                if (i >= n) break;
                char next = trimmed[i];
                if (next is '\\' or '{' or '}')
                {
                    if (!skipGroup) sb.Append(next);
                    i++;
                    continue;
                }
                if (next == '~')
                {
                    if (!skipGroup) sb.Append(' ');
                    i++;
                    continue;
                }
                if (next == '\'' && i + 2 < n)
                {
                    if (byte.TryParse(trimmed.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b) && !skipGroup)
                        sb.Append((char)b);
                    i += 3;
                    continue;
                }
                if (char.IsAsciiLetter(next))
                {
                    int wStart = i;
                    while (i < n && char.IsAsciiLetter(trimmed[i])) i++;
                    var word = trimmed[wStart..i].ToLowerInvariant();
                    if (i < n && (trimmed[i] == '-' || char.IsAsciiDigit(trimmed[i])))
                    {
                        if (trimmed[i] == '-') i++;
                        while (i < n && char.IsAsciiDigit(trimmed[i])) i++;
                    }
                    if (i < n && trimmed[i] == ' ') i++;

                    if (IsSkippedDestination(word))
                    {
                        skipGroup = true;
                    }
                    else if (!skipGroup)
                    {
                        if (word is "par" or "line") sb.Append('\n');
                        else if (word == "tab") sb.Append('\t');
                    }
                    continue;
                }
                i++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                i++;
                continue;
            }

            if (!skipGroup)
                sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static bool TryParseKindFilter(string? rawKind, out bool foldersOnly, out HashSet<string>? allowedExtensions)
    {
        foldersOnly = false;
        allowedExtensions = null;
        var k = (rawKind ?? string.Empty).Trim().ToLowerInvariant();
        if (k.Length == 0)
            return true;

        if (k is "folder" or "directory")
        {
            foldersOnly = true;
            return true;
        }
        if (KindExtensionMap.TryGetValue(k, out var set))
        {
            allowedExtensions = set;
            return true;
        }

        var ext = k.StartsWith('.') ? k[1..] : k;
        var sb = new StringBuilder(ext.Length);
        foreach (char c in ext)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
        }
        if (sb.Length == 0)
            return false;

        allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sb.ToString() };
        return true;
    }

    /// <summary>
    /// Searches local folders safely using pure <c>System.IO</c> without following symlinks or reparse points,
    /// skipping hidden/system/credential directories, sorted newest first, honoring timeout and <paramref name="ct"/>.
    /// </summary>
    public static Task<List<FoundFile>> FindFilesAsync(
        string? query,
        string? kind = null,
        int limit = DefaultResultLimit,
        TimeSpan? timeout = null,
        IReadOnlyList<string>? searchRoots = null,
        string? homeDirectory = null,
        CancellationToken ct = default)
    {
        var q = (query ?? string.Empty).Trim();
        var k = (kind ?? string.Empty).Trim();
        if (q.Length == 0 && k.Length == 0)
            return Task.FromResult(new List<FoundFile>());

        if (!TryParseKindFilter(k, out bool foldersOnly, out var allowedExtensions))
            return Task.FromResult(new List<FoundFile>());

        int clampedLimit = Math.Clamp(limit, 1, 40);
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(2.5);
        var home = !string.IsNullOrEmpty(homeDirectory)
            ? homeDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var listableHome = !string.IsNullOrEmpty(homeDirectory)
            ? homeDirectory
            : (searchRoots is { Count: > 0 } ? searchRoots[0] : home);
        var roots = new List<string>();
        if (searchRoots is { Count: > 0 })
        {
            foreach (var r in searchRoots)
            {
                if (!string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
                    roots.Add(r);
            }
        }
        else if (!string.IsNullOrEmpty(home) && Directory.Exists(home))
        {
            string[] preferred = ["Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos"];
            foreach (var sub in preferred)
            {
                var candidate = Path.Combine(home, sub);
                if (Directory.Exists(candidate))
                    roots.Add(candidate);
            }
            if (roots.Count == 0)
                roots.Add(home);
        }

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var deadline = DateTimeOffset.UtcNow + effectiveTimeout;
            var matches = new List<FoundFile>();
            var stack = new Stack<(string Dir, int Depth)>();
            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
            };

            foreach (var root in roots)
                stack.Push((root, 0));

            int visited = 0;
            while (stack.Count > 0 && visited < MaxVisitedEntries && DateTimeOffset.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var (dir, depth) = stack.Pop();
                if (depth > MaxWalkDepth)
                    continue;

                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", enumOpts);
                }
                catch
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    if ((visited & 63) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (DateTimeOffset.UtcNow >= deadline)
                            break;
                    }
                    if (++visited > MaxVisitedEntries)
                        break;

                    if (entry.Name.StartsWith('.'))
                        continue;

                    FileAttributes entryAttrs;
                    try
                    {
                        entryAttrs = entry.Attributes;
                    }
                    catch
                    {
                        continue;
                    }

                    if ((entryAttrs & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget is not null)
                        continue;

                    bool isDir = (entryAttrs & FileAttributes.Directory) != 0;
                    var fullPath = entry.FullName;

                    if (isDir)
                    {
                        if (SkippedWalkDirectories.Contains(entry.Name))
                            continue;
                        if (ReadBlockReason(fullPath) is not null)
                            continue;

                        if (foldersOnly &&
                            IsListable(fullPath, listableHome) &&
                            (q.Length == 0 || entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
                        {
                            DateTimeOffset? mod = null;
                            try { mod = new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero); } catch { }
                            matches.Add(new FoundFile(fullPath, entry.Name, mod, null));
                        }

                        if (depth < MaxWalkDepth)
                            stack.Push((fullPath, depth + 1));
                        continue;
                    }

                    if (foldersOnly)
                        continue;

                    if (allowedExtensions is not null)
                    {
                        var fileExt = Path.GetExtension(entry.Name).TrimStart('.');
                        if (!allowedExtensions.Contains(fileExt))
                            continue;
                    }

                    if (q.Length > 0 && !entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!IsListable(fullPath, listableHome))
                        continue;

                    DateTimeOffset? modified = null;
                    long? size = null;
                    try
                    {
                        modified = new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero);
                        if (entry is FileInfo fi) size = fi.Length;
                    }
                    catch { }

                    matches.Add(new FoundFile(fullPath, entry.Name, modified, size));
                }
            }

            matches.Sort(static (a, b) =>
            {
                var ma = a.Modified ?? DateTimeOffset.MinValue;
                var mb = b.Modified ?? DateTimeOffset.MinValue;
                int cmp = mb.CompareTo(ma);
                return cmp != 0 ? cmp : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });

            if (matches.Count > clampedLimit)
                matches.RemoveRange(clampedLimit, matches.Count - clampedLimit);

            return matches;
        }, ct);
    }

    public static string FormatResults(
        IReadOnlyList<FoundFile> files,
        string query,
        string? homeDirectory = null)
    {
        var qClip = (query ?? string.Empty).Length <= 60 ? (query ?? string.Empty) : query![..60];
        if (files is null || files.Count == 0)
            return $"No files found for \"{qClip}\".";

        var home = (!string.IsNullOrEmpty(homeDirectory)
            ? homeDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).TrimEnd('/', '\\');

        var lines = new List<string>(files.Count);
        foreach (var file in files)
        {
            string shown = file.Path;
            if (!string.IsNullOrEmpty(home) &&
                shown.Length > home.Length &&
                shown.StartsWith(home, StringComparison.OrdinalIgnoreCase) &&
                (shown[home.Length] == '/' || shown[home.Length] == '\\'))
            {
                shown = "~" + shown[home.Length..];
            }

            var detail = new List<string>(2);
            if (file.Modified is { } mod)
                detail.Add($"modified {mod.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
            if (file.SizeBytes is { } size)
            {
                detail.Add(size >= 1_048_576
                    ? string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", size / 1_048_576.0)
                    : $"{Math.Max(1, size / 1024)} KB");
            }
            lines.Add(detail.Count == 0 ? shown : $"{shown} ({string.Join(", ", detail)})");
        }

        return $"FILES matching \"{qClip}\" (newest first; use read_file with a path to read one):\n"
            + string.Join("\n", lines);
    }
}
