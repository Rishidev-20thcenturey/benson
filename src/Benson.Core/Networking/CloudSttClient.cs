using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Networking;

/// <summary>
/// Hardened hybrid cloud speech-to-text client (OpenAI <c>gpt-4o-mini-transcribe</c> and
/// Groq <c>whisper-large-v3-turbo</c>) with 99.5th-percentile AGC + soft clipping,
/// privacy-safe context prompts, RIFF/WAVE packaging, hallucination filtering, and wake-word cleanup.
/// </summary>
public sealed class CloudSttClient
{
    private const int MinPcmSamples = 3_200; // 200 ms at 16 kHz
    private const int MaxResponseBytes = 512 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(4500);

    private static readonly HashSet<string> SilenceHallucinations = new(StringComparer.Ordinal)
    {
        "", "you", "thank you", "thanks for watching", "bye", "mbc"
    };

    private static readonly string[] LeadingFillers = ["hey", "okay", "ok", "yo", "hi", "hello", "uh", "um"];

    private static readonly string[] ElenaNearMisses = ["elena", "elenor", "eleanor", "elinor", "elener", "elenore"];
    private static readonly string[] BensonNearMisses = ["benson's", "bensons", "bentson", "bentsen", "benson", "bensen", "bensin"];
    private static readonly string[] JarvisNearMisses = ["jarvis's", "jarvis", "jarvas", "jarvus"];

    private static readonly string[] CoreVocabularyTerms =
    [
        "Benson", "Skydive", "WhatsApp", "YouTube", "GitHub", "OpenAI", "Anthropic",
        "Claude", "ChatGPT", "Parakeet", "Earlybird", "Figma", "Notion", "Linear",
        "Spotify", "Slack", "Discord", "Telegram", "Vercel", "Ollama", "Obsidian",
        "Cursor", "Firefox", "Chrome", "Edge", "Teams", "Outlook", "PowerShell",
        "Notepad", "LinkedIn", "Wikipedia"
    ];

    private static readonly HashSet<string> MemoryStopwords = new(StringComparer.Ordinal)
    {
        "prefer", "always", "never", "remember", "using", "usually", "default", "please",
        "about", "after", "before", "their", "there", "these", "those", "where", "which",
        "while", "would", "could", "should", "monday", "tuesday", "wednesday", "thursday",
        "friday", "saturday", "sunday", "january", "february", "march", "april", "june",
        "july", "august", "september", "october", "november", "december", "today", "tomorrow",
        "redacted", "secret", "card", "email", "phone", "browser", "desktop", "laptop", "window",
        "windows", "screen", "light", "dark", "mode", "mac", "macos", "apple", "user", "name", "work", "home"
    };

    private readonly HttpClient _httpClient;

    /// <summary>
    /// Shared singleton client backed by a hardened <see cref="HttpClient"/>.
    /// </summary>
    public static CloudSttClient Shared { get; } = new();

    /// <summary>
    /// Initializes a new instance, optionally using a custom <see cref="HttpClient"/> for testing.
    /// </summary>
    public CloudSttClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(6));
    }

    /// <summary>
    /// Pre-warms the TCP/TLS connection for the selected cloud STT provider mode (no-op for local modes).
    /// </summary>
    public void Prewarm(STTProviderMode mode)
    {
        if (mode.CloudEndpointUri() is { } uri)
            LlmNetworking.Prewarm(uri, _httpClient);
    }

    /// <summary>
    /// Transcribes a 16 kHz mono 16-bit PCM clip using the configured cloud STT provider.
    /// Returns <see langword="null"/> on error or timeout so callers fall back seamlessly to local STT.
    /// </summary>
    public Task<(string Text, int LatencyMs)?> TranscribeAsync(
        short[] pcm16k,
        STTProviderMode mode,
        string apiKey,
        string wakeWord,
        CancellationToken ct) =>
        TranscribeAsync(pcm16k, mode, apiKey, wakeWord, contextPrompt: null, ct);

    /// <summary>
    /// Transcribes a 16 kHz mono 16-bit PCM clip using the configured cloud STT provider with an optional
    /// compact, privacy-safe conditioning prompt.
    /// Returns <see langword="null"/> on error or timeout so callers fall back seamlessly to local STT.
    /// </summary>
    public async Task<(string Text, int LatencyMs)?> TranscribeAsync(
        short[] pcm16k,
        STTProviderMode mode,
        string apiKey,
        string wakeWord = "benson",
        string? contextPrompt = null,
        CancellationToken ct = default)
    {
        var endpointUri = mode.CloudEndpointUri();
        string? model = mode.CloudModelId();
        if (endpointUri is null ||
            string.IsNullOrEmpty(model) ||
            string.IsNullOrEmpty(apiKey) ||
            pcm16k is null ||
            pcm16k.Length < MinPcmSamples)
        {
            return null;
        }

        long start = Stopwatch.GetTimestamp();
        short[] normalizedPcm = NormalizePcm16kForStt(pcm16k);
        byte[] wavData = WrapPcm16kMonoInWav(normalizedPcm);
        string boundary = $"BensonBoundary-{Guid.NewGuid():N}";
        string trimmedPrompt = (contextPrompt ?? string.Empty).Trim();
        string promptHint = trimmedPrompt.Length > 0
            ? (trimmedPrompt.Length <= 480 ? trimmedPrompt : trimmedPrompt[..480])
            : $"Voice command for {wakeWord} Windows assistant.";
        byte[] body = BuildMultipartBody(wavData, model, "en", promptHint, boundary);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ByteArrayContent(body)
        };
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status is < 200 or >= 300)
                return null;

            string json = await LlmNetworking.ReadLimitedStringAsync(resp.Content, MaxResponseBytes, timeoutCts.Token).ConfigureAwait(false);
            string? text = ParseTranscriptionResponse(json);
            if (string.IsNullOrEmpty(text))
                return null;

            return (text, LlmNetworking.ElapsedMs(start));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts a compact, deduplicated list of distinctive terms (wake word and aliases, non-blocked
    /// frontmost app, up to 10 capitalized proper nouns from redacted personal memory, and core apps)
    /// for cloud STT conditioning prompts. Skips short all-caps acronyms (&lt;= 4 letters) and stopwords.
    /// </summary>
    public static IReadOnlyList<string> ExtractVocabularyStrings(
        string wakeWord,
        string? memorySnippet,
        string? frontmostApp,
        int maxTerms = 36)
    {
        int cap = Math.Clamp(maxTerms, 1, 48);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>(cap);

        static bool IsSafeTerm(string trimmed, bool allowShortWake)
        {
            if (trimmed.Length == 0 || trimmed.Length > 32)
                return false;
            int letterCount = 0;
            bool allUpper = true;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (!char.IsLetter(c)) continue;
                letterCount++;
                if (!char.IsUpper(c)) allUpper = false;
            }
            if (letterCount < (allowShortWake ? 3 : 4))
                return false;
            if (allUpper && letterCount <= 4)
                return false;
            return true;
        }

        bool AppendIfNew(string raw, bool allowShortWake = false)
        {
            if (output.Count >= cap || string.IsNullOrWhiteSpace(raw))
                return false;
            string trimmed = WakeWordMatcher.TrimWhitespaceAndPunctuation(raw);
            if (!IsSafeTerm(trimmed, allowShortWake))
                return false;
            string key = trimmed.ToLowerInvariant();
            if (MemoryStopwords.Contains(key) || !seen.Add(key))
                return false;
            output.Add(trimmed);
            return true;
        }

        string cleanWake = (wakeWord ?? string.Empty).Trim();
        if (cleanWake.Length > 0)
        {
            string titled = char.ToUpperInvariant(cleanWake[0]) + cleanWake[1..];
            AppendIfNew(titled, allowShortWake: true);

            int addedAliases = 0;
            foreach (string variant in WakeWordMatcher.WakeWordVariantsFor(cleanWake))
            {
                if (addedAliases >= 4 || output.Count >= cap) break;
                if (variant.Equals(cleanWake, StringComparison.OrdinalIgnoreCase)) continue;
                if (variant.Contains('\'') || variant.Contains('\u2019') || variant.Length < 4) continue;
                if (AppendIfNew(variant))
                    addedAliases++;
            }
        }

        string app = (frontmostApp ?? string.Empty).Trim();
        if (app.Length > 0)
        {
            AppendIfNew(app);
        }

        if (!string.IsNullOrWhiteSpace(memorySnippet))
        {
            string redacted = PrivacyRedactor.RedactText(memorySnippet);
            int addedFromMemory = 0;
            int i = 0;
            while (i < redacted.Length && addedFromMemory < 10 && output.Count < cap)
            {
                while (i < redacted.Length && !char.IsLetter(redacted[i]) && redacted[i] != '\'' && redacted[i] != '-')
                    i++;
                int start = i;
                while (i < redacted.Length && (char.IsLetter(redacted[i]) || redacted[i] == '\'' || redacted[i] == '-'))
                    i++;
                if (i <= start) continue;
                if (!char.IsUpper(redacted[start])) continue;
                string tok = redacted.Substring(start, i - start);
                if (AppendIfNew(tok))
                    addedFromMemory++;
            }
        }

        foreach (string term in CoreVocabularyTerms)
        {
            if (output.Count >= cap) break;
            AppendIfNew(term);
        }

        return output;
    }

    /// <summary>
    /// Builds a compact (&lt;= 460 chars), privacy-safe conditioning prompt for cloud STT
    /// (<c>gpt-4o-mini-transcribe</c> / Groq Whisper) using the wake word, non-blocked active app,
    /// and redacted proper nouns from personal memory.
    /// </summary>
    public static string BuildContextPrompt(
        string wakeWord,
        string? memorySnippet,
        string? frontmostApp,
        IReadOnlyList<string>? extraTerms = null)
    {
        string cleanWake = (wakeWord ?? string.Empty).Trim();
        var parts = new List<string>(3)
        {
            $"Voice command for {(cleanWake.Length == 0 ? "Benson" : cleanWake)}, a Windows assistant."
        };
        string app = (frontmostApp ?? string.Empty).Trim();
        if (app.Length > 0)
        {
            parts.Add($"Active app: {app}.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var terms = new List<string>(28);
        void AddCandidate(string? raw)
        {
            if (terms.Count >= 28 || string.IsNullOrWhiteSpace(raw)) return;
            string t = raw.Trim();
            if (t.Length < 3) return;
            if (seen.Add(t.ToLowerInvariant()))
                terms.Add(t);
        }

        foreach (string term in ExtractVocabularyStrings(cleanWake, memorySnippet, app.Length > 0 ? app : null, maxTerms: 28))
            AddCandidate(term);
        if (extraTerms is not null)
        {
            foreach (string extra in extraTerms)
                AddCandidate(extra);
        }

        if (terms.Count > 0)
            parts.Add($"Terms: {string.Join(", ", terms)}.");

        string joined = string.Join(' ', parts);
        return joined.Length <= 460 ? joined : joined[..460];
    }

    /// <summary>
    /// Percentile-based automatic gain normalization with soft clipping for quiet/relaxed 16-bit PCM voice clips
    /// (targets ~-18 dBFS active RMS, max +21.6 dB boost, ignores single-sample clicks/pops, never amplifies silence).
    /// </summary>
    public static short[] NormalizePcm16kForStt(short[] pcm16k) =>
        SttAudioHelpers.NormalizePcm16k(pcm16k);

    /// <summary>
    /// Converts 16-bit signed PCM samples to normalized <see langword="float"/> samples in <c>[-1.0, 1.0)</c>.
    /// </summary>
    public static float[] Pcm16ToNormalizedFloat(short[] pcm16k)
    {
        if (pcm16k is null || pcm16k.Length == 0)
            return [];

        const float scale = 1.0f / 32768.0f;
        var output = new float[pcm16k.Length];
        for (int i = 0; i < pcm16k.Length; i++)
            output[i] = pcm16k[i] * scale;
        return output;
    }

    /// <summary>
    /// Wraps mono 16-bit PCM samples into a little-endian RIFF/WAVE container.
    /// </summary>
    public static byte[] WrapPcm16kMonoInWav(ReadOnlySpan<short> pcm16k, int sampleRate = 16000)
    {
        const ushort channels = 1;
        const ushort bitsPerSample = 16;
        uint sr = (uint)Math.Max(1, sampleRate);
        ushort blockAlign = channels * (bitsPerSample / 8);
        uint byteRate = sr * blockAlign;

        long pcmByteCount = (long)pcm16k.Length * sizeof(short);
        int clampedBytes = (int)Math.Min(pcmByteCount, int.MaxValue - 44);
        uint dataSize = (uint)clampedBytes;
        uint riffSize = dataSize + 36;

        var wav = new byte[44 + clampedBytes];
        Span<byte> header = wav.AsSpan(0, 44);
        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], riffSize);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], sr);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], bitsPerSample);
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], dataSize);

        if (clampedBytes > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(pcm16k)[..clampedBytes].CopyTo(wav.AsSpan(44));
            }
            else
            {
                int sampleCount = clampedBytes / sizeof(short);
                Span<byte> dest = wav.AsSpan(44);
                for (int i = 0; i < sampleCount; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(dest.Slice(i * 2, 2), pcm16k[i]);
            }
        }

        return wav;
    }

    /// <summary>
    /// Builds an RFC 7578 <c>multipart/form-data</c> request body for the OpenAI transcriptions API.
    /// </summary>
    public static byte[] BuildMultipartBody(
        byte[] wavData,
        string model,
        string language,
        string prompt,
        string boundary)
    {
        using var ms = new MemoryStream(wavData.Length + 512);
        const string crlf = "\r\n";

        void AppendUtf8(string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            ms.Write(bytes, 0, bytes.Length);
        }

        void AppendField(string name, string value)
        {
            AppendUtf8($"--{boundary}{crlf}");
            AppendUtf8($"Content-Disposition: form-data; name=\"{name}\"{crlf}{crlf}");
            AppendUtf8($"{value}{crlf}");
        }

        AppendField("model", model);
        AppendField("language", language);
        AppendField("response_format", "json");
        AppendField("temperature", "0");
        if (!string.IsNullOrEmpty(prompt))
            AppendField("prompt", prompt);

        AppendUtf8($"--{boundary}{crlf}");
        AppendUtf8($"Content-Disposition: form-data; name=\"file\"; filename=\"command.wav\"{crlf}");
        AppendUtf8($"Content-Type: audio/wav{crlf}{crlf}");
        ms.Write(wavData, 0, wavData.Length);
        AppendUtf8($"{crlf}--{boundary}--{crlf}");
        return ms.ToArray();
    }

    /// <summary>
    /// Parses a transcription JSON response, filtering out common Whisper silence hallucinations.
    /// </summary>
    public static string? ParseTranscriptionResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("text", out var textEl) ||
                textEl.ValueKind != JsonValueKind.String ||
                textEl.GetString() is not { } raw)
            {
                return null;
            }

            string trimmed = raw.Trim();
            string normalized = TrimPunctuationAndWhitespace(trimmed).ToLowerInvariant();
            return SilenceHallucinations.Contains(normalized) ? null : trimmed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns common fast-speech phonetic near-misses for the configured wake word.
    /// </summary>
    public static IReadOnlyList<string> PhoneticWakeNearMisses(string wakeWord)
    {
        string low = (wakeWord ?? string.Empty).Trim().ToLowerInvariant();
        if (low.Length == 0)
            return [];
        if (Array.IndexOf(ElenaNearMisses, low) >= 0)
            return ElenaNearMisses;
        if (Array.IndexOf(BensonNearMisses, low) >= 0)
            return BensonNearMisses;
        if (Array.IndexOf(JarvisNearMisses, low) >= 0)
            return JarvisNearMisses;
        return [low, $"{low}'s"];
    }

    /// <summary>
    /// Strips the configured wake word (with optional leading greeting filler or phonetic near-miss)
    /// and surrounding punctuation/whitespace from a cloud transcript.
    /// </summary>
    public static string CleanCloudTranscript(string raw, string wakeWord)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string output = raw.Trim();
        string wake = (wakeWord ?? string.Empty).Trim();
        if (wake.Length > 0)
        {
            if (TryStripWakeWord(output, wake, out string afterExact))
            {
                output = afterExact;
            }
            else
            {
                foreach (string variant in PhoneticWakeNearMisses(wake))
                {
                    if (variant.Equals(wake, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (TryStripLeadingWakeVariant(output, variant, out string afterVariant))
                    {
                        output = afterVariant;
                        break;
                    }
                }
            }
        }

        return TrimOuterWhitespaceAndCommas(output);
    }

    private static bool TryStripWakeWord(string text, string wake, out string remainder)
    {
        // Prefer stripping possessive forms before the bare wake word so "Benson's open..." doesn't leave "s open...".
        if (TryStripLeadingWakeVariant(text, wake + "'s", out remainder) ||
            TryStripLeadingWakeVariant(text, wake + "\u2019s", out remainder) ||
            TryStripLeadingWakeVariant(text, wake, out remainder))
        {
            return true;
        }

        // Otherwise strip a direct-address occurrence embedded after brief chatter ("... hey Benson, open Chrome").
        int searchFrom = 0;
        while ((searchFrom = text.IndexOf(wake, searchFrom, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = searchFrom + wake.Length;
            bool leftOk = searchFrom == 0 || !char.IsLetterOrDigit(text[searchFrom - 1]);
            bool rightOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
            {
                string after = TrimLeadingPunctuationAndWhitespace(text[end..]);
                remainder = after;
                return true;
            }
            searchFrom = end;
        }

        remainder = text;
        return false;
    }

    private static bool TryStripLeadingWakeVariant(string text, string variant, out string remainder)
    {
        int offset = SkipLeadingPunctuationAndWhitespace(text, 0);
        if (MatchesLeadingWord(text, offset, variant, out int afterVariant))
        {
            remainder = TrimLeadingPunctuationAndWhitespace(text[afterVariant..]);
            return true;
        }

        foreach (string filler in LeadingFillers)
        {
            if (MatchesLeadingWord(text, offset, filler, out int afterFiller))
            {
                int next = SkipLeadingPunctuationAndWhitespace(text, afterFiller);
                if (MatchesLeadingWord(text, next, variant, out int afterFillerWake))
                {
                    remainder = TrimLeadingPunctuationAndWhitespace(text[afterFillerWake..]);
                    return true;
                }
            }
        }

        remainder = text;
        return false;
    }

    private static bool MatchesLeadingWord(string text, int offset, string word, out int end)
    {
        if (offset + word.Length <= text.Length &&
            text.AsSpan(offset, word.Length).Equals(word.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            int candidateEnd = offset + word.Length;
            if (candidateEnd == text.Length || !char.IsLetter(text[candidateEnd]))
            {
                end = candidateEnd;
                return true;
            }
        }

        end = offset;
        return false;
    }

    private static int SkipLeadingPunctuationAndWhitespace(string s, int index)
    {
        while (index < s.Length && (char.IsWhiteSpace(s[index]) || char.IsPunctuation(s[index])))
            index++;
        return index;
    }

    private static string TrimLeadingPunctuationAndWhitespace(string s)
    {
        int start = SkipLeadingPunctuationAndWhitespace(s, 0);
        return start >= s.Length ? string.Empty : s[start..];
    }

    private static string TrimPunctuationAndWhitespace(string s)
    {
        int start = 0;
        int end = s.Length - 1;
        while (start <= end && (char.IsWhiteSpace(s[start]) || char.IsPunctuation(s[start])))
            start++;
        while (end >= start && (char.IsWhiteSpace(s[end]) || char.IsPunctuation(s[end])))
            end--;
        return start > end ? string.Empty : s.Substring(start, end - start + 1);
    }

    private static string TrimOuterWhitespaceAndCommas(string s)
    {
        int start = 0;
        int end = s.Length - 1;
        while (start <= end && (char.IsWhiteSpace(s[start]) || s[start] == ','))
            start++;
        while (end >= start && (char.IsWhiteSpace(s[end]) || s[end] == ','))
            end--;
        return start > end ? string.Empty : s.Substring(start, end - start + 1);
    }
}
