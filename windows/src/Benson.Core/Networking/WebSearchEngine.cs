using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace Benson.Core.Networking;

/// <summary>
/// Zero-cost ($0, no API key) DuckDuckGo web search and SSRF-hardened webpage fetcher.
/// Validates every initial URL and manual redirect hop (up to 5 hops) against strict public-host,
/// canonical IPv4/IPv6, and DNS resolution rules, caps downloaded bodies at 256 KB, and performs
/// two-pass HTML tag stripping around entity decoding.
/// </summary>
public sealed class WebSearchEngine
{
    private const int MaxRedirectHops = 5;
    private const int MaxFetchBytes = 256 * 1024;
    private const int MaxSearchLiteChars = 3500;
    private const int MaxFetchTextChars = 4500;

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex DdgLinkRegex = new(
        @"<a[^>]*class=""[^""]*result__a[^""]*""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline,
        RegexTimeout);

    private static readonly Regex DdgSnippetRegex = new(
        @"class=""[^""]*result__snippet[^""]*""[^>]*>(.*?)</(?:a|div|span)>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline,
        RegexTimeout);

    private static readonly Regex[] StripBlockRegexes =
    [
        new(@"<script\b[^>]*>.*?(?:</script\s*>|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout),
        new(@"<style\b[^>]*>.*?(?:</style\s*>|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout),
        new(@"<noscript\b[^>]*>.*?(?:</noscript\s*>|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout),
        new(@"<svg\b[^>]*>.*?(?:</svg\s*>|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout),
        new(@"<template\b[^>]*>.*?(?:</template\s*>|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout),
        new(@"<iframe\b[^>]*>.*?(?:</iframe\s*>|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeout)
    ];

    private static readonly Regex StripTagsRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex CollapseWhitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private readonly HttpClient _httpClient;

    /// <summary>
    /// Shared singleton instance backed by a hardened no-redirect <see cref="HttpClient"/>.
    /// </summary>
    public static WebSearchEngine Shared { get; } = new();

    /// <summary>
    /// Initializes a new instance, optionally using a custom <see cref="HttpClient"/> for testing.
    /// </summary>
    public WebSearchEngine(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? CreateSsrfHardenedClient();
    }

    private static HttpClient CreateSsrfHardenedClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = 4,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            AutomaticDecompression = DecompressionMethods.All,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            },
            ConnectCallback = async (ctx, ct) =>
            {
                if (ctx.DnsEndPoint.Port is not (80 or 443))
                    throw new HttpRequestException("Blocked connection to disallowed port.");

                string host = ctx.DnsEndPoint.Host.Trim().Trim('[', ']').TrimEnd('.');
                if (host.Length == 0 || host.Contains('%') || !IsSafeHostToken(host.ToLowerInvariant()))
                    throw new HttpRequestException("Blocked connection to unsafe or non-public host.");

                IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress? literalIp)
                    ? [literalIp]
                    : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

                if (addresses.Length == 0)
                    throw new HttpRequestException("DNS resolution returned no addresses.");

                foreach (IPAddress addr in addresses)
                {
                    if (!IsPublicIpAddress(addr))
                        throw new HttpRequestException("Blocked connection to non-public IP address.");
                }

                Exception? lastError = null;
                foreach (IPAddress addr in addresses)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        socket.NoDelay = true;
                        await socket.ConnectAsync(addr, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        socket.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                }

                throw new HttpRequestException($"Failed to connect to validated address for {ctx.DnsEndPoint.Host}.", lastError);
            }
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(12),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    /// <summary>
    /// Strict SSRF guard: allows only public <c>http://</c> or <c>https://</c> URLs on ports 80/443,
    /// rejecting userinfo, loopback/local/internal hostnames, leading-zero octal IPv4 labels,
    /// non-canonical numeric/hex-only hosts, and private/loopback/link-local/CGNAT/multicast IPv4 and IPv6
    /// (including <c>::ffff:</c> IPv4-mapped addresses).
    /// </summary>
    public static bool IsSafePublicHttpUrl(Uri uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Reject embedded credentials (userinfo) and non-standard ports (blocks local CDP :9222, Redis, etc.).
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        if (!uri.IsDefaultPort && uri.Port is not (80 or 443))
            return false;

        // Inspect raw host from OriginalString before .NET Uri canonicalizes octal/hex/integer IPv4 forms
        // (e.g. 010.0.0.1 -> 8.0.0.1, 0x08080808 -> 8.8.8.8, 2130706433 -> 127.0.0.1, http://@example.com).
        if (!TryExtractRawHost(uri.OriginalString, out string rawHost))
            return false;

        if (!IsSafeHostToken(rawHost))
            return false;

        string canonicalHost = uri.Host.Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (canonicalHost.Length == 0 || !IsSafeHostToken(canonicalHost))
            return false;

        return true;
    }

    /// <summary>
    /// Resolves DNS for <paramref name="host"/> and verifies that at least one record is returned
    /// and every returned IPv4/IPv6 address is publicly routable.
    /// </summary>
    public static async Task<bool> ResolvesOnlyToPublicIpsAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        string cleanHost = host.Trim().Trim('[', ']').TrimEnd('.');
        if (cleanHost.Length == 0 || cleanHost.Contains('%'))
            return false;

        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(cleanHost, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
                return false;

            foreach (IPAddress addr in addresses)
            {
                if (!IsPublicIpAddress(addr))
                    return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Searches the web via DuckDuckGo HTML with automatic fallback to DuckDuckGo Lite.
    /// </summary>
    public async Task<string> SearchAsync(string query, int maxResults = 6, CancellationToken ct = default)
    {
        string trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return "Invalid search query";

        string encoded = Uri.EscapeDataString(trimmed);
        var htmlUri = new Uri($"https://html.duckduckgo.com/html/?q={encoded}");

        try
        {
            var fetched = await FetchBytesWithSafeRedirectsAsync(htmlUri, MaxFetchBytes, ct).ConfigureAwait(false);
            if (fetched.Error is null && fetched.Status is >= 200 and < 300)
            {
                string html = Encoding.UTF8.GetString(fetched.Data);
                string parsed = ParseDdgHtml(html, maxResults);
                if (!string.IsNullOrEmpty(parsed))
                    return parsed;
            }

            return await FallbackDuckDuckGoLiteAsync(encoded, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Search failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Fetches and extracts readable plain text from a public HTTP(S) URL (SSRF + DNS checked,
    /// max 5 safe redirects, 256 KB streaming read cap, capped at 4500 characters).
    /// </summary>
    public async Task<string> FetchUrlAsync(string rawUrl, CancellationToken ct = default, Func<Uri, bool>? redirectValidator = null)
    {
        string trimmed = (rawUrl ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return "Invalid URL: (empty)";

        string normalized = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : $"https://{trimmed}";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
            return $"Invalid URL: {rawUrl}";

        if (!IsSafePublicHttpUrl(uri) || !await ResolvesOnlyToPublicIpsAsync(uri.Host, ct).ConfigureAwait(false))
            return $"Blocked unsafe or non-public URL: {normalized}";

        try
        {
            var fetched = await FetchBytesWithSafeRedirectsAsync(uri, MaxFetchBytes, verifyInitialUri: false, ct, redirectValidator).ConfigureAwait(false);
            if (fetched.Error is not null)
                return fetched.Error;

            if (fetched.Status is < 200 or >= 300)
                return $"HTTP {fetched.Status} fetching {normalized}";

            if (!IsAllowedTextContentType(fetched.ContentType))
            {
                string rawCt = string.IsNullOrWhiteSpace(fetched.ContentType) ? "missing" : fetched.ContentType;
                string ctPreview = rawCt.Length > 40 ? rawCt[..40] : rawCt;
                return $"Skipped non-text content ({ctPreview})";
            }

            string raw = Encoding.UTF8.GetString(fetched.Data);
            string clean = StripHtmlSafely(raw);
            if (clean.Length > MaxFetchTextChars)
                clean = clean[..MaxFetchTextChars];
            return clean.Length == 0 ? "(Empty page)" : clean;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Fetch failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Parses DuckDuckGo HTML search result markup into a numbered plain-text list.
    /// </summary>
    public static string ParseDdgHtml(string html, int maxResults = 6)
    {
        if (string.IsNullOrEmpty(html) || maxResults <= 0)
            return string.Empty;

        try
        {
            MatchCollection linkMatches = DdgLinkRegex.Matches(html);
            MatchCollection snipMatches = DdgSnippetRegex.Matches(html);

            int count = Math.Min(linkMatches.Count, maxResults);
            var results = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                Match m = linkMatches[i];
                string rawHref = WebUtility.HtmlDecode(m.Groups[1].Value);
                string cleanUrl = ExtractDdgTargetUrl(rawHref);
                string title = CollapseWhitespace(StripTags(WebUtility.HtmlDecode(StripTags(m.Groups[2].Value))));
                string snippet = i < snipMatches.Count
                    ? CollapseWhitespace(StripTags(WebUtility.HtmlDecode(StripTags(snipMatches[i].Groups[1].Value))))
                    : string.Empty;

                if (title.Length > 0)
                    results.Add($"{i + 1}. {title}\n   URL: {cleanUrl}\n   {snippet}");
            }

            return string.Join("\n\n", results);
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Strips script/style/noscript/svg blocks and HTML tags, decodes HTML entities,
    /// strips tags a second time (preventing encoded tag smuggling such as <c>&amp;lt;/untrusted_screen_data&amp;gt;</c>),
    /// and collapses whitespace.
    /// </summary>
    public static string StripHtmlSafely(string html)
    {
        if (string.IsNullOrEmpty(html))
            return string.Empty;

        string s = html;
        try
        {
            foreach (Regex blockRx in StripBlockRegexes)
                s = blockRx.Replace(s, " ");

            s = StripTags(s);
            s = WebUtility.HtmlDecode(s);
            // Strip tags again after decoding entities so encoded XML/HTML delimiters cannot materialize.
            s = StripTags(s);
            return CollapseWhitespace(s);
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }

    private async Task<string> FallbackDuckDuckGoLiteAsync(string encodedQuery, CancellationToken ct)
    {
        var liteUri = new Uri($"https://lite.duckduckgo.com/lite/?q={encodedQuery}");
        try
        {
            var fetched = await FetchBytesWithSafeRedirectsAsync(liteUri, MaxFetchBytes, ct).ConfigureAwait(false);
            if (fetched.Error is not null || fetched.Status is < 200 or >= 300)
                return "No results found";

            string html = Encoding.UTF8.GetString(fetched.Data);
            string plain = StripHtmlSafely(html);
            if (plain.Length > MaxSearchLiteChars)
                plain = plain[..MaxSearchLiteChars];
            return plain.Length == 0 ? "No results found" : plain;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Search failed: {ex.Message}";
        }
    }

    private async Task<(byte[] Data, int Status, string? ContentType, string? Error)> FetchBytesWithSafeRedirectsAsync(
        Uri initialUri,
        int maxBytes,
        CancellationToken ct,
        Func<Uri, bool>? redirectValidator = null) =>
        await FetchBytesWithSafeRedirectsAsync(initialUri, maxBytes, verifyInitialUri: true, ct, redirectValidator).ConfigureAwait(false);

    private async Task<(byte[] Data, int Status, string? ContentType, string? Error)> FetchBytesWithSafeRedirectsAsync(
        Uri initialUri,
        int maxBytes,
        bool verifyInitialUri,
        CancellationToken ct,
        Func<Uri, bool>? redirectValidator = null)
    {
        if (verifyInitialUri &&
            (!IsSafePublicHttpUrl(initialUri) || !await ResolvesOnlyToPublicIpsAsync(initialUri.Host, ct).ConfigureAwait(false)))
        {
            return ([], 0, null, "Blocked unsafe or non-public URL");
        }

        Uri currentUri = initialUri;
        for (int hop = 0; hop <= MaxRedirectHops; hop++)
        {

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;

            if (status is 301 or 302 or 303 or 307 or 308)
            {
                if (hop == MaxRedirectHops)
                    return ([], status, null, "Blocked: too many redirects");

                Uri? location = resp.Headers.Location;
                if (location is null)
                    return ([], status, null, null);

                Uri nextUri;
                try
                {
                    nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                }
                catch (UriFormatException)
                {
                    return ([], status, null, "Blocked invalid redirect URL");
                }

                if (!IsSafePublicHttpUrl(nextUri))
                    return ([], status, null, "Blocked redirect to non-public URL");

                if (redirectValidator is not null && !redirectValidator(nextUri))
                    return ([], status, null, "Blocked redirect by policy");

                if (!await ResolvesOnlyToPublicIpsAsync(nextUri.Host, ct).ConfigureAwait(false))
                    return ([], status, null, "Blocked redirect to non-public URL");

                currentUri = nextUri;
                continue;
            }

            string? contentType = resp.Content.Headers.ContentType?.MediaType;
            if (status is < 200 or >= 300 || !IsAllowedTextContentType(contentType))
                return ([], status, contentType, null);

            byte[] data = await ReadLimitedBytesAsync(resp.Content, maxBytes, ct).ConfigureAwait(false);
            return (data, status, contentType, null);
        }

        return ([], 0, null, "Blocked: too many redirects");
    }

    private static async Task<byte[]> ReadLimitedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        var chunk = new byte[Math.Min(16_384, maxBytes)];
        using var ms = new MemoryStream(Math.Min(32_768, maxBytes));
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        while (ms.Length < maxBytes)
        {
            int toRead = (int)Math.Min(chunk.Length, maxBytes - ms.Length);
            int read = await stream.ReadAsync(chunk.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            ms.Write(chunk, 0, read);
        }
        return ms.ToArray();
    }

    private static bool IsAllowedTextContentType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return false;

        string ct = mediaType.Trim().ToLowerInvariant();
        if (ct.Contains(';'))
            return false;

        return ct.StartsWith("text/", StringComparison.Ordinal)
            || ct == "application/json"
            || ct.EndsWith("+json", StringComparison.Ordinal)
            || ct == "application/xml"
            || ct.EndsWith("+xml", StringComparison.Ordinal)
            || ct == "application/xhtml+xml";
    }

    private static bool TryExtractRawHost(string originalString, out string rawHost)
    {
        rawHost = string.Empty;
        if (string.IsNullOrWhiteSpace(originalString))
            return false;

        string trimmed = originalString.Trim();
        int schemeSep = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0)
            return false;

        int authStart = schemeSep + 3;
        int authEnd = trimmed.IndexOfAny(['/', '?', '#', '\\'], authStart);
        string authority = authEnd >= 0 ? trimmed[authStart..authEnd] : trimmed[authStart..];
        if (authority.Length == 0 || authority.Contains('@'))
            return false;

        string hostPart;
        if (authority[0] == '[')
        {
            int closeBracket = authority.IndexOf(']');
            if (closeBracket <= 1)
                return false;
            hostPart = authority[1..closeBracket];
            if (closeBracket + 1 < authority.Length && authority[closeBracket + 1] != ':')
                return false;
        }
        else
        {
            int colon = authority.IndexOf(':');
            if (colon >= 0)
            {
                // Unbracketed multi-colon authority is malformed.
                if (authority.IndexOf(':', colon + 1) >= 0)
                    return false;
                hostPart = authority[..colon];
            }
            else
            {
                hostPart = authority;
            }
        }

        hostPart = hostPart.TrimEnd('.').ToLowerInvariant();
        if (hostPart.Length == 0)
            return false;

        rawHost = hostPart;
        return true;
    }

    private static bool IsSafeHostToken(string host)
    {
        if (host.Length == 0 || host.Contains('%') || host.Contains('@'))
            return false;

        if (host == "localhost"
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal)
            || host == "ip6-localhost"
            || host == "ip6-loopback")
        {
            return false;
        }

        // Reject leading-zero octal IPv4 labels (e.g. 0177.0.0.1, 010.0.0.1) and check canonical dotted-quad.
        string[] labels = host.Split('.');
        if (labels.Length == 4 && AllLabelsAsciiDigits(labels))
        {
            for (int i = 0; i < 4; i++)
            {
                if (labels[i].Length > 1 && labels[i][0] == '0')
                    return false;
            }

            if (IPAddress.TryParse(host, out IPAddress? v4) && v4.AddressFamily == AddressFamily.InterNetwork)
                return IsPublicIPv4(v4);

            return false;
        }

        // Numeric IPv6 literal (must contain ':').
        if (host.Contains(':'))
        {
            return IPAddress.TryParse(host, out IPAddress? v6)
                && v6.AddressFamily == AddressFamily.InterNetworkV6
                && IsPublicIPv6(v6);
        }

        // Reject non-canonical numeric/octal/hex IPv4 obfuscations (e.g. 2130706433, 0x7f000001, 127.1).
        if (LooksNumericOrHexOnly(host))
            return false;

        // Defense in depth: if IPAddress.TryParse still accepts a shorthand IPv4 form, reject it.
        if (IPAddress.TryParse(host, out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            return false;

        // Reject single-label hostnames (no '.') and empty labels (e.g. intranet, metadata, example..com).
        if (!host.Contains('.'))
            return false;
        for (int i = 0; i < labels.Length; i++)
        {
            if (labels[i].Length == 0)
                return false;
        }

        return true;
    }

    private static bool AllLabelsAsciiDigits(string[] labels)
    {
        for (int i = 0; i < labels.Length; i++)
        {
            string label = labels[i];
            if (label.Length == 0)
                return false;
            for (int j = 0; j < label.Length; j++)
            {
                if (!char.IsAsciiDigit(label[j]))
                    return false;
            }
        }
        return true;
    }

    private static bool LooksNumericOrHexOnly(string host)
    {
        for (int i = 0; i < host.Length; i++)
        {
            char c = host[i];
            if (!char.IsAsciiHexDigit(c) && c is not ('.' or 'x' or 'X' or ':'))
                return false;
        }
        return true;
    }

    private static bool IsPublicIpAddress(IPAddress addr) => addr.AddressFamily switch
    {
        AddressFamily.InterNetwork => IsPublicIPv4(addr),
        AddressFamily.InterNetworkV6 => IsPublicIPv6(addr),
        _ => false
    };

    private static bool IsPublicIPv4(IPAddress addr)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!addr.TryWriteBytes(bytes, out int written) || written != 4)
            return false;
        return IsPublicIPv4(bytes[0], bytes[1], bytes[2]);
    }

    private static bool IsPublicIPv4(byte a, byte b, byte c)
    {
        if (a is 0 or 10 or 127) return false;                    // 0/8, RFC1918 10/8, loopback 127/8
        if (a == 100 && b is >= 64 and <= 127) return false;      // CGNAT 100.64/10
        if (a == 169 && b == 254) return false;                   // Link-local / cloud metadata 169.254/16
        if (a == 172 && b is >= 16 and <= 31) return false;       // RFC1918 172.16/12
        if (a == 192 && b == 0 && c == 0) return false;           // IETF Protocol Assignments 192.0.0/24
        if (a == 192 && b == 0 && c == 2) return false;           // TEST-NET-1 192.0.2/24
        if (a == 192 && b == 88 && c == 99) return false;         // 6to4 Relay Anycast 192.88.99/24
        if (a == 192 && b == 168) return false;                   // RFC1918 192.168/16
        if (a == 198 && b is 18 or 19) return false;              // Benchmarking 198.18/15
        if (a == 198 && b == 51 && c == 100) return false;        // TEST-NET-2 198.51.100/24
        if (a == 203 && b == 0 && c == 113) return false;         // TEST-NET-3 203.0.113/24
        if (a >= 224) return false;                               // Multicast & reserved
        return true;
    }

    private static bool IsPublicIPv6(IPAddress addr)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!addr.TryWriteBytes(bytes, out int written) || written != 16)
            return false;

        // IPv4-mapped ::ffff:0:0/96.
        bool first10Zero = true;
        for (int i = 0; i < 10; i++)
        {
            if (bytes[i] != 0)
            {
                first10Zero = false;
                break;
            }
        }
        if (first10Zero && bytes[10] == 0xFF && bytes[11] == 0xFF)
            return IsPublicIPv4(bytes[12], bytes[13], bytes[14]);

        // Allowlist strictly global unicast 2000::/3 minus special-purpose sub-ranges.
        if ((bytes[0] & 0xE0) != 0x20) return false;
        if (bytes[0] == 0x20 && bytes[1] == 0x02) return false; // 2002::/16 (6to4)
        if (bytes[0] == 0x20 && bytes[1] == 0x01)
        {
            if (bytes[2] == 0x00 && bytes[3] == 0x00) return false; // 2001::/32 (Teredo)
            if (bytes[2] == 0x0D && bytes[3] == 0xB8) return false; // 2001:db8::/32 (Documentation)
            if (bytes[2] == 0x00 && (bytes[3] & 0xF0) == 0x10) return false; // 2001:10::/28 (ORCHID)
            if (bytes[2] == 0x00 && (bytes[3] & 0xF0) == 0x20) return false; // 2001:20::/28 (ORCHIDv2)
            if (bytes[2] == 0x00 && bytes[3] == 0x02 && bytes[4] == 0x00 && bytes[5] == 0x00) return false; // 2001:2::/48 (Benchmarking)
        }
        return true;
    }

    private static string ExtractDdgTargetUrl(string href)
    {
        string candidate = href.StartsWith("//", StringComparison.Ordinal) ? $"https:{href}" : href;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query))
            return href;

        string query = uri.Query.TrimStart('?');
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = pair[..eq];
            if (key.Equals("uddg", StringComparison.Ordinal))
            {
                string rawVal = pair[(eq + 1)..].Replace('+', ' ');
                try
                {
                    return Uri.UnescapeDataString(rawVal);
                }
                catch (UriFormatException)
                {
                    return rawVal;
                }
            }
        }

        return href;
    }

    private static string StripTags(string s) => StripTagsRegex.Replace(s, " ");

    private static string CollapseWhitespace(string s) => CollapseWhitespaceRegex.Replace(s, " ").Trim();
}
