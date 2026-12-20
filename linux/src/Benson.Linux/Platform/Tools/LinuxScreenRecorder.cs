using System.Diagnostics;
using System.Globalization;
using Benson.Core.Abstractions;
using Benson.Core.Models;

namespace Benson.Linux.Platform.Tools;

/// <summary>
/// "Record my screen": ffmpeg's x11grab into ~/Videos as MP4 (H.264). Needs ffmpeg and an X11 session;
/// on Wayland Benson explains that the desktop's own recorder (GNOME: Ctrl + Shift + Alt + R) is the way.
/// </summary>
internal sealed class LinuxScreenRecorder : IScreenRecorderEngine, IDisposable
{
    private readonly LinuxSession _session;
    private readonly Func<RectD?> _primaryDisplay;
    private readonly object _lock = new();
    private Process? _ffmpeg;
    private string? _outputPath;
    private int? _countdown;

    public LinuxScreenRecorder(LinuxSession session, Func<RectD?> primaryDisplay)
    {
        _session = session;
        _primaryDisplay = primaryDisplay;
    }

    public static string? FfmpegPath => ProcessRunner.Find("/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/snap/bin/ffmpeg");

    public bool IsAvailable => _session.Backend == BackendKind.X11 && FfmpegPath is not null;

    public bool IsRecording
    {
        get { lock (_lock) return _ffmpeg is { HasExited: false }; }
    }

    public int? CountdownSeconds
    {
        get { lock (_lock) return _countdown; }
    }

    public static string DefaultOutputPath(DateTime now)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string videos = Environment.GetEnvironmentVariable("XDG_VIDEOS_DIR") is { Length: > 0 } v ? v : Path.Combine(home, "Videos");
        if (!Directory.Exists(videos)) videos = home;
        return Path.Combine(videos, $"Benson Recording {now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture)}.mp4");
    }

    public static List<string> FfmpegArguments(string display, RectD area, string outputPath) =>
    [
        "-hide_banner", "-loglevel", "error", "-y",
        "-f", "x11grab",
        "-framerate", "30",
        "-video_size", $"{(int)area.Width / 2 * 2}x{(int)area.Height / 2 * 2}",
        "-i", $"{display}+{(int)area.X},{(int)area.Y}",
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p",
        outputPath
    ];

    public async Task<string?> StartRecordingAsync(int countdownSeconds = 0, IReadOnlySet<string>? excludedAppNames = null, Action<int?>? onCountdownTick = null, Action<bool>? onRecordingChanged = null, CancellationToken ct = default)
    {
        if (!IsAvailable || IsRecording) return null;
        for (int s = Math.Clamp(countdownSeconds, 0, 10); s > 0; s--)
        {
            lock (_lock) _countdown = s;
            onCountdownTick?.Invoke(s);
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        lock (_lock) _countdown = null;
        onCountdownTick?.Invoke(null);

        var area = _primaryDisplay() ?? new RectD(0, 0, 1920, 1080);
        string output = DefaultOutputPath(DateTime.Now);
        var psi = new ProcessStartInfo(FfmpegPath!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in FfmpegArguments(Environment.GetEnvironmentVariable("DISPLAY") ?? ":0", area, output)) psi.ArgumentList.Add(a);
        foreach (var v in ProcessRunner.PrivateVariables) psi.Environment.Remove(v);
        try
        {
            var p = Process.Start(psi);
            if (p is null) return null;
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            lock (_lock)
            {
                _ffmpeg = p;
                _outputPath = output;
            }
            onRecordingChanged?.Invoke(true);
            return output;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> StopRecordingAsync()
    {
        Process? p;
        string? path;
        lock (_lock)
        {
            p = _ffmpeg;
            path = _outputPath;
            _ffmpeg = null;
            _outputPath = null;
            _countdown = null;
        }
        if (p is null) return null;
        try
        {
            if (!p.HasExited)
            {
                // "q" asks ffmpeg to finish the file cleanly.
                await p.StandardInput.WriteAsync("q").ConfigureAwait(false);
                await p.StandardInput.FlushAsync().ConfigureAwait(false);
                try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch { try { p.Kill(); } catch { } }
            }
        }
        catch
        {
        }
        finally
        {
            p.Dispose();
        }
        return path is not null && File.Exists(path) ? path : null;
    }

    public void Dispose()
    {
        if (IsRecording) StopRecordingAsync().Wait(TimeSpan.FromSeconds(6));
    }
}
