namespace Meshstead.Channels.Discord;

/// <summary>Validates Discord Bot token format (three base64url dot-separated segments).</summary>
public static class DiscordTokenPolicy
{
    public const int MinLength = 50;
    public const int MaxLength = 256;

    public static bool TryNormalize(string? raw, out string token, out string? error)
    {
        token = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Discord bot token is required.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[4..].Trim();

        if (trimmed.Length < MinLength || trimmed.Length > MaxLength)
        {
            error = $"Discord bot token must be {MinLength} to {MaxLength} characters.";
            return false;
        }

        if (!trimmed.All(c => c is > ' ' and < '\u007f'))
        {
            error = "Discord bot token may contain only printable ASCII characters with no spaces.";
            return false;
        }

        var parts = trimmed.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
        {
            error = "Discord bot token must have three dot-separated segments from the Discord Developer Portal.";
            return false;
        }

        token = trimmed;
        error = null;
        return true;
    }
}
