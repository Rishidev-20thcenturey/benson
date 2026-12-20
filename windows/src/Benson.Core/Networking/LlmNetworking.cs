using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Benson.Core.Models;
using Benson.Core.Security;

namespace Benson.Core.Networking;

/// <summary>
/// Hardened HTTP networking shared across all Benson LLM and decision clients:
/// - No cookies, no disk cache, TLS 1.2+ minimum, HTTP/2 with HTTP/1.1 fallback
/// - Strictly refuses HTTP 3xx redirects so API keys and screenshots can never be forwarded
/// - Throttled background HEAD pre-warming (once per 25s per host/pool)
/// - Scrubs submitted API keys and detected secrets from HTTP error bodies before logging or UI display
/// </summary>
public static class LlmNetworking
{
    private const long PrewarmMinIntervalMs = 25_000;
    private const int MaxScrubbedErrorLength = 600;

    private static readonly ConcurrentDictionary<string, long> LastPrewarmTicksByHost = new(StringComparer.Ordinal);

    /// <summary>
    /// Shared JSON serializer options: unescaped slashes, case-insensitive properties, and nulls omitted.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Shared hardened streaming client (70s timeout, HTTP/2 with HTTP/1.1 fallback, no redirects).
    /// </summary>
    public static HttpClient SharedStreamClient { get; } = CreateHardenedClient(TimeSpan.FromSeconds(70));

    /// <summary>
    /// Creates a hardened <see cref="HttpClient"/> backed by <see cref="SocketsHttpHandler"/> with
    /// redirects disabled, cookies disabled, TLS 1.2/1.3 only, max 4 connections per server, and decompression enabled.
    /// </summary>
    public static HttpClient CreateHardenedClient(TimeSpan requestTimeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = 4,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            AutomaticDecompression = DecompressionMethods.All,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = requestTimeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    /// <summary>
    /// Fires a throttled (once per 25s per host) background HEAD request (3s timeout) to warm TCP + TLS connections.
    /// </summary>
    public static void Prewarm(Uri uri, HttpClient? client = null)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return;
        var host = uri.Host.ToLowerInvariant();
        if (host.Length == 0)
            return;

        var target = client ?? SharedStreamClient;
        var key = ReferenceEquals(target, SharedStreamClient) ? $"stream:{host}" : host;
        if (!ShouldPrewarm(key))
            return;

        _ = SendPrewarmAsync(uri, target);
    }

    private static bool ShouldPrewarm(string key)
    {
        long now = Environment.TickCount64;
        while (true)
        {
            if (LastPrewarmTicksByHost.TryGetValue(key, out long last))
            {
                if (now - last < PrewarmMinIntervalMs)
                    return false;
                if (LastPrewarmTicksByHost.TryUpdate(key, now, last))
                    return true;
            }
            else if (LastPrewarmTicksByHost.TryAdd(key, now))
            {
                return true;
            }
        }
    }

    private static async Task SendPrewarmAsync(Uri uri, HttpClient client)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var req = new HttpRequestMessage(HttpMethod.Head, uri)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Pre-warming is best-effort and must never surface unhandled exceptions.
        }
    }

    /// <summary>
    /// Strips the supplied raw secret key and any secret patterns recognized by <see cref="PrivacyRedactor"/>,
    /// then caps the returned text at 600 characters.
    /// </summary>
    public static string ScrubErrorBody(string body, string? secretKey)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;

        string cleaned = body;
        if (!string.IsNullOrEmpty(secretKey))
        {
            cleaned = cleaned.Replace(secretKey, "[REDACTED_KEY]", StringComparison.Ordinal);

            string urlEncoded = Uri.EscapeDataString(secretKey);
            if (!string.Equals(urlEncoded, secretKey, StringComparison.Ordinal))
                cleaned = cleaned.Replace(urlEncoded, "[REDACTED_KEY]", StringComparison.Ordinal);

            try
            {
                string jsonEncoded = JsonEncodedText.Encode(secretKey).Value;
                if (!string.Equals(jsonEncoded, secretKey, StringComparison.Ordinal))
                    cleaned = cleaned.Replace(jsonEncoded, "[REDACTED_KEY]", StringComparison.Ordinal);
            }
            catch (ArgumentException)
            {
                // Ignore invalid UTF-16 surrogate sequences in non-standard secret inputs.
            }
        }

        cleaned = PrivacyRedactor.RedactText(cleaned);
        return cleaned.Length > MaxScrubbedErrorLength ? cleaned[..MaxScrubbedErrorLength] : cleaned;
    }

    /// <summary>
    /// Reads an HTTP response body as UTF-8 text up to <paramref name="maxBytes"/> bytes,
    /// throwing <see cref="LLMClientException"/> (<see cref="LLMClientErrorKind.InvalidResponse"/>) if exceeded.
    /// </summary>
    public static async Task<string> ReadLimitedStringAsync(HttpContent content, int maxBytes, CancellationToken ct = default)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        if (content.Headers.ContentLength is long declared && declared > maxBytes)
            throw LLMClientException.InvalidResponse($"Response body exceeded {maxBytes} byte limit.");

        var buffer = new byte[Math.Min(maxBytes, 16_384)];
        using var ms = new MemoryStream(Math.Min(maxBytes, 16_384));
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            if (read > maxBytes - ms.Length)
                throw LLMClientException.InvalidResponse($"Response body exceeded {maxBytes} byte limit.");
            ms.Write(buffer, 0, read);
        }

        return ms.Length == 0 ? string.Empty : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    internal static async Task<string> ReadLimitedErrorBodyAsync(HttpContent content, int maxBytes = 4096, CancellationToken ct = default)
    {
        var buffer = new byte[Math.Min(maxBytes, 4096)];
        using var ms = new MemoryStream(Math.Min(maxBytes, 4096));
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            while (ms.Length < maxBytes)
            {
                int toRead = (int)Math.Min(buffer.Length, maxBytes - ms.Length);
                int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                ms.Write(buffer, 0, read);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Return whatever partial error text was already read.
        }

        return ms.Length == 0 ? string.Empty : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    internal static int ElapsedMs(long startTimestamp) =>
        (int)Math.Max(0, Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    internal static StringContent CreateJsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    /// <summary>
    /// Serializes a <see cref="JsonNode"/> with all object keys sorted deterministically
    /// (<see cref="StringComparer.Ordinal"/>) and relaxed escaping so provider prompt-cache prefixes stay byte-identical.
    /// </summary>
    public static string SerializeSortedJson(JsonNode? node) =>
        Encoding.UTF8.GetString(WriteSortedJsonUtf8(node).WrittenSpan);

    /// <summary>
    /// Request body for <paramref name="node"/> serialized as in <see cref="SerializeSortedJson"/>. The bytes on the
    /// wire and the content headers are the same as a <see cref="StringContent"/> built from that string, but the
    /// writer's UTF-8 output is sent as it is instead of being decoded to a string and encoded again. With
    /// screenshots in the history that saves two copies of a body that can be several megabytes on every request.
    /// </summary>
    public static HttpContent CreateSortedJsonContent(JsonNode? node)
    {
        ReadOnlyMemory<byte> utf8 = WriteSortedJsonUtf8(node).WrittenMemory;

        // The writer only emits valid UTF-8. If it ever did not, the string round trip used before would have
        // replaced the bad bytes with U+FFFD, so take that path to keep the bytes exactly as they were.
        if (!System.Text.Unicode.Utf8.IsValid(utf8.Span))
            return CreateJsonContent(Encoding.UTF8.GetString(utf8.Span));

        var content = new ReadOnlyMemoryContent(utf8);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json", Encoding.UTF8.WebName);
        return content;
    }

    private static ArrayBufferWriter<byte> WriteSortedJsonUtf8(JsonNode? node)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = false
        }))
        {
            WriteSortedNode(writer, node);
        }
        return buffer;
    }

    private static void WriteSortedNode(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
            {
                writer.WriteStartObject();
                var entries = new List<KeyValuePair<string, JsonNode?>>(obj.Count);
                foreach (var kvp in obj)
                    entries.Add(kvp);
                entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
                foreach (var kvp in entries)
                {
                    writer.WritePropertyName(kvp.Key);
                    WriteSortedNode(writer, kvp.Value);
                }
                writer.WriteEndObject();
                break;
            }
            case JsonArray arr:
                writer.WriteStartArray();
                foreach (var item in arr)
                    WriteSortedNode(writer, item);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer, JsonOptions);
                break;
        }
    }
}
