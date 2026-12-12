using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Devices;

/// <summary>
/// Cryptographic helpers for <c>meshstead-node</c> device tokens (<c>msn_...</c>) and
/// one-time Settings-initiated pairing codes (<c>MSN-XXXX-YYYY</c>, unambiguous Base32).
/// Raw tokens and pairing codes are never persisted — only SHA-256 hashes are stored.
/// </summary>
public static class NodeCrypto
{
    public const string TokenPrefix = "msn_";
    public const string PairingCodePrefix = "MSN-";
    private const int TokenRandomBytes = 32;
    private const int DisplayPrefixLength = 12;

    // Unambiguous Base32 alphabet (no 0/1/I/L/O/U), matching ChannelLinkCodeFormat.
    public const string PairingAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
    public const int PairingBodyLength = 8; // MSN-XXXX-YYYY (40 bits entropy + 5-min TTL + IP rate limit)

    public static (string RawToken, string DisplayPrefix, string TokenHash) GenerateDeviceToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(TokenRandomBytes);
        var body = Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var raw = TokenPrefix + body;
        var prefix = raw.Length <= DisplayPrefixLength ? raw : raw[..DisplayPrefixLength];
        return (raw, prefix, Hash(raw));
    }

    public static bool LooksLikeNodeToken(string? token) =>
        !string.IsNullOrWhiteSpace(token)
        && token.StartsWith(TokenPrefix, StringComparison.Ordinal)
        && token.Length >= TokenPrefix.Length + 32;

    public static (string DisplayCode, string Normalized, string CodeHash) GeneratePairingCode()
    {
        Span<char> chars = stackalloc char[PairingBodyLength];
        for (var i = 0; i < PairingBodyLength; i++)
            chars[i] = PairingAlphabet[RandomNumberGenerator.GetInt32(PairingAlphabet.Length)];

        var body = new string(chars);
        var display = $"{PairingCodePrefix}{body[..4]}-{body[4..]}";
        var normalized = "MSN" + body;
        return (display, normalized, Hash(normalized));
    }

    public static bool TryNormalizePairingCode(string? input, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(input)) return false;

        var trimmed = input.Trim();
        if (trimmed.StartsWith("MSN", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..];

        Span<char> buffer = stackalloc char[PairingBodyLength];
        var len = 0;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            if (len >= PairingBodyLength) return false;
            var upper = char.ToUpperInvariant(ch);
            if (!PairingAlphabet.Contains(upper)) return false;
            buffer[len++] = upper;
        }

        if (len != PairingBodyLength) return false;
        normalized = "MSN" + new string(buffer);
        return true;
    }

    public static string Hash(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(digest);
    }

    public static bool Verify(string raw, string expectedHash)
    {
        if (string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(expectedHash))
            return false;

        var actualBytes = Encoding.UTF8.GetBytes(Hash(raw));
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHash);
        return actualBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    public static string ToSlug(string? name, Guid deviceId)
    {
        var sb = new StringBuilder();
        var prevDash = false;
        foreach (var ch in (name ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
            if (sb.Length >= 32) break;
        }
        var slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? deviceId.ToString("N")[..8] : slug;
    }
}
