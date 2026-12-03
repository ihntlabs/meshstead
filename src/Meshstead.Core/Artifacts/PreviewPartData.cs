using System.Text.Json;
using Meshstead.Tools;

namespace Meshstead.Artifacts;

/// <summary>
/// The data of a live-preview part (<see cref="Meshstead.Rooms.TurnPartKinds.Preview"/>, version 1). Stores the
/// agent id, TCP port inside the workspace, normalized initial path, and cleaned title — never a workspace key or
/// secret URL, since preview tickets are minted per viewer on demand.
/// </summary>
public sealed record PreviewPartData(string Agent, int Port, string Path, string Title)
{
    public const int MaxTitleChars = 120;
    public const int MaxPathChars = 200;
    private const int MaxSummaryChars = 500;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static bool IsAllowedPort(int port) => port is >= 1 and <= 65535 && port != 3128;

    /// <summary>
    /// Normalizes a preview start/redirect path: null/blank becomes <c>"/"</c>; must start with <c>"/"</c>, never
    /// <c>"//"</c> or <c>"/_meshstead"</c> (reserved preview-proxy prefix), and contain no whitespace or control characters.
    /// </summary>
    public static bool TryNormalizePath(string? raw, out string path)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            path = "/";
            return true;
        }
        var trimmed = raw.Trim();
        if (trimmed.Length > MaxPathChars
            || !trimmed.StartsWith('/')
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/\\", StringComparison.Ordinal)
            || string.Equals(trimmed, "/_meshstead", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("/_meshstead/", StringComparison.OrdinalIgnoreCase)
            || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            path = "/";
            return false;
        }
        path = trimmed;
        return true;
    }

    public static string CleanTitle(string? raw, int port)
    {
        var clean = ArtifactTitles.Clean(raw, $"Port {port}");
        return clean.Length <= MaxTitleChars ? clean : clean[..TextCuts.End(clean, MaxTitleChars)];
    }

    public string Summary()
    {
        var summary = Path == "/"
            ? $"Live preview: {Title} (port {Port})"
            : $"Live preview: {Title} (port {Port}{Path})";
        return summary.Length <= MaxSummaryChars ? summary : summary[..TextCuts.End(summary, MaxSummaryChars)];
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static PreviewPartData? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<PreviewPartData>(json, Options);
            return data is not null
                && !string.IsNullOrWhiteSpace(data.Agent)
                && IsAllowedPort(data.Port)
                && data.Title is { Length: > 0 and <= MaxTitleChars }
                && TryNormalizePath(data.Path, out var norm) && norm == data.Path
                ? data
                : null;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
