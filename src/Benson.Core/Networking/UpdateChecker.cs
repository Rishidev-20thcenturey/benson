using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Benson.Core.Networking;

/// <summary>
/// Passive, read-only once-per-launch check for a newer stable GitHub release.
/// Sends no app version, telemetry, or cookies, and never auto-downloads or auto-installs.
/// </summary>
public static class UpdateChecker
{
    public const string ReleasesPageUrl = "https://github.com/kenveroworks/benson-windows/releases/latest";
    private const string LatestApiUrl = "https://api.github.com/repos/kenveroworks/benson-windows/releases/latest";
    private const int MaxResponseBytes = 262_144;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    public static int[]? ParseVersion(string? raw, bool allowSuffix = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        int suffixIdx = s.IndexOfAny(['-', '+']);
        if (suffixIdx >= 0)
        {
            if (!allowSuffix) return null;
            s = s[..suffixIdx];
        }

        string[] parts = s.Split('.');
        if (parts.Length is < 2 or > 4) return null;

        var nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0 || !part.All(char.IsAsciiDigit)) return null;
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return null;
            nums[i] = n;
        }
        return nums;
    }

    public static bool IsNewerVersion(string? latest, string? current)
    {
        int[]? l = ParseVersion(latest);
        int[]? c = ParseVersion(current, allowSuffix: true);
        if (l is null || c is null) return false;

        int count = Math.Max(l.Length, c.Length);
        for (int i = 0; i < count; i++)
        {
            int lv = i < l.Length ? l[i] : 0;
            int cv = i < c.Length ? c[i] : 0;
            if (lv != cv) return lv > cv;
        }
        return false;
    }

    public static string? ExtractNewerTag(ReadOnlyMemory<byte> utf8Json, string? currentVersion)
    {
        if (utf8Json.Length is 0 or > MaxResponseBytes) return null;
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
            if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
            if (!root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String) return null;

            string rawTag = (tagEl.GetString() ?? string.Empty).Trim();
            if (!IsNewerVersion(rawTag, currentVersion)) return null;

            string stripped = (rawTag.StartsWith('v') || rawTag.StartsWith('V')) ? rawTag[1..] : rawTag;
            return "v" + stripped;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<string?> CheckForUpdateAsync(string? currentVersion, CancellationToken ct = default)
    {
        if (ParseVersion(currentVersion, allowSuffix: true) is null) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            req.Headers.TryAddWithoutValidation("User-Agent", "Benson");

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK) return null;
            if (resp.Content.Headers.ContentLength > MaxResponseBytes) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxResponseBytes) return null;
                ms.Write(buf, 0, read);
            }
            return ExtractNewerTag(ms.ToArray(), currentVersion);
        }
        catch
        {
            return null;
        }
    }
}
