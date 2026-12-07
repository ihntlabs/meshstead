using System.Text.Json;

namespace Meshstead.Knowledge;

/// <summary>
/// Data of a knowledge source citation part (<see cref="Meshstead.Rooms.TurnPartKinds.KnowledgeCitation"/>, version 1).
/// </summary>
public sealed record KnowledgeCitationPartData(
    Guid CollectionId,
    string CollectionSlug,
    string CollectionName,
    string Path,
    string Title,
    string? HeadingPath = null)
{
    public const int MaxTitleChars = 140;
    public const int MaxPathChars = 300;
    public const int MaxHeadingChars = 200;
    public const int MaxNameChars = 100;
    public const int MaxSlugChars = 64;
    private const int MaxSummaryChars = 500;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static KnowledgeCitationPartData? Create(
        Guid collectionId,
        string? collectionSlug,
        string? collectionName,
        string? path,
        string? title,
        string? headingPath = null)
    {
        if (collectionId == Guid.Empty) return null;
        if (string.IsNullOrWhiteSpace(collectionSlug) || string.IsNullOrWhiteSpace(path)) return null;

        var slug = Clamp(collectionSlug.Trim(), MaxSlugChars);
        var name = Clamp(string.IsNullOrWhiteSpace(collectionName) ? slug : collectionName.Trim(), MaxNameChars);
        var cleanPath = Clamp(path.Trim(), MaxPathChars);
        var cleanTitle = Clamp(string.IsNullOrWhiteSpace(title) ? cleanPath : title.Trim(), MaxTitleChars);
        var cleanHeading = string.IsNullOrWhiteSpace(headingPath) ? null : Clamp(headingPath.Trim(), MaxHeadingChars);

        return new KnowledgeCitationPartData(collectionId, slug, name, cleanPath, cleanTitle, cleanHeading);
    }

    public string Summary()
    {
        var summary = string.IsNullOrWhiteSpace(HeadingPath)
            ? $"Source: {CollectionName} · {Title}"
            : $"Source: {CollectionName} · {Title} § {HeadingPath}";
        return summary.Length <= MaxSummaryChars ? summary : summary[..MaxSummaryChars];
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static KnowledgeCitationPartData? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<KnowledgeCitationPartData>(json, Options);
            return data is not null
                && data.CollectionId != Guid.Empty
                && data.CollectionSlug is { Length: > 0 and <= MaxSlugChars }
                && data.CollectionName is { Length: > 0 and <= MaxNameChars }
                && data.Path is { Length: > 0 and <= MaxPathChars }
                && data.Title is { Length: > 0 and <= MaxTitleChars }
                && (data.HeadingPath is null || data.HeadingPath.Length <= MaxHeadingChars)
                ? data
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
