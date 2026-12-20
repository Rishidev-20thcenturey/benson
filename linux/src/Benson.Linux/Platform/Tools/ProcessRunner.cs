using System.Diagnostics;
using System.Text;

namespace Benson.Linux.Platform.Tools;

/// <summary>Starting processes safely: detached apps with no Benson environment, and capped, timed commands.</summary>
internal static class ProcessRunner
{
    /// <summary>Environment variables that must never reach an app or command Benson starts.</summary>
    public static readonly string[] PrivateVariables =
    [
        "BENSON_API_KEY", "BENSON_PROVIDER", "BENSON_MODEL", "BENSON_BASE_URL",
        "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "OPENROUTER_API_KEY", "GROQ_API_KEY", "GEMINI_API_KEY"
    ];

    public static string? Find(params string[] candidates) => candidates.FirstOrDefault(File.Exists);

    public static string? FindOnPath(string name)
    {
        if (name.Contains('/')) return File.Exists(name) ? name : null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
            catch
            {
            }
        }
        return null;
    }

    private static void ScrubEnvironment(ProcessStartInfo psi)
    {
        foreach (var v in PrivateVariables) psi.Environment.Remove(v);
        // Avalonia and .NET set these for Benson itself; apps should not inherit them.
        psi.Environment.Remove("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
    }

    /// <summary>
    /// Starts an app detached from Benson: its own session (setsid), stdio on /dev/null, and none of Benson's
    /// private variables. The app keeps running when Benson quits. No shell parses the arguments.
    /// </summary>
    public static bool LaunchDetached(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0) return false;
        string? sh = Find("/bin/sh", "/usr/bin/sh");
        if (sh is null) return false;
        string? setsid = Find("/usr/bin/setsid", "/bin/setsid");
        var psi = new ProcessStartInfo(sh)
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        psi.ArgumentList.Add("-c");
        // "$@" keeps every argument as given; the trailing & lets sh exit at once so the app is re-parented.
        psi.ArgumentList.Add(setsid is not null
            ? "exec 0</dev/null 1>/dev/null 2>/dev/null; " + setsid + " \"$@\" &"
            : "exec 0</dev/null 1>/dev/null 2>/dev/null; \"$@\" &");
        psi.ArgumentList.Add("benson-launch");
        foreach (var a in argv) psi.ArgumentList.Add(a);
        ScrubEnvironment(psi);
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(3000);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public sealed record RunResult(bool Started, int ExitCode, string Stdout, string Stderr, bool TimedOut);

    /// <summary>Runs a command and captures capped output. Never throws.</summary>
    public static async Task<RunResult> RunAsync(
        string exe,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken ct = default,
        IDictionary<string, string>? replaceEnvironment = null,
        string? stdin = null,
        int maxOutputBytes = 64 * 1024)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (replaceEnvironment is not null)
        {
            psi.Environment.Clear();
            foreach (var kv in replaceEnvironment) psi.Environment[kv.Key] = kv.Value;
        }
        else
        {
            ScrubEnvironment(psi);
        }

        Process? proc = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return new RunResult(false, -1, string.Empty, string.Empty, false);
            var outTask = ReadCappedAsync(proc.StandardOutput.BaseStream, maxOutputBytes, linked.Token);
            var errTask = ReadCappedAsync(proc.StandardError.BaseStream, Math.Min(maxOutputBytes, 16 * 1024), linked.Token);
            if (stdin is not null) await proc.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
            proc.StandardInput.Close();
            try
            {
                await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new RunResult(true, -1, string.Empty, string.Empty, TimedOut: !ct.IsCancellationRequested);
            }
            string so = await outTask.ConfigureAwait(false);
            string se = await errTask.ConfigureAwait(false);
            return new RunResult(true, proc.ExitCode, so, se, false);
        }
        catch
        {
            try { proc?.Kill(entireProcessTree: true); } catch { }
            return new RunResult(false, -1, string.Empty, string.Empty, false);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static async Task<string> ReadCappedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                int keep = (int)Math.Min(read, Math.Max(0, maxBytes - ms.Length));
                if (keep > 0) ms.Write(buf, 0, keep);
            }
        }
        catch
        {
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
