using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Tools;

namespace Meshstead.Artifacts;

/// <summary>
/// Where a shared file came from. <see cref="Class"/> is <c>supplied</c>: the agent handed it over, which is not a claim
/// that it is true or safe. <see cref="By"/> is <c>workspace</c> or <c>tool</c>, <see cref="Tool"/> is the tool's name
/// for the second, and <see cref="Label"/> is the words a person reads.
/// </summary>
public sealed record FileProvenance(string Class, string By, string? Tool, string Label)
{
    /// <summary>A file the agent put in its workspace.</summary>
    public static FileProvenance Workspace() => new("supplied", "workspace", null, "From the agent's workspace");

    /// <summary>A file a tool fetched.</summary>
    public static FileProvenance FromTool(string tool) => new("supplied", "tool", tool, $"Fetched by {tool}");
}

/// <summary>
/// The data of a file part (<see cref="Meshstead.Rooms.TurnPartKinds.File"/>, version 1): what the chat shows for a file
/// and what it needs to ask for it. The bytes are in the thread's artifact record, under <see cref="ArtifactId"/>.
/// <see cref="MediaType"/> and <see cref="Display"/> come from <see cref="MediaSniffer"/>, never from a name.
/// </summary>
public sealed record FilePartData(
    string ArtifactId,
    string Title,
    string MediaType,
    long Size,
    string Sha256,
    FileDisplay Display,
    bool Source,
    FileProvenance Provenance)
{
    private const int MaxSummaryChars = 500;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>The part's <c>DataJson</c>: camelCase, with <see cref="Display"/> as a lowercase word.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>
    /// Reads a part's <c>DataJson</c>. Null for anything that is not a well-formed version 1 file part (text that is not
    /// JSON, a missing field, a display that is not one of the three, an id that is not an <see cref="Artifacts.ArtifactIds"/>
    /// id). It never throws.
    /// </summary>
    public static FilePartData? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var data = JsonSerializer.Deserialize<FilePartData>(json, Options);
            return data is not null && IsWellFormed(data) ? data : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// What the model reads for the part: <c>File: {title}, {size}, {label}</c>, with the label's first letter lower-cased,
    /// cut at 500 characters (never between the halves of a surrogate pair).
    /// </summary>
    public string Summary()
    {
        var label = Provenance.Label;
        if (label.Length > 0)
        {
            label = char.ToLowerInvariant(label[0]) + label[1..];
        }

        var summary = $"File: {Title}, {FileSizes.Text(Size)}, {label}";
        return summary.Length <= MaxSummaryChars ? summary : summary[..TextCuts.End(summary, MaxSummaryChars)];
    }

    private static bool IsWellFormed(FilePartData data) =>
        ArtifactIds.IsValid(data.ArtifactId)
        && Enum.IsDefined(data.Display)
        && data.Size >= 0
        && data.Title is not null && data.MediaType is not null && data.Sha256 is not null
        && data.Provenance is not null && data.Provenance.Class is not null && data.Provenance.By is not null
        && data.Provenance.Label is not null;
}
