namespace Meshstead.Tools;

/// <summary>Limits for tool results. One per app; tests change it in place.</summary>
public sealed class ToolSettings
{
    /// <summary>A result longer than this is cut, and the cut is said at its end.</summary>
    public int MaxResultChars { get; set; } = 16_000;
}
