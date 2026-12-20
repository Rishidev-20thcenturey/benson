using System.Runtime.InteropServices;

namespace Benson.Linux.Platform.Audio;

/// <summary>
/// libpulse-simple: blocking record and playback streams. PipeWire provides the same API through
/// pipewire-pulse, so this works on PulseAudio and PipeWire desktops alike.
/// </summary>
internal static unsafe class PulseSimple
{
    private const string LibSimple = "libpulse-simple.so.0";
    private const string LibPulse = "libpulse.so.0";

    public const int StreamPlayback = 1;
    public const int StreamRecord = 2;
    public const int SampleS16LE = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct SampleSpec
    {
        public int format;
        public uint rate;
        public byte channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BufferAttr
    {
        public uint maxlength;
        public uint tlength;
        public uint prebuf;
        public uint minreq;
        public uint fragsize;
    }

    [DllImport(LibSimple)]
    public static extern IntPtr pa_simple_new(string? server, string name, int dir, string? dev, string streamName, ref SampleSpec ss, IntPtr map, ref BufferAttr attr, out int error);

    [DllImport(LibSimple)] public static extern int pa_simple_read(IntPtr s, byte* data, nuint bytes, out int error);
    [DllImport(LibSimple)] public static extern int pa_simple_write(IntPtr s, byte* data, nuint bytes, out int error);
    [DllImport(LibSimple)] public static extern int pa_simple_drain(IntPtr s, out int error);
    [DllImport(LibSimple)] public static extern int pa_simple_flush(IntPtr s, out int error);
    [DllImport(LibSimple)] public static extern void pa_simple_free(IntPtr s);
    [DllImport(LibPulse)] private static extern IntPtr pa_strerror(int error);

    public static string ErrorText(int error)
    {
        try
        {
            IntPtr p = pa_strerror(error);
            return p == IntPtr.Zero ? $"error {error}" : Marshal.PtrToStringUTF8(p) ?? $"error {error}";
        }
        catch
        {
            return $"error {error}";
        }
    }

    public static bool IsLibraryPresent()
    {
        try
        {
            if (NativeLibrary.TryLoad(LibSimple, out var h))
            {
                NativeLibrary.Free(h);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    /// <summary>Plays signed 16-bit little-endian mono PCM and waits until it has been heard.</summary>
    public static bool PlayPcm16(ReadOnlySpan<short> pcm, int sampleRate, string streamName, Func<bool>? cancelled = null)
    {
        var spec = new SampleSpec { format = SampleS16LE, rate = (uint)sampleRate, channels = 1 };
        var attr = new BufferAttr { maxlength = uint.MaxValue, tlength = (uint)(sampleRate / 10 * 2), prebuf = uint.MaxValue, minreq = uint.MaxValue, fragsize = uint.MaxValue };
        IntPtr s;
        try
        {
            s = pa_simple_new(null, "Benson", StreamPlayback, null, streamName, ref spec, IntPtr.Zero, ref attr, out _);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        if (s == IntPtr.Zero) return false;
        try
        {
            int chunk = sampleRate / 20; // 50 ms
            fixed (short* p = pcm)
            {
                for (int off = 0; off < pcm.Length; off += chunk)
                {
                    if (cancelled?.Invoke() == true)
                    {
                        pa_simple_flush(s, out _);
                        return true;
                    }
                    int n = Math.Min(chunk, pcm.Length - off);
                    if (pa_simple_write(s, (byte*)(p + off), (nuint)(n * 2), out _) < 0) return false;
                }
            }
            pa_simple_drain(s, out _);
            return true;
        }
        finally
        {
            pa_simple_free(s);
        }
    }
}
