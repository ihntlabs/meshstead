using System.Text.Json;

namespace Meshstead.Providers.Anthropic;

/// <summary>Anthropic Messages API endpoint helpers: URL normalization, auth headers, and model listing.</summary>
public static class AnthropicEndpoint
{
    public const string DefaultBaseUrl = "https://api.anthropic.com";
    public const string ApiVersion = "2023-06-01";
    public const int DefaultMaxTokens = 8192;
    public const int DefaultClaudeContextWindow = 200_000;

    /// <summary>Normalizes the configured base URL (or defaults to <see cref="DefaultBaseUrl"/>) without a trailing slash.</summary>
    public static Uri BaseUri(string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        return new Uri(raw);
    }

    /// <summary>The <c>/v1/messages</c> URI, accommodating base URLs given with or without a trailing <c>/v1</c>.</summary>
    public static Uri MessagesUri(string? baseUrl) => EndpointUri(baseUrl, "/messages");

    /// <summary>The <c>/v1/models</c> URI, accommodating base URLs given with or without a trailing <c>/v1</c>.</summary>
    public static Uri ModelsUri(string? baseUrl, int limit = 100) => EndpointUri(baseUrl, $"/models?limit={limit}");

    private static Uri EndpointUri(string? baseUrl, string pathAfterV1)
    {
        var root = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim()).TrimEnd('/');
        var prefix = root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root : root + "/v1";
        return new Uri(prefix + pathAfterV1);
    }

    /// <summary>Builds a <c>GET /v1/models</c> request with Anthropic's required <c>x-api-key</c> and <c>anthropic-version</c> headers.</summary>
    public static HttpRequestMessage ModelsRequest(string? baseUrl, string apiKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, ModelsUri(baseUrl));
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", ApiVersion);
        return request;
    }

    /// <summary>Reads model ids from Anthropic's <c>GET /v1/models</c> JSON payload, sorted ordinal.</summary>
    public static IReadOnlyList<string> ReadModels(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
            return [];

        var ids = new List<string>();
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 } modelId)
            {
                ids.Add(modelId);
            }
        }
        return ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Reads the context window for <paramref name="model"/> from Anthropic's <c>/v1/models</c> JSON if present
    /// (checking <see cref="ContextWindows.FromModelsJson"/> and <c>max_input_tokens</c>), otherwise falls back
    /// to <see cref="DefaultWindowFor"/> for known Claude models.
    /// </summary>
    public static int? ReadWindow(string json, string model)
    {
        if (ContextWindows.FromModelsJson(json, model) is { } standard) return standard;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in data.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty("id", out var id)
                        && id.ValueKind == JsonValueKind.String
                        && string.Equals(id.GetString(), model, StringComparison.Ordinal)
                        && entry.TryGetProperty("max_input_tokens", out var maxIn)
                        && maxIn.ValueKind == JsonValueKind.Number
                        && maxIn.TryGetInt32(out var n)
                        && n > 0)
                    {
                        return n;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to model-name default.
        }
        return DefaultWindowFor(model);
    }

    /// <summary>Anthropic's <c>/v1/models</c> omits context length; modern Claude models all have at least 200k.</summary>
    public static int? DefaultWindowFor(string model) =>
        model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ? DefaultClaudeContextWindow : null;
}
