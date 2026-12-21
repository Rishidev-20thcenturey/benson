using System.Runtime.InteropServices;
using Benson.Core.Models;
using Benson.Linux.Platform.Vision;

namespace Benson.Linux.Platform.Portal;

/// <summary>Minimal GStreamer bindings: build a pipeline ending in an appsink and pull BGRx frames from it.</summary>
internal static unsafe class Gst
{
    private const string LibGst = "libgstreamer-1.0.so.0";
    private const string LibGstApp = "libgstapp-1.0.so.0";
    private const string LibGlib = "libglib-2.0.so.0";

    public const int StateNull = 1;
    public const int StatePlaying = 4;
    public const int MapRead = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct MapInfo
    {
        public IntPtr memory;
        public int flags;
        public IntPtr data;
        public nuint size;
        public nuint maxsize;
        public IntPtr user0, user1, user2, user3;
        public IntPtr reserved0, reserved1, reserved2, reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GError
    {
        public uint domain;
        public int code;
        public IntPtr message;
    }

    [DllImport(LibGst)] public static extern int gst_init_check(IntPtr argc, IntPtr argv, out IntPtr error);
    [DllImport(LibGst)] public static extern IntPtr gst_parse_launch(string description, out IntPtr error);
    [DllImport(LibGst)] public static extern IntPtr gst_bin_get_by_name(IntPtr bin, string name);
    [DllImport(LibGst)] public static extern int gst_element_set_state(IntPtr element, int state);
    [DllImport(LibGst)] public static extern void gst_object_unref(IntPtr obj);
    [DllImport(LibGst)] public static extern void gst_mini_object_unref(IntPtr obj);
    [DllImport(LibGst)] public static extern IntPtr gst_sample_get_buffer(IntPtr sample);
    [DllImport(LibGst)] public static extern IntPtr gst_sample_get_caps(IntPtr sample);
    [DllImport(LibGst)] public static extern IntPtr gst_caps_get_structure(IntPtr caps, uint index);
    [DllImport(LibGst)] public static extern int gst_structure_get_int(IntPtr structure, string field, out int value);
    [DllImport(LibGst)] public static extern int gst_buffer_map(IntPtr buffer, ref MapInfo info, int flags);
    [DllImport(LibGst)] public static extern void gst_buffer_unmap(IntPtr buffer, ref MapInfo info);
    [DllImport(LibGst)] public static extern IntPtr gst_element_factory_find(string name);
    [DllImport(LibGstApp)] public static extern IntPtr gst_app_sink_try_pull_sample(IntPtr appsink, ulong timeoutNs);
    [DllImport(LibGlib)] public static extern void g_error_free(IntPtr error);

    private static readonly object InitLock = new();
    private static bool? s_initialized;

    public static bool TryInit(out string? error)
    {
        lock (InitLock)
        {
            error = null;
            if (s_initialized is { } done) return done;
            try
            {
                if (gst_init_check(IntPtr.Zero, IntPtr.Zero, out IntPtr err) == 0)
                {
                    error = ErrorText(err) ?? "GStreamer failed to initialize";
                    s_initialized = false;
                    return false;
                }
                s_initialized = true;
                return true;
            }
            catch (DllNotFoundException)
            {
                error = "GStreamer is not installed (libgstreamer1.0-0).";
                s_initialized = false;
                return false;
            }
        }
    }

    public static bool HasElement(string factory)
    {
        if (!TryInit(out _)) return false;
        IntPtr f = gst_element_factory_find(factory);
        if (f == IntPtr.Zero) return false;
        gst_object_unref(f);
        return true;
    }

    public static string? ErrorText(IntPtr err)
    {
        if (err == IntPtr.Zero) return null;
        try
        {
            var e = Marshal.PtrToStructure<GError>(err);
            return Marshal.PtrToStringUTF8(e.message);
        }
        finally
        {
            g_error_free(err);
        }
    }
}

/// <summary>
/// Frames from a GStreamer pipeline that ends in "appsink name=sink" and produces BGRx. For Wayland this is
/// pipewiresrc on the portal's ScreenCast stream; CI runs the same code on videotestsrc. ScreenCast only sends
/// a frame when the screen changes, so the newest frame is kept and returned until a new one arrives.
/// </summary>
internal sealed unsafe class GstFrameSource : IFrameSource
{
    private readonly object _lock = new();
    private readonly Func<IReadOnlyList<RectD>> _displays;
    private IntPtr _pipeline;
    private IntPtr _sink;
    private byte[]? _last;
    private int _lastW, _lastH;
    private bool _disposed;

    public string Name { get; }
    public string? Problem { get; private set; }

    /// <param name="pipeline">gst-launch syntax; must contain "appsink name=sink".</param>
    /// <param name="displays">Logical monitor rectangles; frames are scaled to these when the stream is HiDPI.</param>
    public GstFrameSource(string name, string pipeline, Func<IReadOnlyList<RectD>> displays)
    {
        Name = name;
        _displays = displays;
        if (!Gst.TryInit(out var err))
        {
            Problem = err;
            return;
        }
        IntPtr p = Gst.gst_parse_launch(pipeline, out IntPtr perr);
        if (p == IntPtr.Zero)
        {
            Problem = Gst.ErrorText(perr) ?? "Could not build the capture pipeline";
            return;
        }
        if (perr != IntPtr.Zero) Gst.ErrorText(perr);
        IntPtr sink = Gst.gst_bin_get_by_name(p, "sink");
        if (sink == IntPtr.Zero)
        {
            Gst.gst_object_unref(p);
            Problem = "Capture pipeline has no appsink";
            return;
        }
        _pipeline = p;
        _sink = sink;
        Gst.gst_element_set_state(_pipeline, Gst.StatePlaying);
    }

    public bool IsAvailable => _sink != IntPtr.Zero && !_disposed;

    public IReadOnlyList<RectD> Displays() => _displays();

    /// <summary>Pulls the newest frame, waiting up to <paramref name="waitMs"/> for the first one.</summary>
    public (byte[] Bgra, int Width, int Height)? Latest(int waitMs)
    {
        lock (_lock)
        {
            if (!IsAvailable) return null;
            // Drain to the newest sample (appsink keeps at most one with drop=true).
            ulong timeout = _last is null ? (ulong)Math.Max(0, waitMs) * 1_000_000UL : 0UL;
            for (int i = 0; i < 4; i++)
            {
                IntPtr sample = Gst.gst_app_sink_try_pull_sample(_sink, i == 0 ? timeout : 0);
                if (sample == IntPtr.Zero) break;
                try { CopySample(sample); }
                finally { Gst.gst_mini_object_unref(sample); }
            }
            return _last is null ? null : (_last, _lastW, _lastH);
        }
    }

    private void CopySample(IntPtr sample)
    {
        IntPtr caps = Gst.gst_sample_get_caps(sample);
        IntPtr buffer = Gst.gst_sample_get_buffer(sample);
        if (caps == IntPtr.Zero || buffer == IntPtr.Zero) return;
        IntPtr st = Gst.gst_caps_get_structure(caps, 0);
        if (st == IntPtr.Zero) return;
        if (Gst.gst_structure_get_int(st, "width", out int w) == 0 || Gst.gst_structure_get_int(st, "height", out int h) == 0) return;
        if (w <= 0 || h <= 0) return;
        var map = new Gst.MapInfo();
        if (Gst.gst_buffer_map(buffer, ref map, Gst.MapRead) == 0) return;
        try
        {
            int stride = w * 4;
            int srcStride = h > 0 ? (int)((long)map.size / h) : stride;
            if (srcStride < stride || (long)map.size < (long)srcStride * h) return;
            var dst = _last is not null && _lastW == w && _lastH == h ? _last : new byte[stride * h];
            fixed (byte* d = dst)
            {
                byte* s = (byte*)map.data;
                for (int row = 0; row < h; row++)
                {
                    Buffer.MemoryCopy(s + (long)row * srcStride, d + (long)row * stride, stride, stride);
                    for (int x = 3; x < stride; x += 4) d[(long)row * stride + x] = 255;
                }
            }
            _last = dst;
            _lastW = w;
            _lastH = h;
        }
        finally
        {
            Gst.gst_buffer_unmap(buffer, ref map);
        }
    }

    public RawFrame? Capture(RectD region, byte[]? reuse = null)
    {
        var latest = Latest(1500);
        if (latest is not { } f) return null;
        var displays = _displays();
        RectD screen = displays.Count > 0 ? displays[0] : new RectD(0, 0, f.Width, f.Height);
        // Stream frames can be larger than the logical screen on HiDPI; map logical regions onto them.
        double sx = f.Width / Math.Max(1.0, screen.Width);
        double sy = f.Height / Math.Max(1.0, screen.Height);
        var clip = region.Intersect(screen);
        if (clip.IsEmpty) return null;
        int px = (int)Math.Floor((clip.X - screen.X) * sx), py = (int)Math.Floor((clip.Y - screen.Y) * sy);
        int pw = Math.Max(1, Math.Min(f.Width - px, (int)Math.Ceiling(clip.Width * sx)));
        int ph = Math.Max(1, Math.Min(f.Height - py, (int)Math.Ceiling(clip.Height * sy)));
        int outW = (int)Math.Round(clip.Width), outH = (int)Math.Round(clip.Height);

        var crop = new byte[pw * 4 * ph];
        for (int row = 0; row < ph; row++)
            Buffer.BlockCopy(f.Bgra, ((py + row) * f.Width + px) * 4, crop, row * pw * 4, pw * 4);
        if (pw == outW && ph == outH)
            return new RawFrame { Bgra = crop, Width = pw, Height = ph, Stride = pw * 4, Bounds = new RectD(clip.X, clip.Y, outW, outH) };

        using var bmp = Imaging.ToBitmap(crop, pw, ph, pw * 4);
        using var scaled = Imaging.Resize(bmp, Math.Max(1, outW), Math.Max(1, outH));
        var bgra = Imaging.ToBgra(scaled, out int w2, out int h2, out int s2);
        return new RawFrame { Bgra = bgra, Width = w2, Height = h2, Stride = s2, Bounds = new RectD(clip.X, clip.Y, w2, h2) };
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_pipeline != IntPtr.Zero)
            {
                try { Gst.gst_element_set_state(_pipeline, Gst.StateNull); } catch { }
                if (_sink != IntPtr.Zero) Gst.gst_object_unref(_sink);
                Gst.gst_object_unref(_pipeline);
                _pipeline = IntPtr.Zero;
                _sink = IntPtr.Zero;
            }
        }
    }
}
