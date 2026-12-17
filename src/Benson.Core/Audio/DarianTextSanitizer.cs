using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Audio;

/// <summary>
/// Text sanitization for Darian TTS, 24 kHz mono RIFF/WAVE framing, and procedural earcon synthesis.
/// </summary>
public static class DarianTextSanitizer
{
    private static readonly Regex UrlRegex = new(
        @"https?://\S+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] MarkdownTokens = ["```", "**", "__", "`", "\u2022", "\u00b7"];

    /// <summary>
    /// Cleans markdown, URLs, bullets, and raw error payloads so spoken output stays concise (&lt;= 360 chars).
    /// </summary>
    public static string SanitizeForSpeech(string raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0) return string.Empty;

        if (s.StartsWith("api error:", StringComparison.OrdinalIgnoreCase))
        {
            return "API error. Check your settings.";
        }

        s = PrivacyRedactor.RedactText(s);

        s = UrlRegex.Replace(s, string.Empty);

        foreach (var token in MarkdownTokens)
        {
            s = s.Replace(token, " ", StringComparison.Ordinal);
        }

        s = s.Replace("\r\n", "\n", StringComparison.Ordinal)
             .Replace('\r', '\n')
             .Replace("\n", ". ", StringComparison.Ordinal);

        s = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        if (s.Length > 360)
        {
            var cut = s[..350];
            int lastPeriod = cut.LastIndexOf('.');
            s = lastPeriod >= 0 ? cut[..(lastPeriod + 1)] : cut + ".";
        }

        return s.Trim();
    }

    /// <summary>
    /// Prepends a standard 44-byte RIFF/WAVE header for 24 kHz mono 16-bit signed little-endian PCM.
    /// </summary>
    public static byte[] WrapPcm24kMonoInWav(ReadOnlySpan<byte> pcmBytes)
    {
        const uint sampleRate = 24_000;
        const ushort channels = 1;
        const ushort bitsPerSample = 16;
        const uint byteRate = sampleRate * channels * (bitsPerSample / 8);
        const ushort blockAlign = channels * (bitsPerSample / 8);
        uint dataSize = (uint)pcmBytes.Length;
        uint riffSize = dataSize + 36;

        var wav = new byte[44 + pcmBytes.Length];
        var span = wav.AsSpan();
        Encoding.ASCII.GetBytes("RIFF", span.Slice(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), riffSize);
        Encoding.ASCII.GetBytes("WAVE", span.Slice(8, 4));
        Encoding.ASCII.GetBytes("fmt ", span.Slice(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), bitsPerSample);
        Encoding.ASCII.GetBytes("data", span.Slice(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), dataSize);
        pcmBytes.CopyTo(span.Slice(44));
        return wav;
    }

    /// <summary>
    /// Synthesizes a procedural 24 kHz mono earcon wrapped as a 44-byte RIFF/WAVE buffer.
    /// </summary>
    public static byte[] BuildEarconPcm24k(SoundCue cue)
    {
        (double[] freqs, double noteDuration) = cue switch
        {
            SoundCue.Wake => (new[] { 587.33, 880.0 }, 0.055),
            SoundCue.Done => (new[] { 659.25, 987.77 }, 0.045),
            SoundCue.Confirm => (new[] { 523.25, 659.25, 783.99 }, 0.050),
            SoundCue.Abort => (new[] { 330.0, 220.0 }, 0.065),
            _ => (new[] { 587.33, 880.0 }, 0.055)
        };

        const double sr = 24_000.0;
        const double amplitude = 0.45 * 0.28;
        int samplesPerNote = (int)(sr * noteDuration);
        int totalSamples = samplesPerNote * freqs.Length;
        var pcm = new byte[totalSamples * 2];
        var pcmSpan = pcm.AsSpan();

        for (int idx = 0; idx < freqs.Length; idx++)
        {
            double freq = freqs[idx];
            int offset = idx * samplesPerNote;
            for (int i = 0; i < samplesPerNote; i++)
            {
                double t = i / sr;
                double env = Math.Sin(Math.PI * i / samplesPerNote);
                double v = Math.Sin(2.0 * Math.PI * freq * t) * env * amplitude;
                short sample = (short)Math.Clamp((int)Math.Round(v * 32767.0), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(pcmSpan.Slice((offset + i) * 2, 2), sample);
            }
        }

        return WrapPcm24kMonoInWav(pcmSpan);
    }
}
