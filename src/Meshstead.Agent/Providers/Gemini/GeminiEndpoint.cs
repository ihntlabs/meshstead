using Google.GenAI;
using Google.GenAI.Types;

namespace Meshstead.Providers.Gemini;

/// <summary>Google Gemini native API endpoint helpers: URL/version normalization, client creation, and model defaults.</summary>
public static class GeminiEndpoint
{
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";
    public const string DefaultApiVersion = "v1beta";
    public const int DefaultGeminiContextWindow = 1_048_576;

    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Normalizes a configured Gemini base URL into <c>(BaseUrl, ApiVersion)</c>.
    /// Defaults to <see cref="DefaultBaseUrl"/> and <see cref="DefaultApiVersion"/> (<c>v1beta</c>, required for preview
    /// models and <c>thinkingConfig</c> features).
    /// </summary>
    public static (string BaseUrl, string ApiVersion) ParseBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (DefaultBaseUrl, DefaultApiVersion);

        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
            return (trimmed[..^7], "v1beta");
        if (trimmed.EndsWith("/v1alpha", StringComparison.OrdinalIgnoreCase))
            return (trimmed[..^8], "v1alpha");
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return (trimmed[..^3], "v1");

        return (trimmed, DefaultApiVersion);
    }

    /// <summary>Trims whitespace and strips a leading <c>models/</c> resource prefix if present.</summary>
    public static string NormalizeModelId(string model)
    {
        var trimmed = (model ?? "").Trim();
        return trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? trimmed[7..]
            : trimmed;
    }

    /// <summary>Default 1M context window for Gemini models when <c>Models.GetAsync</c> cannot be queried.</summary>
    public static int? DefaultWindowFor(string model) =>
        NormalizeModelId(model).StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
            ? DefaultGeminiContextWindow
            : null;

    /// <summary>
    /// Builds a <see cref="Client"/> targeting the Gemini Developer API with SDK retries disabled (Wolverine/TurnSettings
    /// owns retries) and a shared or caller-provided <see cref="HttpClient"/>. Do not dispose the returned client when
    /// using <see cref="SharedHttp"/> or a caller-owned <paramref name="http"/>.
    /// </summary>
    public static Client CreateClient(string apiKey, string? baseUrl = null, HttpClient? http = null)
    {
        var (parsedBase, apiVersion) = ParseBaseUrl(baseUrl);
        return new Client(
            vertexAI: false,
            apiKey: apiKey,
            httpOptions: new HttpOptions
            {
                BaseUrl = parsedBase,
                ApiVersion = apiVersion,
                RetryOptions = new HttpRetryOptions { Attempts = 1 },
            },
            clientOptions: new ClientOptions
            {
                HttpClientFactory = () => http ?? SharedHttp,
            });
    }
}
