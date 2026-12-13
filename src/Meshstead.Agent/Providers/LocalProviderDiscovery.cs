using System.Text;
using System.Text.Json;

namespace Meshstead.Providers;

/// <summary>
/// Safely probes local Ollama (<c>/api/tags</c>) and LM Studio / OpenAI-compatible (<c>/v1/models</c>) runtimes
/// on loopback, <c>host.docker.internal</c>, or explicit RFC1918 LAN addresses without weakening general SSRF protection.
/// </summary>
public sealed class LocalProviderDiscovery(Func<HttpClient> createClient) : ILocalProviderDiscovery
{
    public const string HttpClientName = "local-provider-discovery";
    public const int MaxResponseBytes = 512 * 1024;
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(2500);

    public const string KindOllama = "ollama";
    public const string KindLmStudio = "lmstudio";
    public const string KindOpenAiCompatible = "openai-compatible";

    internal static readonly (string HintKind, string Origin)[] DefaultCandidates =
    [
        (KindOllama, "http://localhost:11434"),
        (KindOllama, "http://host.docker.internal:11434"),
        (KindLmStudio, "http://localhost:1234"),
        (KindLmStudio, "http://host.docker.internal:1234"),
    ];

    /// <summary>
    /// True only for explicit <c>http</c>/<c>https</c> URLs targeting loopback (<c>localhost</c>, <c>127.0.0.0/8</c>, <c>::1</c>),
    /// <c>host.docker.internal</c>, <c>host.containers.internal</c>, or RFC1918 private LAN IPv4 addresses.
    /// Explicitly rejects link-local/cloud metadata (<c>169.254.0.0/16</c>, <c>fe80::/10</c>), <c>0.0.0.0</c>, <c>::</c>,
    /// embedded credentials, and public hosts.
    /// </summary>
    public static bool IsAllowedLocalProviderUrl(string? baseUrl) =>
        LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(baseUrl);

    /// <summary>
    /// Validates <paramref name="baseUrl"/> against the local-only allowlist and returns its normalized origin
    /// (scheme + host + port only, stripping any path, query, fragment, or userinfo).
    /// </summary>
    public static bool TryParseAllowedOrigin(string? baseUrl, out Uri? origin) =>
        LocalProviderUrlPolicy.TryParseAllowedOrigin(baseUrl, out origin);

    public async Task<LocalProviderDiscoveryResponse> DiscoverAsync(string? customBaseUrl, CancellationToken ct)
    {
        var candidates = new List<(string? HintKind, Uri Origin)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(customBaseUrl))
        {
            if (!TryParseAllowedOrigin(customBaseUrl, out var customOrigin) || customOrigin is null)
                return new LocalProviderDiscoveryResponse([]);

            var key = FormatOrigin(customOrigin);
            if (seen.Add(key))
                candidates.Add((null, customOrigin));
        }

        foreach (var (hint, raw) in DefaultCandidates)
        {
            if (!TryParseAllowedOrigin(raw, out var origin) || origin is null) continue;
            var key = FormatOrigin(origin);
            if (seen.Add(key))
                candidates.Add((hint, origin));
        }

        var tasks = candidates.Select(c => ProbeCandidateAsync(c.HintKind, c.Origin, ct)).ToArray();
        var results = await Task.WhenAll(tasks);

        var runtimes = results
            .OfType<DiscoveredLocalRuntime>()
            .ToList();

        return new LocalProviderDiscoveryResponse(runtimes);
    }

    private async Task<DiscoveredLocalRuntime?> ProbeCandidateAsync(string? hintKind, Uri origin, CancellationToken ct)
    {
        var originText = FormatOrigin(origin);
        var normalizedBaseUrl = originText + "/v1";

        if (hintKind == KindLmStudio)
        {
            var openAi = await TryProbeOpenAiModelsAsync(originText, normalizedBaseUrl, KindLmStudio, ct);
            if (openAi is not null) return openAi;
            return await TryProbeOllamaTagsAsync(originText, normalizedBaseUrl, ct);
        }

        // For Ollama candidates or custom URLs, check Ollama /api/tags first so Ollama is recognized accurately,
        // then fall back to standard OpenAI-compatible /v1/models (LM Studio, vLLM, llama-swap, etc.).
        var ollama = await TryProbeOllamaTagsAsync(originText, normalizedBaseUrl, ct);
        if (ollama is not null) return ollama;

        var fallbackKind = origin.Port == 1234 ? KindLmStudio : KindOpenAiCompatible;
        return await TryProbeOpenAiModelsAsync(originText, normalizedBaseUrl, fallbackKind, ct);
    }

    private async Task<DiscoveredLocalRuntime?> TryProbeOllamaTagsAsync(string originText, string normalizedBaseUrl, CancellationToken ct)
    {
        var body = await TryGetCappedJsonAsync(originText + "/api/tags", ct);
        if (body is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("models", out var modelsProp)
                || modelsProp.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var models = new List<string>();
            foreach (var item in modelsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? name = null;
                if (item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    name = n.GetString();
                else if (item.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                    name = m.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                    models.Add(name.Trim());
            }

            return new DiscoveredLocalRuntime(
                KindOllama,
                "ollama",
                normalizedBaseUrl,
                [.. models.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<DiscoveredLocalRuntime?> TryProbeOpenAiModelsAsync(
        string originText,
        string normalizedBaseUrl,
        string kind,
        CancellationToken ct)
    {
        var body = await TryGetCappedJsonAsync(originText + "/v1/models", ct);
        if (body is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var dataProp)
                || dataProp.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var models = new List<string>();
            foreach (var item in dataProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    var value = id.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                        models.Add(value.Trim());
                }
            }

            var slug = kind == KindLmStudio ? "lmstudio" : "local-llm";
            return new DiscoveredLocalRuntime(
                kind,
                slug,
                normalizedBaseUrl,
                [.. models.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<string?> TryGetCappedJsonAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);

        try
        {
            using var client = createClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            // Never follow redirects (3xx) and require 2xx OK.
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is > MaxResponseBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;
                total += read;
                if (total > MaxResponseBytes) return null;
                ms.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string FormatOrigin(Uri origin) =>
        origin.IsDefaultPort
            ? $"{origin.Scheme}://{origin.Host}"
            : $"{origin.Scheme}://{origin.Host}:{origin.Port}";
}
