namespace Meshstead.Tools;

/// <summary>Limits for tool results. One per app; tests change it in place.</summary>
public sealed class ToolSettings
{
    /// <summary>
    /// A result longer than this is cut, and the cut is said at its end. 64,000 characters, about 16,000 tokens by the 4-characters-a-token
    /// estimate compaction uses (code, JSON and CJK text run more tokens per character): the old 16,000 cut most pages and logs and cost an
    /// <c>artifact_read</c> step each time. This is the ceiling. It is a property only so tests can lower it; nothing reads it from
    /// configuration. A turn may send a smaller cap for the model's window (<c>ExecuteTool.MaxResultChars</c>), never a larger one. The
    /// whole result is still kept up to <see cref="MaxArtifactChars"/>.
    /// </summary>
    public int MaxResultChars { get; set; } = 64_000;

    /// <summary>
    /// A result cut at <see cref="MaxResultChars"/> is kept whole as an <see cref="Artifact"/>, up to this many characters.
    /// </summary>
    public int MaxArtifactChars { get; set; } = 1_000_000;
}
