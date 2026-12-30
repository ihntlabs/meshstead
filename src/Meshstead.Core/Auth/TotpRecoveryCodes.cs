using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Auth;

/// <summary>
/// Generates, normalizes, hashes, and verifies single-use TOTP recovery codes.
/// Each code has 10 chars from the 32-character Crockford alphabet (50 bits of CSPRNG entropy,
/// formatted as <c>XXXXX-XXXXX</c>) hashed with a unique 16-byte salt and 30,000 PBKDF2-HMAC-SHA256 iterations.
/// </summary>
public static class TotpRecoveryCodes
{
    public const int CodeCount = 10;
    public const int RawCodeLength = 10;
    public const int SaltByteLength = 16;
    public const int HashByteLength = 32;
    public const int Pbkdf2Iterations = 30_000;
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static bool TryNormalize(string? input, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            normalized = "";
            return false;
        }

        var trimmed = input.AsSpan().Trim();
        Span<char> chars = stackalloc char[RawCodeLength];
        int count = 0;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '-' || c == ' ')
            {
                continue;
            }

            char upper = char.ToUpperInvariant(c);
            if (!Alphabet.Contains(upper) || count >= RawCodeLength)
            {
                normalized = "";
                return false;
            }

            chars[count++] = upper;
        }

        if (count != RawCodeLength)
        {
            normalized = "";
            return false;
        }

        normalized = new string(chars);
        return true;
    }

    public static bool IsRecoveryCodeShape(string? input) => TryNormalize(input, out _);

    public static (List<string> DisplayCodes, List<TotpRecoveryCodeHash> Hashes) GenerateSet(int count = CodeCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        var displayCodes = new List<string>(count);
        var hashes = new List<TotpRecoveryCodeHash>(count);
        var seen = new HashSet<string>(count, StringComparer.Ordinal);
        Span<char> rawChars = stackalloc char[RawCodeLength];
        Span<byte> rawBytes = stackalloc byte[RawCodeLength];

        while (displayCodes.Count < count)
        {
            RandomNumberGenerator.GetItems(Alphabet, rawChars);
            var raw = new string(rawChars);
            if (!seen.Add(raw))
            {
                continue;
            }

            var display = $"{raw[..5]}-{raw[5..]}";
            Encoding.UTF8.GetBytes(rawChars, rawBytes);
            displayCodes.Add(display);
            hashes.Add(HashBytes(rawBytes));
        }

        CryptographicOperations.ZeroMemory(rawBytes);
        return (displayCodes, hashes);
    }

    public static TotpRecoveryCodeHash HashCode(string code)
    {
        if (!TryNormalize(code, out var normalized))
        {
            throw new ArgumentException("Recovery code must be 10 characters from the Crockford alphabet.", nameof(code));
        }

        Span<byte> rawBytes = stackalloc byte[RawCodeLength];
        try
        {
            Encoding.UTF8.GetBytes(normalized, rawBytes);
            return HashBytes(rawBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawBytes);
        }
    }

    /// <summary>
    /// Compares <paramref name="candidate"/> against every stored hash in constant time without early exit.
    /// Malformed or null stored entries run a dummy PBKDF2 derivation against a zero salt and are treated
    /// as non-matches so verification never throws <see cref="FormatException"/> or <see cref="ArgumentException"/>.
    /// </summary>
    public static bool TryMatch(IReadOnlyList<TotpRecoveryCodeHash>? stored, string? candidate, out int matchedIndex)
    {
        matchedIndex = -1;

        if (stored is null || stored.Count == 0 || !TryNormalize(candidate, out var normalized))
        {
            return false;
        }

        Span<byte> candidateBytes = stackalloc byte[RawCodeLength];
        Span<byte> salt = stackalloc byte[SaltByteLength];
        Span<byte> expectedHash = stackalloc byte[HashByteLength];
        Span<byte> computedHash = stackalloc byte[HashByteLength];
        Span<byte> zeroSalt = stackalloc byte[SaltByteLength];
        zeroSalt.Clear();

        try
        {
            Encoding.UTF8.GetBytes(normalized, candidateBytes);

            for (int i = 0; i < stored.Count; i++)
            {
                var entry = stored[i];
                bool validRow = entry is not null
                    && !string.IsNullOrEmpty(entry.SaltBase64)
                    && !string.IsNullOrEmpty(entry.HashBase64)
                    && Convert.TryFromBase64String(entry.SaltBase64, salt, out int saltLength)
                    && saltLength == SaltByteLength
                    && Convert.TryFromBase64String(entry.HashBase64, expectedHash, out int hashLength)
                    && hashLength == HashByteLength;

                if (validRow)
                {
                    Rfc2898DeriveBytes.Pbkdf2(candidateBytes, salt, computedHash, Pbkdf2Iterations, HashAlgorithmName.SHA256);
                    bool isMatch = CryptographicOperations.FixedTimeEquals(computedHash, expectedHash);
                    if (isMatch && matchedIndex < 0)
                    {
                        matchedIndex = i;
                    }
                }
                else
                {
                    Rfc2898DeriveBytes.Pbkdf2(candidateBytes, zeroSalt, computedHash, Pbkdf2Iterations, HashAlgorithmName.SHA256);
                }
            }

            return matchedIndex >= 0;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidateBytes);
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(computedHash);
        }
    }

    private static TotpRecoveryCodeHash HashBytes(ReadOnlySpan<byte> rawBytes)
    {
        Span<byte> salt = stackalloc byte[SaltByteLength];
        Span<byte> hash = stackalloc byte[HashByteLength];
        try
        {
            RandomNumberGenerator.Fill(salt);
            Rfc2898DeriveBytes.Pbkdf2(rawBytes, salt, hash, Pbkdf2Iterations, HashAlgorithmName.SHA256);
            return new TotpRecoveryCodeHash
            {
                SaltBase64 = Convert.ToBase64String(salt),
                HashBase64 = Convert.ToBase64String(hash),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(hash);
        }
    }
}
