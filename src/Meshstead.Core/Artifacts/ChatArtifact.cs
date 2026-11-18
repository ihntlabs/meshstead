using JasperFx.Events;
using Marten.Events.Projections;
using Meshstead.Rooms;

namespace Meshstead.Artifacts;

/// <summary>
/// A file shared into a chat: one per file part (<see cref="TurnPartAdded"/> of kind <see cref="TurnPartKinds.File"/>, version
/// 1), keyed by its artifact id. The file part's fields are copied out of <see cref="DataJson"/>, which is kept verbatim.
/// Its visibility is the result's that carried it. Read only through <see cref="ChatArtifactStore"/>. Written inline with the
/// thread's events, and never changed after: a part is never edited.
/// </summary>
public sealed class ChatArtifact
{
    /// <summary>The part's id, which for a file is its artifact id (<see cref="ArtifactIds"/>).</summary>
    public string Id { get; set; } = "";
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public int Step { get; set; }
    public string? CallId { get; set; }

    /// <summary>
    /// Position in the thread stream of the event that added the part: the chat's order. Not named <c>Version</c>, which
    /// Marten would take as its own and overwrite on a multi-stream document.
    /// </summary>
    public long Seq { get; set; }

    public string Title { get; set; } = "";
    /// <summary>The shared file's own extension (<see cref="ArtifactFileNames"/>), kept for the download's name; null for none, and for a file shared before it was kept.</summary>
    public string? FileExtension { get; set; }
    public string MediaType { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    /// <summary><see cref="FileDisplay"/> as the lowercase word the part's data uses: <c>image</c>, <c>text</c> or <c>download</c>.</summary>
    public string Display { get; set; } = "";
    public bool Source { get; set; }
    public string ProvenanceClass { get; set; } = "";
    public string ProvenanceBy { get; set; } = "";
    public string? ProvenanceTool { get; set; }
    public string Summary { get; set; } = "";
    /// <summary>The part's data exactly as it was stored.</summary>
    public string DataJson { get; set; } = "";
    public string Scope { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<Guid> SharedWith { get; set; } = [];
    public bool GuestVisible { get; set; }
    /// <summary>The part's <see cref="TurnPartAdded.WrittenWithoutGuest"/>: a guest is not shown it unless the org allows it.</summary>
    public bool WrittenWithoutGuest { get; set; }
    public DateTimeOffset At { get; set; }

    /// <summary>
    /// Whether the projection makes a <see cref="ChatArtifact"/> of <paramref name="e"/>: a file part, version 1, with an artifact id,
    /// data <see cref="FilePartData.TryParse"/> accepts, naming that same id, and a display it knows. The hub announces only parts
    /// that pass, so what is sent live and what a reload shows never disagree. (Whether the id is already taken is not asked: that
    /// depends on what was stored before.)
    /// </summary>
    public static bool Accepts(TurnPartAdded e) => ChatArtifactProjection.ReadFile(e) is not null;
}

/// <summary>
/// Inline: one <see cref="ChatArtifact"/> per well-formed file part. A part of another kind or version, one whose data
/// <see cref="FilePartData.TryParse"/> does not accept, one whose id is not an artifact id or is not the id its data names,
/// and a second part with an id already taken all leave things as they are. It never throws, so a bad part never stops
/// the append that carries it.
/// </summary>
public sealed partial class ChatArtifactProjection : MultiStreamProjection<ChatArtifact, string>
{
    // A stored part with no id at all projects nothing, and its append still commits (TurnPartTests pins this).
    public ChatArtifactProjection() => Identity<TurnPartAdded>(e => e.PartId);

    public override ChatArtifact? Evolve(ChatArtifact? snapshot, string id, IEvent e)
    {
        // A part is never edited: the first one with an id is the one kept, whatever thread a later one came from.
        if (snapshot is not null) return snapshot;

        if (e.Data is not TurnPartAdded part || ReadFile(part) is not { } file) return snapshot;
        var (data, display) = file;

        return new ChatArtifact
        {
            Id = part.PartId,
            ThreadId = e.StreamId,
            TurnId = part.TurnId,
            Step = part.Step,
            CallId = part.CallId,
            Seq = e.Version,
            Title = data.Title,
            FileExtension = ArtifactFileNames.Normalize(data.FileExtension),
            MediaType = data.MediaType,
            Size = data.Size,
            Sha256 = data.Sha256,
            Display = display,
            Source = data.Source,
            ProvenanceClass = data.Provenance.Class,
            ProvenanceBy = data.Provenance.By,
            ProvenanceTool = data.Provenance.Tool,
            Summary = part.Summary ?? "",
            DataJson = part.DataJson,
            Scope = part.Scope ?? "",
            Tags = [.. part.Tags ?? []],
            SharedWith = [.. part.SharedWith ?? []],
            GuestVisible = part.GuestVisible,
            WrittenWithoutGuest = part.WrittenWithoutGuest,
            At = part.At,
        };
    }

    internal static (FilePartData Data, string Display)? ReadFile(TurnPartAdded part)
    {
        if (part is not { Kind: TurnPartKinds.File, KindVersion: TurnPartKinds.FileVersion }
            || !ArtifactIds.IsValid(part.PartId)
            || FilePartData.TryParse(part.DataJson) is not { } data
            // The bytes are kept under the data's id: a part naming another one would serve a file that is not its own.
            || data.ArtifactId != part.PartId
            || DisplayWord(data.Display) is not { } display)
            return null;
        return (data, display);
    }

    // Spelled out, so renaming an enum member can never change what is stored. TryParse accepts only these three; anything
    // else would project nothing rather than throw.
    private static string? DisplayWord(FileDisplay display) => display switch
    {
        FileDisplay.Image => "image",
        FileDisplay.Text => "text",
        FileDisplay.Download => "download",
        _ => null,
    };
}
