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
/// <see cref="FileExtension"/> is the one thing kept of the shared file's own name (<see cref="ArtifactFileNames"/>): lower-case, no dot,
/// null for a file with none and for a part stored before it was kept, which has no such field.
/// </summary>
public sealed record FilePartData(
    string ArtifactId,
    string Title,
    string MediaType,
    long Size,
    string Sha256,
    FileDisplay Display,
    bool Source,
    FileProvenance Provenance,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileExtension = null)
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

    // TryParse is the gate between stored data and what is served, so a part is accepted only as a sniff could have made
    // it: a media type MediaSniffer emits, shown the way MediaSniffer would show it.
    private static bool IsWellFormed(FilePartData data) =>
        ArtifactIds.IsValid(data.ArtifactId)
        && data.Title is { Length: > 0 and <= ArtifactTitles.MaxLength }
        && data.Size >= 0
        && IsSha256(data.Sha256)
        && IsShownAsSniffed(data)
        && data.Provenance is { Class: not null, By: not null, Label: not null };

    private static bool IsShownAsSniffed(FilePartData data) => data.MediaType switch
    {
        "image/png" or "image/jpeg" or "image/gif" or "image/webp" => data.Display is FileDisplay.Image or FileDisplay.Download && !data.Source,
        "text/plain" => data.Display == FileDisplay.Text,
        "application/json" => data.Display == FileDisplay.Text && !data.Source,
        "application/octet-stream" => data.Display == FileDisplay.Download && !data.Source,
        _ => false,
    };

    private static bool IsSha256(string? hash) =>
        hash is { Length: 64 } && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
