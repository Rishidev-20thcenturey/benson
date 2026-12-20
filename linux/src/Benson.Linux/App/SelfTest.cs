using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.Models;
using Benson.Core.Vision;
using Benson.Linux.Platform;
using Benson.Linux.Platform.AtSpi;
using Benson.Linux.Platform.Input;
using Benson.Linux.Platform.Portal;
using Benson.Linux.Platform.Security;
using Benson.Linux.Platform.Tools;
using Benson.Linux.Platform.Vision;

namespace Benson.Linux.App;

/// <summary>
/// "benson --self-test": checks each part of the platform layer on this machine and reports what works.
/// CI runs it under Xvfb with a small GTK window. Options:
///   --json                 machine-readable output
///   --type TEXT            type TEXT into the focused field with synthetic keys, then read it back through AT-SPI
///   --press LABEL          press the button with this label through AT-SPI
///   --keyring              save, read and delete a throwaway keyring item (separate service name)
///   --gstreamer            pull a frame from a GStreamer test pipeline (checks the Wayland capture path's bindings)
///   --require a,b,c        exit 1 unless these checks pass (default: session,capture,pointer)
/// </summary>
internal static class SelfTest
{
    private sealed record Check(string Name, bool Ok, string Detail);

    public static int Run(IReadOnlyList<string> args)
    {
        bool json = args.Contains("--json");
        string? typeText = Value(args, "--type");
        string? press = Value(args, "--press");
        bool keyring = args.Contains("--keyring");
        bool gst = args.Contains("--gstreamer");
        var required = (Value(args, "--require") ?? "session,capture,pointer").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var checks = new List<Check>();
        var session = LinuxSession.Current();
        checks.Add(new Check("session", session.Server != DisplayServer.None, session.Describe()));

        LinuxPlatform? platform = null;
        try
        {
            platform = LinuxPlatform.CreateAsync(session, monitorInput: false, new CommandLineClipboard(session.IsWayland), () => false, () => 9222)
                .WaitAsync(TimeSpan.FromMinutes(3)).GetAwaiter().GetResult();
            checks.Add(new Check("platform", platform.Problem is null, platform.Problem ?? $"input {platform.Input.BackendName}, capture {platform.Vision.SourceName}"));
        }
        catch (Exception ex)
        {
            checks.Add(new Check("platform", false, ex.Message));
        }

        if (platform is not null)
        {
            checks.Add(CheckCapture(platform));
            checks.Add(CheckPointer(platform));
            checks.Add(CheckFrontmost(platform));
            var (axCheck, snapshot) = CheckAccessibility(platform);
            checks.Add(axCheck);
            if (typeText is not null) checks.Add(CheckTyping(platform, typeText));
            if (press is not null) checks.Add(CheckPress(platform, press));
            checks.Add(new Check("ocr", TesseractOcr.IsAvailable, TesseractOcr.IsAvailable ? "tesseract found" : "tesseract not installed (optional)"));
        }
        if (keyring) checks.Add(CheckKeyring());
        if (gst) checks.Add(CheckGStreamer());

        bool ok = required.All(r => checks.FirstOrDefault(c => c.Name == r)?.Ok == true);
        if (json)
        {
            var arr = new JsonArray();
            foreach (var c in checks) arr.Add(new JsonObject { ["name"] = c.Name, ["ok"] = c.Ok, ["detail"] = c.Detail });
            Console.WriteLine(new JsonObject { ["ok"] = ok, ["session"] = session.Describe(), ["checks"] = arr }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            Console.WriteLine($"Benson self-test: {session.Describe()}");
            foreach (var c in checks) Console.WriteLine($"  [{(c.Ok ? "ok" : "--")}] {c.Name}: {c.Detail}");
            Console.WriteLine(ok ? "Result: ok" : $"Result: failed (required: {string.Join(", ", required)})");
        }
        try { platform?.Dispose(); } catch { }
        return ok ? 0 : 1;
    }

    private static string? Value(IReadOnlyList<string> args, string name)
    {
        for (int i = 0; i < args.Count - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    private static Check CheckCapture(LinuxPlatform p)
    {
        try
        {
            var frame = p.Vision.CaptureActiveContextAsync(privacyShieldEnabled: false, maxWidth: 1280).GetAwaiter().GetResult();
            if (frame.JpegData.Length == 0) return new Check("capture", false, $"no frame from {p.Vision.SourceName}");
            return new Check("capture", true, $"{frame.LogicalBounds.Width}x{frame.LogicalBounds.Height} screen, {frame.JpegData.Length / 1024} KB JPEG, dHash {frame.DHash:x16}, {frame.CaptureMs} ms");
        }
        catch (Exception ex)
        {
            return new Check("capture", false, ex.Message);
        }
    }

    private static Check CheckPointer(LinuxPlatform p)
    {
        if (!p.Input.IsAvailable) return new Check("pointer", false, p.Input.BackendName);
        var displays = p.Vision.HasPermission ? new[] { p.Desktop?.Connection.Monitors()[0].Bounds ?? new RectD(0, 0, 800, 600) } : [new RectD(0, 0, 800, 600)];
        var target = new PointD(Math.Round(displays[0].X + displays[0].Width * 0.37), Math.Round(displays[0].Y + displays[0].Height * 0.41));
        p.Input.GlideMouseAsync(target).GetAwaiter().GetResult();
        Thread.Sleep(80);
        var now = p.Input.CurrentMouseLocation();
        bool ok = now.DistanceTo(target) < 2.5;
        return new Check("pointer", ok, $"moved to ({target.X},{target.Y}), pointer reports ({now.X},{now.Y})");
    }

    private static Check CheckFrontmost(LinuxPlatform p)
    {
        var f = p.Accessibility.GetFrontmostApp();
        string title = p.Accessibility.FocusedWindowHint(f.Pid);
        return new Check("frontmost", f.Pid > 0, f.Pid > 0 ? $"{f.AppName} ({f.ProcessName}, pid {f.Pid}): \"{title}\"" : "no active window");
    }

    private static (Check, AccessibilitySnapshot?) CheckAccessibility(LinuxPlatform p)
    {
        if (!p.Accessibility.HasPermission) return (new Check("atspi", false, "AT-SPI bus unavailable"), null);
        var sw = Stopwatch.StartNew();
        var snap = p.Accessibility.CaptureFrontmostSnapshot(maxElements: 60, maxDepth: 14);
        string sample = string.Join("; ", snap.Nodes.Take(8).Select(n => $"{n.Role} \"{n.Title}\""));
        return (new Check("atspi", snap.Nodes.Count > 0, $"{snap.Nodes.Count} elements in {sw.ElapsedMilliseconds} ms: {sample}"), snap);
    }

    private static Check CheckTyping(LinuxPlatform p, string text)
    {
        if (!p.Input.IsAvailable) return new Check("typing", false, "no input backend");
        var snap = p.Accessibility.CaptureFrontmostSnapshot(maxElements: 60, maxDepth: 14);
        var field = snap.Nodes.FirstOrDefault(n => n.Role is "Edit" or "ComboBox");
        if (field is not null)
        {
            p.Input.ClickAsync(field.Center).GetAwaiter().GetResult();
            Thread.Sleep(200);
        }
        p.Input.TypeTextAsync(text).GetAwaiter().GetResult();
        Thread.Sleep(300);
        var after = p.Accessibility.CaptureFrontmostSnapshot(maxElements: 60, maxDepth: 14);
        var read = after.Nodes.FirstOrDefault(n => n.Role is "Edit" or "ComboBox");
        bool ok = read?.Value is { } v && v.Contains(text, StringComparison.Ordinal);
        return new Check("typing", ok, $"typed \"{text}\"; field reads \"{read?.Value ?? "(no field)"}\"");
    }

    private static Check CheckPress(LinuxPlatform p, string label)
    {
        var snap = p.Accessibility.CaptureFrontmostSnapshot(maxElements: 60, maxDepth: 14);
        var node = snap.Nodes.FirstOrDefault(n => n.Title.Equals(label, StringComparison.OrdinalIgnoreCase) || n.Title.Replace("_", string.Empty).Equals(label, StringComparison.OrdinalIgnoreCase));
        if (node is null) return new Check("press", false, $"no element named \"{label}\"");
        var r = p.Accessibility.Press(node.Id);
        return new Check("press", r.Ok, r.Output);
    }

    private static Check CheckKeyring()
    {
        using var store = new SecretServiceStore("com.kenveroworks.benson.selftest");
        if (!store.IsAvailable()) return new Check("keyring", false, "no Secret Service on the session bus");
        string value = $"selftest-{Guid.NewGuid():N}";
        bool saved = store.Save(value, SecretAccount.Jev);
        store.InvalidateCache();
        string? read = store.Load(SecretAccount.Jev);
        bool deleted = store.Delete(SecretAccount.Jev);
        store.InvalidateCache();
        string? after = store.Load(SecretAccount.Jev);
        bool ok = saved && read == value && deleted && after is null;
        return new Check("keyring", ok, $"save {saved}, read back {(read == value ? "matches" : "differs")}, delete {deleted}, gone {after is null}{(store.LastError is { } e ? $" ({e})" : string.Empty)}");
    }

    private static Check CheckGStreamer()
    {
        const string pipeline = "videotestsrc pattern=smpte num-buffers=30 ! video/x-raw,width=320,height=240 ! videoconvert ! video/x-raw,format=BGRx ! appsink name=sink max-buffers=1 drop=true sync=false";
        using var src = new GstFrameSource("test", pipeline, () => [new RectD(0, 0, 320, 240)]);
        if (!src.IsAvailable) return new Check("gstreamer", false, src.Problem ?? "pipeline unavailable");
        var frame = src.Capture(new RectD(0, 0, 320, 240));
        if (frame is null) return new Check("gstreamer", false, "no frame from appsink");
        ulong hash = VisionMath.ComputeDHashBgra(frame.Bgra, frame.Width, frame.Height, frame.Stride);
        // SMPTE bars are far from uniform, so the frame must not be blank.
        bool varied = frame.Bgra.Where((_, i) => i % 4 == 0).Distinct().Count() > 4;
        return new Check("gstreamer", varied, $"{frame.Width}x{frame.Height} BGRx frame, dHash {hash:x16}");
    }
}
