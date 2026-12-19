using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Benson.Core.Networking;

/// <summary>
/// OpenRouter model catalog metadata, pricing, image-model filtering, and discovery client.
/// </summary>
public static class OpenRouterCatalog
{
    public const string BaseUrl = "https://openrouter.ai/api/v1";
    public const string DefaultModel = "anthropic/claude-haiku-5.5";
    public const string DefaultDeepAnthropicModel = "anthropic/claude-sonnet-5.5";
    public const string AppTitle = "Benson";
    public const string AppReferer = "https://github.com/kenveroworks/benson";

    private const int MaxCatalogBytes = 16 * 1024 * 1024;
    private static readonly Uri ModelsEndpointUri = new($"{BaseUrl}/models");

    /// <summary>
    /// The charge OpenRouter reports for a request (<c>usage.cost</c>, in USD). Returns <see langword="null"/>
    /// unless the request went to <c>https://openrouter.ai</c> and the value is a finite, non-negative number,
    /// so callers fall back to the token-based estimate. A reported zero (a free request) stays zero.
    /// </summary>
    public static double? ReportedCostUsd(JsonElement usage, Uri? endpointUri)
    {
        if (endpointUri is null || !endpointUri.IsAbsoluteUri ||
            !endpointUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            !endpointUri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (usage.ValueKind != JsonValueKind.Object ||
            !usage.TryGetProperty("cost", out var cost) ||
            cost.ValueKind != JsonValueKind.Number ||
            !cost.TryGetDouble(out double usd))
        {
            return null;
        }

        return double.IsFinite(usd) && usd >= 0 ? usd : null;
    }

    /// <summary>
    /// Returns <see langword="true"/> when an OpenRouter model should be routed through
    /// OpenRouter's native Anthropic Messages API (<c>/api/v1/messages</c>) for prompt caching and adaptive thinking.
    /// </summary>
    public static bool UsesAnthropicMessagesApi(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return false;
        return modelId.Trim().ToLowerInvariant().StartsWith("anthropic/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves the deep-escalation target for an OpenRouter model (escalates Haiku 5.5 to Sonnet 5.5 when opted in).
    /// </summary>
    public static string ResolveDeepModelId(string? modelId, bool useDeepEscalation)
    {
        string trimmed = (modelId ?? string.Empty).Trim();
        if (!useDeepEscalation)
            return trimmed;
        return string.Equals(trimmed, DefaultModel, StringComparison.OrdinalIgnoreCase)
            ? DefaultDeepAnthropicModel
            : trimmed;
    }

    public sealed record Pricing(
        double? PromptPerToken = null,
        double? CompletionPerToken = null,
        double? ImagePrice = null,
        double? RequestPrice = null)
    {
        /// <summary>
        /// Compact chat price tag (e.g. "$0.10/$0.50 /M" or "Free"). Null when dynamic (-1) or unavailable.
        /// </summary>
        public string? ChatPriceLabel
        {
            get
            {
                if (PromptPerToken is not { } p || CompletionPerToken is not { } c || p < 0 || c < 0)
                    return null;
                if (p == 0 && c == 0)
                    return "Free";
                return $"{FormatUsd(p * 1_000_000.0)}/{FormatUsd(c * 1_000_000.0)} /M";
            }
        }

        /// <summary>
        /// Compact image generation price tag (e.g. "$0.04/img", "$30/M out", or "Free").
        /// </summary>
        public string? ImagePriceLabel
        {
            get
            {
                if (ImagePrice is { } img && img > 0)
                    return $"{FormatUsd(img)}/img";
                if (RequestPrice is { } req && req > 0)
                    return $"{FormatUsd(req)}/img";
                if (CompletionPerToken is { } comp && comp > 0)
                    return $"{FormatUsd(comp * 1_000_000.0)}/M out";

                bool pZero = (PromptPerToken ?? 0) == 0;
                bool cZero = (CompletionPerToken ?? 0) == 0;
                bool imgZero = (ImagePrice ?? 0) == 0;
                bool reqZero = (RequestPrice ?? 0) == 0;
                bool hasAnyZero = PromptPerToken == 0 || CompletionPerToken == 0 || ImagePrice == 0 || RequestPrice == 0;
                if (hasAnyZero && pZero && cZero && imgZero && reqZero)
                    return "Free";
                return null;
            }
        }

        public string? ChatPriceDetail
        {
            get
            {
                if (PromptPerToken is not { } p || CompletionPerToken is not { } c || p < 0 || c < 0)
                    return null;
                if (p == 0 && c == 0)
                    return "Free";
                return $"{FormatUsd(p * 1_000_000.0)} input / {FormatUsd(c * 1_000_000.0)} output per 1M tokens";
            }
        }

        public string? ImagePriceDetail
        {
            get
            {
                if (ImagePrice is { } img && img > 0)
                    return $"{FormatUsd(img)} per generated image";
                if (RequestPrice is { } req && req > 0)
                    return $"{FormatUsd(req)} per image request";
                if (CompletionPerToken is { } comp && comp > 0)
                    return $"{FormatUsd(comp * 1_000_000.0)} per 1M output tokens (token-priced image model)";
                return ImagePriceLabel == "Free" ? "Free" : null;
            }
        }

        public static string FormatUsd(double value)
        {
            if (!double.IsFinite(value) || value <= 0)
                return "$0";
            if (value < 0.001)
                return string.Create(CultureInfo.InvariantCulture, $"${value:F4}");
            if (value < 0.01)
                return string.Create(CultureInfo.InvariantCulture, $"${value:F3}");
            if (value < 10.0)
            {
                double rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
                return Math.Abs(rounded - Math.Round(rounded)) < 0.0001
                    ? string.Create(CultureInfo.InvariantCulture, $"${rounded:F0}")
                    : string.Create(CultureInfo.InvariantCulture, $"${rounded:F2}");
            }
            double roundedLarge = Math.Round(value, 1, MidpointRounding.AwayFromZero);
            return Math.Abs(roundedLarge - Math.Round(roundedLarge)) < 0.0001
                ? string.Create(CultureInfo.InvariantCulture, $"${roundedLarge:F0}")
                : string.Create(CultureInfo.InvariantCulture, $"${roundedLarge:F1}");
        }
    }

    public sealed record Model(
        string Id,
        string Name,
        Pricing? Pricing = null,
        bool SupportsTextOutput = true)
    {
        public string? ChatPriceLabel => Pricing?.ChatPriceLabel;
        public string? ImagePriceLabel => Pricing?.ImagePriceLabel;

        public bool Matches(string? query)
        {
            if (string.IsNullOrEmpty(query))
                return true;
            return Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || Id.Contains(query, StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed record Catalog(
        IReadOnlyList<Model> ChatModels,
        IReadOnlyList<Model> ImageModels);

    /// <summary>
    /// Parses an OpenRouter <c>/api/v1/models</c> JSON response into both chat/vision tool-calling models
    /// and image-generation models from a single pass.
    /// </summary>
    public static Catalog ParseCatalog(ReadOnlyMemory<byte> data)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var dataEl) ||
            dataEl.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("OpenRouter catalog response is missing a 'data' array.");
        }

        var seenChat = new HashSet<string>(StringComparer.Ordinal);
        var seenImage = new HashSet<string>(StringComparer.Ordinal);
        var chatModels = new List<Model>();
        var imageModels = new List<Model>();

        foreach (var entry in dataEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            string? id = TryGetString(entry, "id");
            if (string.IsNullOrEmpty(id) || id.EndsWith(":batch", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!entry.TryGetProperty("architecture", out var arch) || arch.ValueKind != JsonValueKind.Object)
                continue;

            bool hasImageIn = JsonArrayContainsString(arch, "input_modalities", "image");
            bool hasTextOut = JsonArrayContainsString(arch, "output_modalities", "text");
            bool hasImageOut = JsonArrayContainsString(arch, "output_modalities", "image");
            bool hasTools = JsonArrayContainsString(entry, "supported_parameters", "tools");

            string? rawName = TryGetString(entry, "name");
            string name = string.IsNullOrEmpty(rawName) ? id : rawName;
            Pricing? pricing = TryParsePricing(entry);

            if (hasImageIn && hasTextOut && hasTools && seenChat.Add(id))
            {
                chatModels.Add(new Model(id, name, pricing, SupportsTextOutput: true));
            }

            if (hasImageOut && seenImage.Add(id))
            {
                imageModels.Add(new Model(id, name, pricing, SupportsTextOutput: hasTextOut));
            }
        }

        chatModels.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        imageModels.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return new Catalog(chatModels, imageModels);
    }

    public static Catalog ParseCatalog(string json) =>
        ParseCatalog(Encoding.UTF8.GetBytes(json ?? string.Empty));

    /// <summary>
    /// Parses interactive vision + text + tool-calling models (excluding <c>:batch</c>).
    /// </summary>
    public static IReadOnlyList<Model> ParseModels(ReadOnlyMemory<byte> data) =>
        ParseCatalog(data).ChatModels;

    public static IReadOnlyList<Model> ParseModels(string json) =>
        ParseCatalog(json).ChatModels;

    /// <summary>
    /// Parses image-generating models (<c>output_modalities</c> containing <c>"image"</c>).
    /// </summary>
    public static IReadOnlyList<Model> ParseImageModels(ReadOnlyMemory<byte> data) =>
        ParseCatalog(data).ImageModels;

    public static IReadOnlyList<Model> ParseImageModels(string json) =>
        ParseCatalog(json).ImageModels;

    /// <summary>
    /// Builds the read-only catalog discovery GET request (sends ranking headers, never sends an API key).
    /// </summary>
    public static HttpRequestMessage BuildFetchRequest()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, ModelsEndpointUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        req.Headers.TryAddWithoutValidation("X-Title", AppTitle);
        req.Headers.TryAddWithoutValidation("HTTP-Referer", AppReferer);
        return req;
    }

    public static async Task<Catalog> FetchCatalogAsync(CancellationToken ct = default)
    {
        using var client = LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(20));
        return await FetchCatalogAsync(client, ct).ConfigureAwait(false);
    }

    public static async Task<Catalog> FetchCatalogAsync(HttpClient httpClient, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        using var req = BuildFetchRequest();
        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"OpenRouter catalog request failed with HTTP {(int)resp.StatusCode}.", null, resp.StatusCode);

        if (resp.Content.Headers.ContentLength is long declared && declared > MaxCatalogBytes)
            throw new InvalidOperationException("OpenRouter catalog response exceeded maximum allowed size.");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16_384];
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            if (ms.Length + read > MaxCatalogBytes)
                throw new InvalidOperationException("OpenRouter catalog response exceeded maximum allowed size.");
            ms.Write(buffer, 0, read);
        }

        var catalog = ParseCatalog(ms.GetBuffer().AsMemory(0, (int)ms.Length));
        if (catalog.ChatModels.Count == 0)
            throw new InvalidOperationException("OpenRouter catalog returned no compatible vision tool-calling models.");

        return catalog;
    }

    public static async Task<IReadOnlyList<Model>> FetchAsync(CancellationToken ct = default) =>
        (await FetchCatalogAsync(ct).ConfigureAwait(false)).ChatModels;

    public static async Task<IReadOnlyList<Model>> FetchAsync(HttpClient httpClient, CancellationToken ct = default) =>
        (await FetchCatalogAsync(httpClient, ct).ConfigureAwait(false)).ChatModels;

    private static Pricing? TryParsePricing(JsonElement entry)
    {
        if (!entry.TryGetProperty("pricing", out var pr) || pr.ValueKind != JsonValueKind.Object)
            return null;
        double? prompt = TryParseDouble(pr, "prompt");
        double? completion = TryParseDouble(pr, "completion");
        double? image = TryParseDouble(pr, "image");
        double? request = TryParseDouble(pr, "request");
        if (prompt is null && completion is null && image is null && request is null)
            return null;
        return new Pricing(prompt, completion, image, request);
    }

    private static double? TryParseDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var num) && double.IsFinite(num))
            return num;
        if (prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                double.IsFinite(parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static bool JsonArrayContainsString(JsonElement obj, string propertyName, string expected)
    {
        if (!obj.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String &&
                string.Equals(item.GetString(), expected, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
