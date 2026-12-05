namespace Meshstead.Channels.Slack;

/// <summary>Validates Slack Bot token (xoxb-...) and App-Level token (xapp-...) formats.</summary>
public static class SlackTokenPolicy
{
    public const int MinLength = 20;
    public const int MaxLength = 256;

    public static bool TryNormalizeBotToken(string? raw, out string token, out string? error) =>
        TryNormalize(raw, "xoxb-", "Slack bot token", "Slack bot token must start with 'xoxb-' from OAuth & Permissions.", out token, out error);

    public static bool TryNormalizeAppToken(string? raw, out string token, out string? error) =>
        TryNormalize(raw, "xapp-", "Slack app-level token", "Slack app-level token must start with 'xapp-' from Basic Information -> App-Level Tokens.", out token, out error);

    private static bool TryNormalize(
        string? raw,
        string prefix,
        string label,
        string prefixError,
        out string token,
        out string? error)
    {
        token = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"{label} is required.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..].Trim();

        if (trimmed.Length < MinLength || trimmed.Length > MaxLength)
        {
            error = $"{label} must be {MinLength} to {MaxLength} characters.";
            return false;
        }

        if (!trimmed.All(c => c is > ' ' and < '\u007f'))
        {
            error = $"{label} may contain only printable ASCII characters with no spaces.";
            return false;
        }

        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
        {
            error = prefixError;
            return false;
        }

        token = trimmed;
        error = null;
        return true;
    }
}
