using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Meshstead.Channels;

/// <summary>
/// Generates, normalizes, hashes, and parses 12-character one-time channel link codes
/// (<c>XXXX-XXXX-XXXX</c>, unambiguous Base32 without 0/1/I/L/O/U). Raw codes are never persisted.
/// </summary>
public static partial class ChannelLinkCodeFormat
{
    public const string Alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
    public const int CodeLength = 12;

    public static (string DisplayCode, string Token, string Hash) Generate()
    {
        Span<char> chars = stackalloc char[CodeLength];
        for (var i = 0; i < CodeLength; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];

        var token = new string(chars);
        var display = $"{token[..4]}-{token[4..8]}-{token[8..]}";
        var hash = Hash(token);
        return (display, token, hash);
    }

    public static bool TryNormalize(string? input, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(input)) return false;

        Span<char> buffer = stackalloc char[CodeLength];
        var len = 0;
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            if (len >= CodeLength) return false;
            var upper = char.ToUpperInvariant(ch);
            if (!Alphabet.Contains(upper)) return false;
            buffer[len++] = upper;
        }

        if (len != CodeLength) return false;
        normalized = new string(buffer);
        return true;
    }

    public static string Hash(string normalized) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

    public static bool TryExtractCommandCode(string text, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var match = CommandCodeRegex().Match(text);
        return match.Success && TryNormalize(match.Groups[1].Value, out normalized);
    }

    public static bool TryExtractBareCode(string text, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        return TryNormalize(text.Trim(), out normalized);
    }

    [GeneratedRegex(@"^\s*/(?:start|link)(?:@[A-Za-z0-9_]+)?\s+([A-Za-z0-9-]+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex CommandCodeRegex();
}
