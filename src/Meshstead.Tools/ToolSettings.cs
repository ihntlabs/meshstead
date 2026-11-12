namespace Meshstead.Tools;

/// <summary>Limits for tool results. One per app; tests change it in place.</summary>
public sealed class ToolSettings
{
    /// <summary>A result longer than this is cut, and the cut is said at its end.</summary>
    public int MaxResultChars { get; set; } = 16_000;

    /// <summary>
    /// A result cut at <see cref="MaxResultChars"/> is kept whole as an <see cref="Artifact"/>, up to this many characters.
    /// </summary>
    public int MaxArtifactChars { get; set; } = 1_000_000;
}
