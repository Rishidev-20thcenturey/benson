using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Benson.Core.Networking;

/// <summary>
/// Generated image payload ready for floating on-screen display, clipboard copy, or saving to Desktop.
/// </summary>
public sealed record GeneratedImageArtifact(
    Guid Id,
    byte[] ImageData,
    string MimeType,
    string Prompt,
    string ModelId,
    string? Caption = null,
    double? EstimatedCostUsd = null,
    int LatencyMs = 0)
{
    public string FileExtension => MimeType.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => "png"
    };
}

/// <summary>
/// Hardened OpenRouter image-generation client (<c>POST https://openrouter.ai/api/v1/chat/completions</c> with <c>modalities</c>).
/// Reuses the user's OpenRouter API key, strips credentials before any CDN fetch, validates magic bytes, and caps size at 20 MB.
/// </summary>
public sealed class OpenRouterImageClient
{
    public const int MaxDecodedImageBytes = 20 * 1024 * 1024;

    public static readonly HashSet<string> AllowedAspectRatios = new(StringComparer.Ordinal)
    {
        "1:1", "16:9", "9:16", "4:3", "3:4", "3:2", "2:3", "4:5", "5:4", "21:9"
    };

    private static readonly Uri CompletionsUri = new($"{OpenRouterCatalog.BaseUrl}/chat/completions");

    public static OpenRouterImageClient Shared { get; } = new();

    private readonly HttpClient _httpClient;

    public OpenRouterImageClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(90));
    }

    public sealed record ParsedImageSource(
        string? DataUrl,
        Uri? RemoteUrl,
        string? RawBase64,
        string? Caption,
        double? CostUsd);

    public static string? SanitizedAspectRatio(string? raw)
    {
        var trimmed = raw?.Trim();
        return !string.IsNullOrEmpty(trimmed) && AllowedAspectRatios.Contains(trimmed) ? trimmed : null;
    }

    public static string BuildRequestJson(
        string prompt,
        string modelId,
        string? aspectRatio = null,
        bool imageOnlyModality = false)
    {
        var root = new JsonObject
        {
            ["model"] = modelId.Trim(),
            ["modalities"] = imageOnlyModality
                ? new JsonArray("image")
                : new JsonArray("image", "text"),
            ["messages"] = new JsonArray(
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt.Trim()
                })
        };
        if (SanitizedAspectRatio(aspectRatio) is { } ratio)
        {
            root["image_config"] = new JsonObject { ["aspect_ratio"] = ratio };
        }
        return root.ToJsonString();
    }

    public static HttpRequestMessage BuildHttpRequest(string bodyJson, string apiKey)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, CompletionsUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.TryAddWithoutValidation("X-Title", OpenRouterCatalog.AppTitle);
        req.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterCatalog.AppReferer);
        return req;
    }

    public static bool ShouldRetryWithAlternateModality(int statusCode, string errorBody)
    {
        if (statusCode is not (400 or 404 or 422))
            return false;
        var low = (errorBody ?? string.Empty).ToLowerInvariant();
        return low.Contains("modalit", StringComparison.Ordinal)
            || low.Contains("text output", StringComparison.Ordinal)
            || low.Contains("image-only", StringComparison.Ordinal)
            || low.Contains("no endpoints found", StringComparison.Ordinal);
    }

    public static ParsedImageSource ParseImageSource(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("OpenRouter returned unreadable image response JSON.");

        double? costUsd = null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out var cv))
                costUsd = cv;
            else if (usage.TryGetProperty("total_cost", out var tc) && tc.ValueKind == JsonValueKind.Number && tc.TryGetDouble(out var tcv))
                costUsd = tcv;
        }

        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                string? caption = ExtractCaption(message);

                if (message.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in images.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } str)
                            return BuildParsedSource(str, caption, costUsd);
                        if (item.ValueKind == JsonValueKind.Object && ExtractUrlString(item) is { Length: > 0 } urlStr)
                            return BuildParsedSource(urlStr, caption, costUsd);
                    }
                }

                if (message.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in content.EnumerateArray())
                        {
                            if (part.ValueKind == JsonValueKind.Object && ExtractUrlString(part) is { Length: > 0 } urlStr)
                                return BuildParsedSource(urlStr, caption, costUsd);
                        }
                    }
                    else if (content.ValueKind == JsonValueKind.String && content.GetString() is { } text)
                    {
                        int idx = text.IndexOf("data:image/", StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            int end = idx;
                            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ')' and not '"' and not '\'')
                                end++;
                            return BuildParsedSource(text[idx..end], null, costUsd);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(caption))
                {
                    var preview = caption.Length > 160 ? caption[..160] : caption;
                    throw new InvalidOperationException($"Model replied without an image: {preview}");
                }
            }
        }

        if (root.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array && dataArr.GetArrayLength() > 0)
        {
            var first = dataArr[0];
            if (first.ValueKind == JsonValueKind.Object)
            {
                if (first.TryGetProperty("b64_json", out var b64El) && b64El.ValueKind == JsonValueKind.String && b64El.GetString() is { Length: > 0 } b64)
                    return new ParsedImageSource(null, null, b64, null, costUsd);
                if (first.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String && urlEl.GetString() is { Length: > 0 } u)
                    return BuildParsedSource(u, null, costUsd);
            }
        }

        throw new InvalidOperationException("OpenRouter response did not include a generated image.");
    }

    public static (byte[] Data, string MimeType) DecodeDataUrl(string dataUrl)
    {
        int comma = dataUrl.IndexOf(',');
        if (comma < 0)
            throw new InvalidOperationException("Malformed image data URL.");
        var header = dataUrl[..comma].ToLowerInvariant();
        if (!header.StartsWith("data:image/", StringComparison.Ordinal) || !header.Contains(";base64", StringComparison.Ordinal))
            throw new InvalidOperationException("Unsupported image data URL format.");
        return DecodeBase64Image(dataUrl[(comma + 1)..]);
    }

    public static (byte[] Data, string MimeType) DecodeBase64Image(string rawBase64)
    {
        var cleaned = rawBase64.Trim();
        int estimated = (cleaned.Length * 3) / 4;
        if (estimated > MaxDecodedImageBytes + 4096)
            throw new InvalidOperationException("Generated image exceeded the 20 MB safety limit.");

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(cleaned);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Could not decode generated image bytes.");
        }

        if (bytes.Length == 0)
            throw new InvalidOperationException("Generated image payload was empty.");
        if (bytes.Length > MaxDecodedImageBytes)
            throw new InvalidOperationException("Generated image exceeded the 20 MB safety limit.");
        var mime = DetectImageMimeType(bytes)
            ?? throw new InvalidOperationException("Generated payload was not a valid PNG, JPEG, WebP, or GIF image.");
        return (bytes, mime);
    }

    public static string? DetectImageMimeType(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            return null;
        // PNG
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return "image/png";
        // JPEG
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        // WebP
        if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
            data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
            return "image/webp";
        // GIF
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38 &&
            (data[4] == 0x37 || data[4] == 0x39) && data[5] == 0x61)
            return "image/gif";
        return null;
    }

    public async Task<GeneratedImageArtifact> GenerateAsync(
        string prompt,
        string modelId,
        string apiKey,
        string? aspectRatio = null,
        bool imageOnlyPreferred = false,
        CancellationToken ct = default)
    {
        var trimmedKey = (apiKey ?? string.Empty).Trim();
        if (trimmedKey.Length == 0)
            throw new InvalidOperationException("Missing OpenRouter API key.");
        var trimmedModel = (modelId ?? string.Empty).Trim();
        if (trimmedModel.Length == 0)
            throw new InvalidOperationException("No OpenRouter image model selected.");
        var trimmedPrompt = (prompt ?? string.Empty).Trim();
        if (trimmedPrompt.Length == 0)
            throw new InvalidOperationException("Missing image prompt.");

        var sw = Stopwatch.StartNew();
        bool useImageOnly = imageOnlyPreferred;
        bool retried = false;
        string responseJson;

        while (true)
        {
            var body = BuildRequestJson(trimmedPrompt, trimmedModel, aspectRatio, useImageOnly);
            using var req = BuildHttpRequest(body, trimmedKey);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                responseJson = text;
                break;
            }
            var scrubbed = LlmNetworking.ScrubErrorBody(text, trimmedKey);
            if (!retried && ShouldRetryWithAlternateModality((int)resp.StatusCode, scrubbed))
            {
                retried = true;
                useImageOnly = !useImageOnly;
                continue;
            }
            var preview = scrubbed.Length > 240 ? scrubbed[..240] : scrubbed;
            throw new HttpRequestException($"OpenRouter image error (HTTP {(int)resp.StatusCode}): {preview}", null, resp.StatusCode);
        }

        var source = ParseImageSource(responseJson);
        byte[] imageBytes;
        string mimeType;

        if (!string.IsNullOrEmpty(source.DataUrl))
        {
            (imageBytes, mimeType) = DecodeDataUrl(source.DataUrl);
        }
        else if (!string.IsNullOrEmpty(source.RawBase64))
        {
            (imageBytes, mimeType) = DecodeBase64Image(source.RawBase64);
        }
        else if (source.RemoteUrl is { } remoteUri)
        {
            if (!string.Equals(remoteUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                !WebSearchEngine.IsSafePublicHttpUrl(remoteUri))
            {
                throw new InvalidOperationException("Blocked unsafe image download URL.");
            }
            using var dlReq = new HttpRequestMessage(HttpMethod.Get, remoteUri);
            using var dlResp = await _httpClient.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!dlResp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed to download generated image (HTTP {(int)dlResp.StatusCode}).");
            if (dlResp.Content.Headers.ContentLength is long declared && declared > MaxDecodedImageBytes)
                throw new InvalidOperationException("Generated image exceeded the 20 MB safety limit.");

            await using var stream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16_384];
            while (true)
            {
                int read = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (ms.Length + read > MaxDecodedImageBytes)
                    throw new InvalidOperationException("Generated image exceeded the 20 MB safety limit.");
                ms.Write(buf, 0, read);
            }
            imageBytes = ms.ToArray();
            mimeType = DetectImageMimeType(imageBytes)
                ?? throw new InvalidOperationException("Downloaded file was not a valid image.");
        }
        else
        {
            throw new InvalidOperationException("No image payload found in OpenRouter response.");
        }

        sw.Stop();
        return new GeneratedImageArtifact(
            Guid.NewGuid(),
            imageBytes,
            mimeType,
            trimmedPrompt,
            trimmedModel,
            source.Caption,
            source.CostUsd,
            (int)sw.ElapsedMilliseconds);
    }

    private static string? ExtractCaption(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
            return null;
        if (content.ValueKind == JsonValueKind.String)
        {
            var s = content.GetString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String &&
                    string.Equals(t.GetString(), "text", StringComparison.Ordinal) &&
                    item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String &&
                    txt.GetString() is { Length: > 0 } s)
                {
                    parts.Add(s);
                }
            }
            var joined = string.Join(" ", parts).Trim();
            return joined.Length == 0 ? null : joined;
        }
        return null;
    }

    private static string? ExtractUrlString(JsonElement obj)
    {
        if (obj.TryGetProperty("image_url", out var iu))
        {
            if (iu.ValueKind == JsonValueKind.Object &&
                iu.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String &&
                u.GetString() is { Length: > 0 } nestedUrl)
                return nestedUrl;
            if (iu.ValueKind == JsonValueKind.String && iu.GetString() is { Length: > 0 } directUrl)
                return directUrl;
        }
        if (obj.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String && urlProp.GetString() is { Length: > 0 } urlStr)
            return urlStr;
        if (obj.TryGetProperty("b64_json", out var b64Prop) && b64Prop.ValueKind == JsonValueKind.String && b64Prop.GetString() is { Length: > 0 } b64)
            return $"data:image/png;base64,{b64}";
        return null;
    }

    private static ParsedImageSource BuildParsedSource(string raw, string? caption, double? costUsd)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return new ParsedImageSource(trimmed, null, null, caption, costUsd);
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return new ParsedImageSource(null, uri, null, caption, costUsd);
        return new ParsedImageSource(null, null, trimmed, caption, costUsd);
    }
}
