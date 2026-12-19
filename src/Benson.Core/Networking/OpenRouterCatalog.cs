using System.Net;
using System.Text;
using System.Text.Json;

namespace Benson.Core.Networking;

/// <summary>
/// OpenRouter model catalog metadata, filtering, and discovery client.
/// </summary>
public static class OpenRouterCatalog
{
    public const string BaseUrl = "https://openrouter.ai/api/v1";
    public const string DefaultModel = "anthropic/claude-haiku-5.5";
    public const string AppTitle = "Benson";
    public const string AppReferer = "https://github.com/kenveroworks/benson";

    private const int MaxCatalogBytes = 16 * 1024 * 1024;
    private static readonly Uri ModelsEndpointUri = new($"{BaseUrl}/models");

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

    public sealed record Model(string Id, string Name)
    {
        public bool Matches(string? query)
        {
            if (string.IsNullOrEmpty(query))
                return true;
            return Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || Id.Contains(query, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Parses an OpenRouter <c>/api/v1/models</c> JSON response, keeping only interactive vision + text + tool-calling
    /// models (excluding <c>:batch</c> entries), deduplicated by ID and sorted by display name.
    /// </summary>
    public static IReadOnlyList<Model> ParseModels(ReadOnlyMemory<byte> data)
    {
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var dataEl) ||
            dataEl.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("OpenRouter catalog response is missing a 'data' array.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var models = new List<Model>();

        foreach (var entry in dataEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            string? id = TryGetString(entry, "id");
            if (string.IsNullOrEmpty(id) || id.EndsWith(":batch", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!entry.TryGetProperty("architecture", out var arch) || arch.ValueKind != JsonValueKind.Object)
                continue;

            if (!JsonArrayContainsString(arch, "input_modalities", "image"))
                continue;
            if (!JsonArrayContainsString(arch, "output_modalities", "text"))
                continue;
            if (!JsonArrayContainsString(entry, "supported_parameters", "tools"))
                continue;

            if (!seen.Add(id))
                continue;

            string? rawName = TryGetString(entry, "name");
            string name = string.IsNullOrEmpty(rawName) ? id : rawName;
            models.Add(new Model(id, name));
        }

        models.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return models;
    }

    /// <summary>
    /// Parses an OpenRouter <c>/api/v1/models</c> UTF-8 JSON string.
    /// </summary>
    public static IReadOnlyList<Model> ParseModels(string json) =>
        ParseModels(Encoding.UTF8.GetBytes(json ?? string.Empty));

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

    /// <summary>
    /// Fetches and filters the live OpenRouter model catalog without sending any API key.
    /// </summary>
    public static async Task<IReadOnlyList<Model>> FetchAsync(CancellationToken ct = default)
    {
        using var client = LlmNetworking.CreateHardenedClient(TimeSpan.FromSeconds(20));
        return await FetchAsync(client, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches and filters the OpenRouter model catalog using the provided <see cref="HttpClient"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Model>> FetchAsync(HttpClient httpClient, CancellationToken ct = default)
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

        var catalog = ParseModels(ms.GetBuffer().AsMemory(0, (int)ms.Length));
        if (catalog.Count == 0)
            throw new InvalidOperationException("OpenRouter catalog returned no compatible vision tool-calling models.");

        return catalog;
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
