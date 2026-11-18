namespace Meshstead.Turns;

/// <summary>
/// How much of one tool result the prompt may take, as a share of the model's window: a quarter of it, counted as
/// <see cref="CompactionPolicy.Estimate"/> counts (4 characters a token), which is the window's token count in characters. A result may
/// not be cut shorter than <see cref="Floor"/>, so a tiny or misreported window does not make every result useless. The ceiling is
/// the tools module's own cap (<c>ToolSettings.MaxResultChars</c>), applied there: the smaller of the two wins.
/// </summary>
public static class ResultCap
{
    /// <summary>About 1,000 tokens: the least a result is ever cut to.</summary>
    public const int Floor = 4_000;

    /// <summary>A quarter of <paramref name="windowTokens"/>, at 4 characters a token, but at least <see cref="Floor"/>.</summary>
    public static int For(long windowTokens)
    {
        var quarterInTokens = windowTokens / 4;
        return (int)Math.Clamp(quarterInTokens * 4, Floor, int.MaxValue);
    }
}
