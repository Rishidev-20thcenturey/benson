using Benson.Core.Models;
using Benson.Linux.Platform.DBus;
using Benson.Linux.Platform.Input;
using Benson.Linux.Platform.Vision;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Benson.Linux.Platform.Portal;

internal sealed record PortalOptions(
    string? RestoreTokenPath = null,
    TimeSpan? ConsentTimeout = null);

/// <summary>A ScreenCast stream: its PipeWire node and where it sits in the desktop (logical pixels).</summary>
internal sealed record PortalStream(uint NodeId, RectD Bounds);

/// <summary>
/// One RemoteDesktop session with a ScreenCast stream of the monitor, which is how Wayland desktops
/// (GNOME, KDE Plasma and others with xdg-desktop-portal) allow an app to see the screen and send input.
/// The desktop asks the user once; Benson keeps the restore token so later starts do not ask again.
/// </summary>
internal sealed class PortalSession : IDisposable
{
    private const string RemoteDesktopIface = "org.freedesktop.portal.RemoteDesktop";
    private const string ScreenCastIface = "org.freedesktop.portal.ScreenCast";
    private const uint DeviceKeyboard = 1;
    private const uint DevicePointer = 2;
    private const uint SourceMonitor = 1;
    private const uint PersistUntilRevoked = 2;

    private DBusConnection? _bus;
    private string? _session;
    private SafeFileHandle? _pipewireFd;
    private bool _disposed;

    public bool IsActive => _session is not null && !_disposed;
    public string? Problem { get; private set; }
    public IReadOnlyList<PortalStream> Streams { get; private set; } = Array.Empty<PortalStream>();
    public uint RemoteDesktopVersion { get; private set; }
    public DBusConnection? Bus => _bus;
    public string? SessionHandle => _session;

    public static string DefaultRestoreTokenPath =>
        Path.Combine(Benson.Core.Models.BensonPaths.DataDirectory, "portal-restore-token");

    public static async Task<PortalSession?> TryStartAsync(PortalOptions options)
    {
        var s = new PortalSession();
        await s.StartAsync(options).ConfigureAwait(false);
        return s;
    }

    private async Task StartAsync(PortalOptions options)
    {
        var timeout = options.ConsentTimeout ?? TimeSpan.FromMinutes(2);
        try
        {
            _bus = await DBusConnection.ConnectSessionAsync().ConfigureAwait(false);
            if (_bus is null)
            {
                Problem = "No session bus.";
                return;
            }
            RemoteDesktopVersion = await PortalRequests.GetVersionAsync(_bus, RemoteDesktopIface).ConfigureAwait(false) ?? 0;
            if (RemoteDesktopVersion == 0)
            {
                Problem = "This desktop's portal has no RemoteDesktop interface (install xdg-desktop-portal-gnome or -kde).";
                return;
            }

            var created = await PortalRequests.CallAsync(_bus, RemoteDesktopIface, "CreateSession", "a{sv}",
                (ref MessageWriter _) => { },
                [new PortalOption("session_handle_token", PortalRequests.NewToken("bensonsession"))],
                TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (created is not { Ok: true } || !created.Results.TryGetValue("session_handle", out var handle))
            {
                Problem = "The portal refused to create a remote desktop session.";
                return;
            }
            if (handle.Type == VariantValueType.Variant) handle = handle.GetVariantValue();
            string session = handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();

            string tokenPath = options.RestoreTokenPath ?? DefaultRestoreTokenPath;
            string? restore = ReadToken(tokenPath);
            var deviceOptions = new List<PortalOption> { new("types", DeviceKeyboard | DevicePointer) };
            if (RemoteDesktopVersion >= 2)
            {
                deviceOptions.Add(new PortalOption("persist_mode", PersistUntilRevoked));
                if (restore is not null) deviceOptions.Add(new PortalOption("restore_token", restore));
            }
            var devices = await PortalRequests.CallAsync(_bus, RemoteDesktopIface, "SelectDevices", "oa{sv}",
                (ref MessageWriter w) => w.WriteObjectPath(session), deviceOptions, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (devices is not { Ok: true })
            {
                Problem = "The portal refused keyboard and pointer control.";
                return;
            }

            var sources = await PortalRequests.CallAsync(_bus, ScreenCastIface, "SelectSources", "oa{sv}",
                (ref MessageWriter w) => w.WriteObjectPath(session),
                [new PortalOption("types", SourceMonitor), new PortalOption("multiple", false)],
                TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (sources is not { Ok: true })
            {
                Problem = "The portal refused screen sharing.";
                return;
            }

            var started = await PortalRequests.CallAsync(_bus, RemoteDesktopIface, "Start", "osa{sv}",
                (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(session);
                    w.WriteString(string.Empty);
                }, [], timeout).ConfigureAwait(false);
            if (started is not { Ok: true })
            {
                Problem = started is null
                    ? "No answer to the screen sharing request (was the dialog closed?)."
                    : "Screen sharing and remote control were not allowed.";
                return;
            }

            Streams = ParseStreams(started.Results);
            if (started.Results.TryGetValue("restore_token", out var tok) && tok.Type == VariantValueType.String)
                WriteToken(tokenPath, tok.GetString());
            _session = session;
            if (Streams.Count == 0) Problem = "The portal granted control but no screen stream.";
        }
        catch (Exception ex)
        {
            Problem = $"Portal error: {ex.Message}";
        }
    }

    /// <summary>Parses the "streams" result a(ua{sv}) into node IDs and logical bounds.</summary>
    public static List<PortalStream> ParseStreams(Dictionary<string, VariantValue> results)
    {
        var list = new List<PortalStream>();
        if (!results.TryGetValue("streams", out var streams)) return list;
        if (streams.Type == VariantValueType.Variant) streams = streams.GetVariantValue();
        if (streams.Type != VariantValueType.Array) return list;
        for (int i = 0; i < streams.Count; i++)
        {
            var item = streams.GetItem(i);
            if (item.Type == VariantValueType.Variant) item = item.GetVariantValue();
            if (item.Type != VariantValueType.Struct || item.Count < 2) continue;
            uint node = item.GetItem(0).GetUInt32();
            var props = item.GetItem(1);
            int x = 0, y = 0, w = 0, h = 0;
            for (int j = 0; j < props.Count; j++)
            {
                var kv = props.GetDictionaryEntry(j);
                string key = kv.Key.GetString();
                var val = kv.Value.Type == VariantValueType.Variant ? kv.Value.GetVariantValue() : kv.Value;
                if (val.Type != VariantValueType.Struct || val.Count < 2) continue;
                if (key == "position") { x = val.GetItem(0).GetInt32(); y = val.GetItem(1).GetInt32(); }
                else if (key == "size") { w = val.GetItem(0).GetInt32(); h = val.GetItem(1).GetInt32(); }
            }
            list.Add(new PortalStream(node, new RectD(x, y, w, h)));
        }
        return list;
    }

    private static string? ReadToken(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() is { Length: > 0 } t ? t : null : null; }
        catch { return null; }
    }

    private static void WriteToken(string path, string token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, token);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
        }
    }

    /// <summary>A PipeWire frame source for the first stream, through GStreamer; the Screenshot portal when that is missing.</summary>
    public IFrameSource CreateFrameSource()
    {
        if (_bus is null || _session is null || Streams.Count == 0) return new UnavailableFrameSource(Problem ?? "no stream");
        var stream = Streams[0];
        IReadOnlyList<RectD> Displays() => Streams.Select(s => s.Bounds).Where(b => b.Width > 0).DefaultIfEmpty(stream.Bounds).ToList();

        if (Gst.HasElement("pipewiresrc") && Gst.HasElement("appsink"))
        {
            try
            {
                var fd = OpenPipeWireRemote();
                if (fd is not null)
                {
                    _pipewireFd = fd;
                    string pipeline = $"pipewiresrc fd={fd.DangerousGetHandle()} path={stream.NodeId} always-copy=true do-timestamp=true keepalive-time=1000 ! videoconvert ! video/x-raw,format=BGRx ! appsink name=sink max-buffers=1 drop=true sync=false";
                    var src = new GstFrameSource("Wayland (ScreenCast portal + PipeWire)", pipeline, Displays);
                    if (src.IsAvailable) return src;
                    src.Dispose();
                }
            }
            catch
            {
            }
        }
        return new ScreenshotPortalFrameSource(_bus, Displays);
    }

    private SafeFileHandle? OpenPipeWireRemote()
    {
        if (_bus is null || _session is null) return null;
        try
        {
            return _bus.CallAsync(PortalRequests.Destination, PortalRequests.ObjectPath, ScreenCastIface, "OpenPipeWireRemote", "oa{sv}",
                (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(_session);
                    PortalRequests.WriteOptions(ref w, []);
                },
                static (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>(),
                TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }

    public Task NotifyAsync(string member, string signature, BodyWriter args)
    {
        if (_bus is null || _session is null) return Task.CompletedTask;
        string session = _session;
        return _bus.CallVoidAsync(PortalRequests.Destination, PortalRequests.ObjectPath, RemoteDesktopIface, member, signature,
            (ref MessageWriter w) =>
            {
                w.WriteObjectPath(session);
                PortalRequests.WriteOptions(ref w, []);
                args(ref w);
            }, TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_bus is not null && _session is not null)
        {
            try
            {
                _bus.CallVoidAsync(PortalRequests.Destination, _session, "org.freedesktop.portal.Session", "Close", null, null, TimeSpan.FromSeconds(2))
                    .Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
        }
        _pipewireFd?.Dispose();
        _bus?.Dispose();
    }
}

/// <summary>
/// Input through the RemoteDesktop portal. The portal does not report where the pointer is, so Benson
/// tracks the last position it set (the cursor starts at the screen center).
/// </summary>
internal sealed class PortalInputBackend : IInputBackend
{
    private const int BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112;
    private readonly PortalSession _portal;
    private readonly object _lock = new();
    private PointD _pointer;
    private bool _capsLock;

    public PortalInputBackend(PortalSession portal)
    {
        _portal = portal;
        var s = portal.Streams.FirstOrDefault();
        _pointer = s is null ? PointD.Zero : s.Bounds.Center;
    }

    public string Name => "Wayland (RemoteDesktop portal)";
    public bool IsAvailable => _portal.IsActive && _portal.Streams.Count > 0;

    public PointD PointerPosition()
    {
        lock (_lock) return _pointer;
    }

    private static void Wait(Task t)
    {
        try { t.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    public void MovePointer(PointD point)
    {
        var stream = _portal.Streams.FirstOrDefault(s => s.Bounds.Contains(point)) ?? _portal.Streams.FirstOrDefault();
        if (stream is null) return;
        double x = Math.Clamp(point.X - stream.Bounds.X, 0, Math.Max(0, stream.Bounds.Width - 1));
        double y = Math.Clamp(point.Y - stream.Bounds.Y, 0, Math.Max(0, stream.Bounds.Height - 1));
        lock (_lock) _pointer = new PointD(stream.Bounds.X + x, stream.Bounds.Y + y);
        uint node = stream.NodeId;
        Wait(_portal.NotifyAsync("NotifyPointerMotionAbsolute", "oa{sv}udd", (ref MessageWriter w) =>
        {
            w.WriteUInt32(node);
            w.WriteDouble(x);
            w.WriteDouble(y);
        }));
    }

    public void Button(int button, bool down)
    {
        int code = button switch { 3 => BtnRight, 2 => BtnMiddle, _ => BtnLeft };
        Wait(_portal.NotifyAsync("NotifyPointerButton", "oa{sv}iu", (ref MessageWriter w) =>
        {
            w.WriteInt32(code);
            w.WriteUInt32(down ? 1u : 0u);
        }));
    }

    public void Scroll(int verticalClicks, int horizontalClicks)
    {
        // Discrete steps: positive is down/right in the portal, the opposite of Benson's convention.
        if (verticalClicks != 0)
        {
            int steps = -verticalClicks;
            Wait(_portal.NotifyAsync("NotifyPointerAxisDiscrete", "oa{sv}ui", (ref MessageWriter w) =>
            {
                w.WriteUInt32(0);
                w.WriteInt32(steps);
            }));
        }
        if (horizontalClicks != 0)
        {
            int steps = -horizontalClicks;
            Wait(_portal.NotifyAsync("NotifyPointerAxisDiscrete", "oa{sv}ui", (ref MessageWriter w) =>
            {
                w.WriteUInt32(1);
                w.WriteInt32(steps);
            }));
        }
    }

    public void Key(uint keysym, bool down)
    {
        if (keysym == KeySyms.CapsLock && down) _capsLock = !_capsLock;
        Wait(_portal.NotifyAsync("NotifyKeyboardKeysym", "oa{sv}iu", (ref MessageWriter w) =>
        {
            w.WriteInt32((int)keysym);
            w.WriteUInt32(down ? 1u : 0u);
        }));
    }

    public void TypeCodePoint(int codePoint)
    {
        uint keysym = KeySyms.ForCodePoint(codePoint);
        if (keysym == 0) return;
        // The compositor maps keysyms to its keymap (adding Shift where needed).
        Key(keysym, true);
        Key(keysym, false);
    }

    public void EndTyping() { }
    public void Flush() { }
    public bool IsCapsLockOn() => false;
    public void Dispose() { }
}

/// <summary>
/// Screen capture with the Screenshot portal, one still per call. Slower than a ScreenCast stream, used only
/// when GStreamer's PipeWire plugin is missing (package gstreamer1.0-pipewire).
/// </summary>
internal sealed class ScreenshotPortalFrameSource : IFrameSource
{
    private readonly DBusConnection _bus;
    private readonly Func<IReadOnlyList<RectD>> _displays;
    private (long At, byte[] Bgra, int W, int H)? _cache;

    public ScreenshotPortalFrameSource(DBusConnection bus, Func<IReadOnlyList<RectD>> displays)
    {
        _bus = bus;
        _displays = displays;
    }

    public string Name => "Wayland (Screenshot portal)";
    public bool IsAvailable => true;
    public IReadOnlyList<RectD> Displays() => _displays();

    public RawFrame? Capture(RectD region, byte[]? reuse = null)
    {
        var full = Grab();
        if (full is not { } f) return null;
        var displays = _displays();
        RectD screen = displays.Count > 0 ? displays[0] : new RectD(0, 0, f.W, f.H);
        double sx = f.W / Math.Max(1.0, screen.Width), sy = f.H / Math.Max(1.0, screen.Height);
        var clip = region.Intersect(screen);
        if (clip.IsEmpty) return null;
        int px = (int)((clip.X - screen.X) * sx), py = (int)((clip.Y - screen.Y) * sy);
        int pw = Math.Max(1, Math.Min(f.W - px, (int)Math.Ceiling(clip.Width * sx)));
        int ph = Math.Max(1, Math.Min(f.H - py, (int)Math.Ceiling(clip.Height * sy)));
        var crop = new byte[pw * ph * 4];
        for (int row = 0; row < ph; row++) Buffer.BlockCopy(f.Bgra, ((py + row) * f.W + px) * 4, crop, row * pw * 4, pw * 4);
        int outW = (int)Math.Round(clip.Width), outH = (int)Math.Round(clip.Height);
        if (pw == outW && ph == outH) return new RawFrame { Bgra = crop, Width = pw, Height = ph, Stride = pw * 4, Bounds = clip };
        using var bmp = Imaging.ToBitmap(crop, pw, ph, pw * 4);
        using var scaled = Imaging.Resize(bmp, outW, outH);
        var bgra = Imaging.ToBgra(scaled, out int w2, out int h2, out int s2);
        return new RawFrame { Bgra = bgra, Width = w2, Height = h2, Stride = s2, Bounds = new RectD(clip.X, clip.Y, w2, h2) };
    }

    private (byte[] Bgra, int W, int H)? Grab()
    {
        if (_cache is { } c && Environment.TickCount64 - c.At < 250) return (c.Bgra, c.W, c.H);
        try
        {
            var resp = PortalRequests.CallAsync(_bus, "org.freedesktop.portal.Screenshot", "Screenshot", "sa{sv}",
                (ref MessageWriter w) => w.WriteString(string.Empty),
                [new PortalOption("interactive", false), new PortalOption("modal", false)],
                TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            if (resp is not { Ok: true } || !resp.Results.TryGetValue("uri", out var uriVal)) return null;
            var uri = new Uri(uriVal.GetString());
            if (!uri.IsFile) return null;
            byte[] data = File.ReadAllBytes(uri.LocalPath);
            try { File.Delete(uri.LocalPath); } catch { }
            using var bmp = Imaging.Decode(data);
            if (bmp is null) return null;
            var bgra = Imaging.ToBgra(bmp, out int w, out int h, out _);
            _cache = (Environment.TickCount64, bgra, w, h);
            return (bgra, w, h);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() { }
}
