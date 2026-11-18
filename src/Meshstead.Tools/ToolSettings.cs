namespace Meshstead.Tools;

/// <summary>Limits for tool results. One per app; tests change it in place.</summary>
public sealed class ToolSettings
{
    /// <summary>
    /// A result longer than this is cut, and the cut is said at its end. 64,000 characters (about 16,000 tokens): the old 16,000 cut most pages
    /// and logs and cost an <c>artifact_read</c> step each time. The cap is a constant, not read from configuration, so it is also the
    /// bound; the whole result is still kept up to <see cref="MaxArtifactChars"/>.
    /// </summary>
    public int MaxResultChars { get; set; } = 64_000;

    /// <summary>
    /// A result cut at <see cref="MaxResultChars"/> is kept whole as an <see cref="Artifact"/>, up to this many characters.
    /// </summary>
    public int MaxArtifactChars { get; set; } = 1_000_000;
}
