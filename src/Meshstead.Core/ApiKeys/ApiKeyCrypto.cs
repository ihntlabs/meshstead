using System.Security.Cryptography;
using System.Text;

namespace Meshstead.ApiKeys;

/// <summary>
/// Pure cryptographic helpers for generating, hashing, and constant-time verifying personal API keys.
/// </summary>
public static class ApiKeyCrypto
{
    public const string Prefix = "msk_";
    private const int KeyRandomBytes = 32;
    private const int DisplayPrefixLength = 12;

    public static (string RawKey, string KeyPrefix, string KeyHash) Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(KeyRandomBytes);
        var token = Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var rawKey = Prefix + token;
        var keyPrefix = rawKey.Length <= DisplayPrefixLength ? rawKey : rawKey[..DisplayPrefixLength];
        var keyHash = Hash(rawKey);
        return (rawKey, keyPrefix, keyHash);
    }

    public static string Hash(string rawKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawKey);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        return Convert.ToHexStringLower(digest);
    }

    public static bool LooksLikeApiKey(string? token) =>
        !string.IsNullOrWhiteSpace(token)
        && token.StartsWith(Prefix, StringComparison.Ordinal)
        && token.Length > Prefix.Length;

    public static bool Verify(string rawKey, string expectedHash)
    {
        if (string.IsNullOrEmpty(rawKey) || string.IsNullOrEmpty(expectedHash))
            return false;

        var actualHash = Hash(rawKey);
        var actualBytes = Encoding.UTF8.GetBytes(actualHash);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHash);
        return actualBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }
}
