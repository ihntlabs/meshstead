namespace Meshstead.Channels.Telegram;

/// <summary>Validates Telegram Bot API token format (<c>&lt;digits&gt;:&lt;secret&gt;</c>).</summary>
public static class TelegramTokenPolicy
{
    public const int MinLength = 20;
    public const int MaxLength = 256;

    public static bool TryNormalize(string? raw, out string token, out string? error)
    {
        token = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Telegram bot token is required.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length < MinLength || trimmed.Length > MaxLength)
        {
            error = $"Telegram bot token must be {MinLength} to {MaxLength} characters.";
            return false;
        }

        if (!trimmed.All(c => c is > ' ' and < '\u007f'))
        {
            error = "Telegram bot token may contain only printable ASCII characters with no spaces.";
            return false;
        }

        var colon = trimmed.IndexOf(':');
        if (colon <= 0 || colon == trimmed.Length - 1)
        {
            error = "Telegram bot token must look like 123456789:ABCdef... from @BotFather.";
            return false;
        }

        var botDigits = trimmed[..colon];
        if (!botDigits.All(char.IsAsciiDigit))
        {
            error = "Telegram bot token must start with numeric bot digits before ':'.";
            return false;
        }

        token = trimmed;
        error = null;
        return true;
    }
}
