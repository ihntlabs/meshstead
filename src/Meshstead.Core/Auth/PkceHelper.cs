using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Auth;

/// <summary>PKCE (RFC 7636) S256 verifier, challenge, and URL-safe random token helpers.</summary>
public static class PkceHelper
{
    /// <summary>Generates a cryptographically random URL-safe token (43 chars for 32 bytes).</summary>
    public static string GenerateToken(int byteLength = 32) =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(byteLength));

    /// <summary>Generates a PKCE code_verifier (43-128 chars, unreserved characters).</summary>
    public static string GenerateCodeVerifier() => GenerateToken(32);

    /// <summary>Computes the S256 code_challenge for a code_verifier: BASE64URL(SHA256(ASCII(verifier))).</summary>
    public static string ComputeS256Challenge(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrEmpty(codeVerifier);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static byte[] Base64UrlDecode(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
