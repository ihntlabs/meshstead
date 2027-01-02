using Meshstead.Tools;

namespace Meshstead.Rooms;

public static class ThreadBranchNaming
{
    public const string BranchSuffix = " (branch)";
    public const string DefaultBranchedTitle = "Branched conversation";

    public static string DefaultTitleFor(string? sourceTitle, int maxLength = 200)
    {
        if (maxLength <= 0) return "";
        var trimmed = sourceTitle?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)
            || string.Equals(trimmed, "New conversation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, BranchSuffix.TrimStart(), StringComparison.OrdinalIgnoreCase))
            return ClipSafe(DefaultBranchedTitle, maxLength);

        var baseTitle = trimmed.EndsWith(BranchSuffix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^BranchSuffix.Length].TrimEnd()
            : trimmed;
        if (string.IsNullOrWhiteSpace(baseTitle))
            return ClipSafe(DefaultBranchedTitle, maxLength);

        if (BranchSuffix.Length >= maxLength)
            return ClipSafe(BranchSuffix.TrimStart(), maxLength);

        var clippedBase = ClipSafe(baseTitle, maxLength - BranchSuffix.Length).TrimEnd();
        return clippedBase + BranchSuffix;
    }

    private static string ClipSafe(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length == 0) return "";
        if (text.Length <= maxChars) return text;
        var end = TextCuts.End(text, maxChars);
        return end <= 0 ? "" : text[..end];
    }
}
