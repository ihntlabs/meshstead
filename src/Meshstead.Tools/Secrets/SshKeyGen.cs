using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Secrets;

/// <summary>
/// Generates ECDSA P-256 (<c>ecdsa-sha2-nistp256</c>) SSH keypairs using .NET's built-in cryptography,
/// validates pasted private keys, and extracts non-trivial inner lines for secret scrubbing.
/// </summary>
public static class SshKeyGen
{
    private const string KeyType = "ecdsa-sha2-nistp256";
    private const string CurveName = "nistp256";
    private const int CoordinateBytes = 32;

    /// <summary>
    /// Generates a fresh ECDSA P-256 keypair returning OpenSSH-compatible SEC1 PEM private key material
    /// and an <c>authorized_keys</c>-ready OpenSSH public key line.
    /// </summary>
    public static (string PrivateKeyPem, string PublicKeyLine) GenerateP256(string? comment = null)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = ecdsa.ExportECPrivateKeyPem().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') + "\n";

        var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
        var qx = PadCoordinate(parameters.Q.X!);
        var qy = PadCoordinate(parameters.Q.Y!);
        var ecPoint = new byte[1 + CoordinateBytes * 2];
        ecPoint[0] = 0x04; // uncompressed EC point
        Buffer.BlockCopy(qx, 0, ecPoint, 1, CoordinateBytes);
        Buffer.BlockCopy(qy, 0, ecPoint, 1 + CoordinateBytes, CoordinateBytes);

        using var ms = new MemoryStream();
        WriteSshString(ms, Encoding.ASCII.GetBytes(KeyType));
        WriteSshString(ms, Encoding.ASCII.GetBytes(CurveName));
        WriteSshString(ms, ecPoint);

        var pubBase64 = Convert.ToBase64String(ms.ToArray());
        var cleanComment = string.IsNullOrWhiteSpace(comment) ? "" : " " + comment.Trim();
        var publicKeyLine = $"{KeyType} {pubBase64}{cleanComment}";
        return (privateKeyPem, publicKeyLine);
    }

    /// <summary>
    /// Validates and canonicalizes a pasted PEM/OpenSSH private key (rejecting public keys and malformed text).
    /// </summary>
    public static bool TryValidatePrivateKey(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Paste an SSH private key or click Generate SSH key.";
            return false;
        }

        var clean = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (clean.StartsWith("ssh-", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("ecdsa-sha2-", StringComparison.OrdinalIgnoreCase))
        {
            error = "That looks like an SSH public key. Paste the private key (-----BEGIN ... PRIVATE KEY-----), or generate a new keypair here.";
            return false;
        }

        if (!clean.Contains("-----BEGIN ", StringComparison.Ordinal)
            || !clean.Contains("PRIVATE KEY-----", StringComparison.Ordinal)
            || !clean.Contains("-----END ", StringComparison.Ordinal))
        {
            error = "SSH key must be a PEM or OpenSSH private key (-----BEGIN ... PRIVATE KEY-----).";
            return false;
        }

        normalized = clean + "\n";
        return true;
    }

    /// <summary>
    /// Extracts the full private key and non-header inner lines (>= 16 chars) so stdout/stderr scrubbing catches partial leaks too.
    /// </summary>
    public static IEnumerable<string> ScrubFragments(string privateKey)
    {
        if (string.IsNullOrEmpty(privateKey)) yield break;
        yield return privateKey;
        var normalized = privateKey.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!string.Equals(normalized, privateKey, StringComparison.Ordinal))
            yield return normalized;
        var trimmed = normalized.TrimEnd('\n');
        if (!string.Equals(trimmed, normalized, StringComparison.Ordinal))
            yield return trimmed;

        foreach (var line in normalized.Split('\n'))
        {
            var t = line.Trim();
            if (t.Length < 16 || t.StartsWith("-----BEGIN ", StringComparison.Ordinal) || t.StartsWith("-----END ", StringComparison.Ordinal))
                continue;
            yield return t;
        }
    }

    private static byte[] PadCoordinate(byte[] coord)
    {
        if (coord.Length == CoordinateBytes) return coord;
        var padded = new byte[CoordinateBytes];
        if (coord.Length < CoordinateBytes)
        {
            Buffer.BlockCopy(coord, 0, padded, CoordinateBytes - coord.Length, coord.Length);
        }
        else
        {
            Buffer.BlockCopy(coord, coord.Length - CoordinateBytes, padded, 0, CoordinateBytes);
        }
        return padded;
    }

    private static void WriteSshString(Stream s, byte[] bytes)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)bytes.Length);
        s.Write(len);
        s.Write(bytes);
    }
}
