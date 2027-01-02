using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Providers;

public enum OllamaCatalogStatus
{
    Ok = 0,
    NotOllama = 1,
    Unreachable = 2,
    AuthFailed = 3,
    Misconfigured = 4,
}

public enum OllamaDeleteOutcome
{
    Deleted = 0,
    NotFound = 1,
    Failed = 2,
}

public sealed class OllamaConnectionRefusedException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed class OllamaStreamIdleTimeoutException()
    : TimeoutException("The pull timed out after 5 minutes without progress from Ollama.");

public interface IOllamaTransport
{
    /// <summary>
    /// Returns the shared <see cref="HttpMessageInvoker"/> owned by this transport (callers must not dispose it).
    /// Implementations must return a non-buffering invoker (not a default-buffering <see cref="HttpClient"/>)
    /// so <c>POST /api/pull</c> NDJSON frames stream incrementally with caller-managed timeouts.
    /// </summary>
    HttpMessageInvoker Create();
}

public sealed record InstalledOllamaModel(
    string Model,
    long SizeBytes,
    string? Digest,
    DateTimeOffset? ModifiedAt,
    string? Family,
    string? ParameterSize,
    string? QuantizationLevel);

public sealed record OllamaCatalogResult(
    OllamaCatalogStatus Status,
    IReadOnlyList<InstalledOllamaModel> Models,
    string? Error = null);

public sealed record OllamaPullProgressUpdate(
    string Phase,
    string? CurrentDigest,
    long CompletedBytes,
    long TotalBytes,
    int? Percent);

public sealed record OllamaPullResult(bool Succeeded, string? Error = null);

public sealed record OllamaDeleteResult(OllamaDeleteOutcome Outcome, string? Error = null);

public interface IOllamaAdminClient
{
    Task<OllamaCatalogResult> ListModelsAsync(Uri ollamaBaseUri, string? apiKey, CancellationToken ct);

    Task<OllamaPullResult> PullModelAsync(
        Uri ollamaBaseUri,
        string? apiKey,
        string canonicalModel,
        Func<OllamaPullProgressUpdate, CancellationToken, Task> onProgress,
        CancellationToken ct);

    Task<OllamaDeleteResult> DeleteModelAsync(Uri ollamaBaseUri, string? apiKey, string submittedModel, CancellationToken ct);
}

/// <summary>
/// Secret scrubbing and untrusted-text sanitization for upstream Ollama responses and exceptions.
/// Always scrubs secrets of at least <see cref="MinScrubbedSecretLength"/> characters before truncation
/// so a key straddling the truncation boundary can never leak partially.
/// </summary>
public static partial class OllamaTextSanitizer
{
    public const int MinScrubbedSecretLength = 8;

    [GeneratedRegex("^[a-zA-Z0-9:._-]{1,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();

    public static string ScrubAndSanitizeError(string? raw, string? apiKey, int maxChars = 240)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
            return "";

        var scrubbed = ScrubKey(raw, apiKey);
        var cleaned = StripAndCollapse(scrubbed);
        return Truncate(cleaned, maxChars);
    }

    public static string SanitizePhase(string? raw, string? apiKey, int maxChars = 120)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
            return "Working";

        var scrubbed = ScrubKey(raw, apiKey);
        var cleaned = StripAndCollapse(scrubbed);
        if (cleaned.Length == 0 || cleaned.Contains('<') || cleaned.Contains('>'))
            return "Working";

        return Truncate(cleaned, maxChars);
    }

    public static string? SanitizeDigest(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        return DigestPattern().IsMatch(trimmed) ? trimmed : null;
    }

    internal static string? SanitizeDetail(string? raw, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
            return null;

        var cleaned = StripAndCollapse(raw);
        return cleaned.Length == 0 ? null : Truncate(cleaned, maxChars);
    }

    private static string ScrubKey(string text, string? apiKey)
    {
        var trimmedKey = apiKey?.Trim();
        if (trimmedKey is { Length: >= MinScrubbedSecretLength })
            return text.Replace(trimmedKey, "[key]", StringComparison.Ordinal);

        return text;
    }

    private static string StripAndCollapse(string text)
    {
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;

        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }

            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.Format or UnicodeCategory.Surrogate)
                continue;

            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];
}
