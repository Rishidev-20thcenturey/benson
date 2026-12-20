using System.Text;
using Benson.Core.Abstractions;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Brain;

/// <summary>
/// Opt-in local personal memory file at %LOCALAPPDATA%\Benson\memory.md:
/// - Empty or absent file = 0 prompt tokens injected
/// - Every appended bullet is passed through PrivacyRedactor.RedactText
/// - Written atomically via temp file + File.Move overwrite
/// </summary>
public sealed class JarvisMemoryStore
{
    private const int MaxMemoryFileBytes = 64 * 1024;

    private readonly object _lock = new();
    public string FilePath { get; }

    public JarvisMemoryStore(string? filePath = null)
    {
        FilePath = filePath ?? BensonPaths.MemoryFilePath;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static string ReadCappedUtf8(string path)
    {
        if (IsReparsePoint(path))
            throw new IOException("Refusing to read memory file through a reparse point or symbolic link.");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int toRead = fs.CanSeek && fs.Length < MaxMemoryFileBytes
            ? (int)Math.Max(0, fs.Length)
            : MaxMemoryFileBytes;
        if (toRead == 0) return string.Empty;

        var buffer = new byte[toRead];
        int total = 0;
        while (total < toRead)
        {
            int read = fs.Read(buffer, total, toRead - total);
            if (read <= 0) break;
            total += read;
        }
        if (total == 0) return string.Empty;
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false)
            .GetString(buffer, 0, total);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static void WriteAtomic(string content, string destination)
    {
        var dir = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (IsReparsePoint(destination))
            throw new IOException("Refusing to write memory file through a reparse point or symbolic link.");

        var tmp = Path.Combine(dir ?? ".", $".memory-{Guid.NewGuid():N}.tmp");
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var fs = new FileStream(tmp, options))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (IsReparsePoint(destination))
                throw new IOException("Refusing to write memory file through a reparse point or symbolic link.");

            File.Move(tmp, destination, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public string? LoadPromptSnippet()
    {
        lock (_lock)
        {
            if (!File.Exists(FilePath)) return null;
            try
            {
                var raw = ReadCappedUtf8(FilePath).Trim();
                if (raw.Length == 0) return null;
                var redacted = PrivacyRedactor.RedactText(raw);
                return redacted.Length <= 1800 ? redacted : redacted[..1800];
            }
            catch
            {
                return null;
            }
        }
    }

    public bool HasMemory() => LoadPromptSnippet() is not null;

    public string? AppendBullet(string rawFact)
    {
        var cleaned = PrivacyRedactor.RedactText(rawFact)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        if (cleaned.Length == 0) return null;

        lock (_lock)
        {
            var lines = new List<string>();
            if (File.Exists(FilePath) && !IsReparsePoint(FilePath))
            {
                try
                {
                    var existing = ReadCappedUtf8(FilePath);
                    foreach (var line in existing.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = line.Trim();
                        if (t.Length > 0) lines.Add(t);
                    }
                }
                catch { }
            }
            var bullet = cleaned.StartsWith("- ", StringComparison.Ordinal) ? cleaned : $"- {cleaned}";
            if (!lines.Any(l => l.Equals(bullet, StringComparison.OrdinalIgnoreCase)))
                lines.Add(bullet);
            if (lines.Count > 40)
                lines = lines.Skip(lines.Count - 40).ToList();
            WriteAtomic(string.Join("\n", lines) + "\n", FilePath);
            return bullet;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch { }
        }
    }

    public void OpenInDefaultEditor(ISystemToolsEngine tools)
    {
        lock (_lock)
        {
            if (IsReparsePoint(FilePath)) return;
            if (!File.Exists(FilePath)) WriteAtomic(string.Empty, FilePath);
        }
        tools.OpenFileInDefaultEditor(FilePath);
    }

    public static MemoryVoiceCommand? ParseVoiceCommand(string raw)
    {
        var trimChars = new[] { ' ', '\t', '\r', '\n', '.', '!', '?', ',', ';', ':' };
        var cleaned = (raw ?? string.Empty).Trim(trimChars);
        var low = cleaned.ToLowerInvariant();
        if (low is "forget my memory" or "clear my memory" or "wipe my memory" or "erase my memory" or "delete my memory" or "reset my memory")
            return new MemoryVoiceCommand(MemoryCommandKind.ForgetAll);

        string[] prefixes =
        [
            "remember that ",
            "remember i ",
            "remember my ",
            "remember to always ",
            "save to memory that ",
            "save to memory "
        ];
        foreach (var prefix in prefixes)
        {
            if (!low.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var fact = prefix is "remember i " or "remember my "
                ? cleaned["remember ".Length..].Trim()
                : cleaned[prefix.Length..].Trim();
            if (fact.Length >= 3)
                return new MemoryVoiceCommand(MemoryCommandKind.Remember, fact);
        }
        return null;
    }
}
