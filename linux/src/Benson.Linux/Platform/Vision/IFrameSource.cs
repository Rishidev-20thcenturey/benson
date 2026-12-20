using System.Runtime.InteropServices;
using Benson.Core.Models;
using Benson.Linux.Platform.X11;

namespace Benson.Linux.Platform.Vision;

/// <summary>Where screen pixels come from: XGetImage on X11, the ScreenCast portal on Wayland.</summary>
internal interface IFrameSource : IDisposable
{
    string Name { get; }
    bool IsAvailable { get; }
    /// <summary>Monitor rectangles in Benson's global coordinates, primary first.</summary>
    IReadOnlyList<RectD> Displays();
    /// <summary>Captures a region (clamped to the screen) into a BGRA frame, reusing <paramref name="reuse"/> when it fits.</summary>
    RawFrame? Capture(RectD region, byte[]? reuse = null);
}

/// <summary>X11 capture with XGetImage on the root window (works with and without a compositor).</summary>
internal sealed unsafe class X11FrameSource : IFrameSource
{
    private readonly X11Connection _conn;
    private bool _disposed;

    public X11FrameSource(X11Connection conn)
    {
        _conn = conn;
    }

    public string Name => "X11 (XGetImage)";
    public bool IsAvailable => !_disposed;

    public IReadOnlyList<RectD> Displays() => _conn.Monitors().Select(m => m.Bounds).ToList();

    public RawFrame? Capture(RectD region, byte[]? reuse = null)
    {
        if (_disposed) return null;
        var (sw, sh) = _conn.ScreenSize();
        int x = Math.Clamp((int)Math.Floor(region.X), 0, Math.Max(0, sw - 1));
        int y = Math.Clamp((int)Math.Floor(region.Y), 0, Math.Max(0, sh - 1));
        int w = Math.Clamp((int)Math.Ceiling(region.Width), 1, sw - x);
        int h = Math.Clamp((int)Math.Ceiling(region.Height), 1, sh - y);

        IntPtr image;
        lock (_conn.Sync)
        {
            image = Xlib.XGetImage(_conn.Display, _conn.Root, x, y, (uint)w, (uint)h, Xlib.AllPlanes, Xlib.ZPixmap);
        }
        if (image == IntPtr.Zero) return null;
        try
        {
            var img = (Xlib.XImage*)image;
            if (img->bits_per_pixel != 32 || img->data == IntPtr.Zero) return null;
            int srcStride = img->bytes_per_line;
            int stride = w * 4;
            byte[] buffer = reuse is not null && reuse.Length == stride * h ? reuse : new byte[stride * h];
            bool rgbOrder = img->red_mask == 0xff && img->blue_mask == 0xff0000;
            fixed (byte* dst = buffer)
            {
                byte* src = (byte*)img->data;
                for (int row = 0; row < h; row++)
                {
                    byte* s = src + row * srcStride;
                    byte* d = dst + row * stride;
                    if (!rgbOrder)
                    {
                        Buffer.MemoryCopy(s, d, stride, stride);
                        for (int i = 3; i < stride; i += 4) d[i] = 255;
                    }
                    else
                    {
                        for (int i = 0; i < stride; i += 4)
                        {
                            d[i] = s[i + 2];
                            d[i + 1] = s[i + 1];
                            d[i + 2] = s[i];
                            d[i + 3] = 255;
                        }
                    }
                }
            }
            return new RawFrame { Bgra = buffer, Width = w, Height = h, Stride = stride, Bounds = new RectD(x, y, w, h) };
        }
        finally
        {
            lock (_conn.Sync) Xlib.DestroyImage(image);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _conn.Dispose();
    }
}
