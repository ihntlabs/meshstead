namespace Meshstead.Tools;

/// <summary>
/// Something kept whole that is too long to put in a prompt: for now, a tool result cut at
/// <see cref="ToolSettings.MaxResultChars"/>. The model reads it in pages with <c>artifact_read</c>. Who may read it
/// follows from <see cref="Scope"/>, <see cref="Tags"/>, <see cref="SharedWith"/> and <see cref="GuestVisible"/>: the
/// visibility of the result it was cut from, as that result was finally answered. The text lives in the document, so a
/// backup (and dropping the database) covers it. Read only through <see cref="ArtifactStore"/>.
/// </summary>
public sealed class Artifact
{
    /// <summary>The <see cref="Kind"/> of a tool result kept whole.</summary>
    public const string ToolResult = "tool-result";

    /// <summary>The <see cref="Kind"/> of a job's check output, kept for the turn that reads it (<c>job_check</c>).</summary>
    public const string CheckOutput = "job-check";

    /// <summary>For a tool result, <see cref="ToolRun.IdFor"/> its turn and call: a call run again keeps the same artifact.</summary>
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public string Kind { get; set; } = ToolResult;

    /// <summary>What it is, for people: for a tool result, the tool's name.</summary>
    public string Name { get; set; } = "";

    /// <summary>In the canonical text form of a <see cref="Meshstead.Scope"/>. One that can't be read is visible to nobody.</summary>
    public string Scope { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public List<Guid> SharedWith { get; set; } = [];
    public bool GuestVisible { get; set; }

    /// <summary>The text kept: at most <see cref="ToolSettings.MaxArtifactChars"/> characters.</summary>
    public string Text { get; set; } = "";

    /// <summary>How long the whole result was. More than <see cref="Text"/>'s length when it was <see cref="Cut"/>.</summary>
    public int Length { get; set; }

    /// <summary>The result was longer than <see cref="ToolSettings.MaxArtifactChars"/>, and only its start was kept.</summary>
    public bool Cut { get; set; }

    public Guid CreatedInTurn { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
