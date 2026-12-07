using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Secrets;

/// <summary>
/// Generates Ed25519 (<c>ssh-ed25519</c>) and ECDSA P-256 (<c>ecdsa-sha2-nistp256</c>) SSH keypairs,
/// validates pasted private keys (rejecting passphrase-protected keys), extracts public keys, and extracts
/// non-trivial inner lines for secret scrubbing.
/// </summary>
public static class SshKeyGen
{
    private const string KeyType = "ecdsa-sha2-nistp256";
    private const string CurveName = "nistp256";
    private const string Ed25519KeyType = "ssh-ed25519";
    private const string OpenSshBegin = "-----BEGIN OPENSSH PRIVATE KEY-----";
    private const string OpenSshEnd = "-----END OPENSSH PRIVATE KEY-----";
    private const string PassphraseRejectedError =
        "Passphrase-protected SSH keys cannot be used in non-interactive commands. Remove the passphrase or click Generate SSH key.";
    private const int CoordinateBytes = 32;

    private static readonly BigInteger EdP = (BigInteger.One << 255) - 19;
    private static readonly BigInteger EdD = Mod(-121665 * ModInverse(121666, EdP), EdP);
    private static readonly BigInteger Ed2D = Mod(2 * EdD, EdP);
    private static readonly BigInteger EdBx = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202");
    private static readonly BigInteger EdBy = BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960");

    /// <summary>
    /// Generates a fresh Ed25519 keypair returning an unencrypted OpenSSH v1 private key
    /// and an <c>authorized_keys</c>-ready OpenSSH public key line.
    /// </summary>
    public static (string PrivateKeyPem, string PublicKeyLine) GenerateEd25519(string? comment = null)
    {
        Span<byte> seed = stackalloc byte[32];
        RandomNumberGenerator.Fill(seed);
        return GenerateEd25519FromSeed(seed, comment);
    }

    internal static (string PrivateKeyPem, string PublicKeyLine) GenerateEd25519FromSeed(ReadOnlySpan<byte> seed, string? comment = null)
    {
        if (seed.Length != 32)
            throw new ArgumentException("Ed25519 seed must be 32 bytes.", nameof(seed));

        var pub = DeriveEd25519PublicKey(seed);
        var cleanComment = string.IsNullOrWhiteSpace(comment) ? "" : comment.Trim();

        using var pubStream = new MemoryStream();
        WriteSshString(pubStream, Encoding.ASCII.GetBytes(Ed25519KeyType));
        WriteSshString(pubStream, pub);
        var pubBlob = pubStream.ToArray();
        var publicKeyLine = string.IsNullOrEmpty(cleanComment)
            ? $"{Ed25519KeyType} {Convert.ToBase64String(pubBlob)}"
            : $"{Ed25519KeyType} {Convert.ToBase64String(pubBlob)} {cleanComment}";

        // OpenSSH private key v1 format (PROTOCOL.key)
        using var privSection = new MemoryStream();
        var checkInt = RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue);
        Span<byte> checkBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(checkBytes, checkInt);
        privSection.Write(checkBytes);
        privSection.Write(checkBytes);
        WriteSshString(privSection, Encoding.ASCII.GetBytes(Ed25519KeyType));
        WriteSshString(privSection, pub);
        var seedAndPub = new byte[64];
        seed.CopyTo(seedAndPub.AsSpan(0, 32));
        Buffer.BlockCopy(pub, 0, seedAndPub, 32, 32);
        WriteSshString(privSection, seedAndPub);
        WriteSshString(privSection, Encoding.UTF8.GetBytes(cleanComment));
        byte pad = 1;
        while (privSection.Length % 8 != 0)
            privSection.WriteByte(pad++);

        using var keyStream = new MemoryStream();
        keyStream.Write("openssh-key-v1\0"u8);
        WriteSshString(keyStream, "none"u8); // ciphername
        WriteSshString(keyStream, "none"u8); // kdfname
        WriteSshString(keyStream, ReadOnlySpan<byte>.Empty); // kdfoptions
        Span<byte> nkeys = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(nkeys, 1);
        keyStream.Write(nkeys);
        WriteSshString(keyStream, pubBlob);
        WriteSshString(keyStream, privSection.ToArray());

        var b64 = Convert.ToBase64String(keyStream.ToArray());
        var sb = new StringBuilder();
        sb.Append(OpenSshBegin).Append('\n');
        for (var i = 0; i < b64.Length; i += 70)
        {
            var len = Math.Min(70, b64.Length - i);
            sb.Append(b64, i, len).Append('\n');
        }
        sb.Append(OpenSshEnd).Append('\n');
        return (sb.ToString(), publicKeyLine);
    }

    internal static byte[] DeriveEd25519PublicKey(ReadOnlySpan<byte> seed)
    {
        var hash = SHA512.HashData(seed);
        hash[0] &= 248;
        hash[31] &= 127;
        hash[31] |= 64;
        var scalar = new BigInteger(hash.AsSpan(0, 32), isUnsigned: true, isBigEndian: false);
        var point = ScalarMultBase(scalar);
        return EncodeEdPoint(point);
    }

    private readonly record struct EdPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    private static EdPoint ScalarMultBase(BigInteger scalar)
    {
        var q = new EdPoint(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
        var p = new EdPoint(EdBx, EdBy, BigInteger.One, Mod(EdBx * EdBy, EdP));
        while (scalar > BigInteger.Zero)
        {
            if (!scalar.IsEven)
                q = AddEdPoints(q, p);
            p = AddEdPoints(p, p);
            scalar >>= 1;
        }
        return q;
    }

    private static EdPoint AddEdPoints(in EdPoint p1, in EdPoint p2)
    {
        var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X), EdP);
        var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X), EdP);
        var c = Mod(p1.T * Ed2D * p2.T, EdP);
        var d = Mod(2 * p1.Z * p2.Z, EdP);
        var e = Mod(b - a, EdP);
        var f = Mod(d - c, EdP);
        var g = Mod(d + c, EdP);
        var h = Mod(b + a, EdP);
        return new EdPoint(
            Mod(e * f, EdP),
            Mod(g * h, EdP),
            Mod(f * g, EdP),
            Mod(e * h, EdP));
    }

    private static byte[] EncodeEdPoint(in EdPoint point)
    {
        var zInv = BigInteger.ModPow(point.Z, EdP - 2, EdP);
        var x = Mod(point.X * zInv, EdP);
        var y = Mod(point.Y * zInv, EdP);
        var encoded = new byte[32];
        var yBytes = y.ToByteArray(isUnsigned: true, isBigEndian: false);
        Buffer.BlockCopy(yBytes, 0, encoded, 0, Math.Min(32, yBytes.Length));
        if (!x.IsEven)
            encoded[31] |= 0x80;
        return encoded;
    }

    private static BigInteger Mod(BigInteger v, BigInteger m)
    {
        var r = v % m;
        return r.Sign < 0 ? r + m : r;
    }

    private static BigInteger ModInverse(BigInteger a, BigInteger m) =>
        BigInteger.ModPow(Mod(a, m), m - 2, m);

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

        if (clean.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal)
            || clean.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.OrdinalIgnoreCase)
            || clean.Contains("DEK-Info:", StringComparison.OrdinalIgnoreCase))
        {
            error = PassphraseRejectedError;
            return false;
        }

        if (clean.Contains(OpenSshBegin, StringComparison.Ordinal))
        {
            if (!TryReadOpenSshHeader(clean, out var cipherName, out _))
            {
                error = "Could not parse OpenSSH private key.";
                return false;
            }
            if (!string.Equals(cipherName, "none", StringComparison.Ordinal))
            {
                error = PassphraseRejectedError;
                return false;
            }
        }

        normalized = clean + "\n";
        return true;
    }

    /// <summary>
    /// Extracts an <c>authorized_keys</c>-ready public key line from an unencrypted OpenSSH v1 private key when possible.
    /// </summary>
    public static bool TryExtractPublicKey(string? privateKey, out string? publicKeyLine)
    {
        publicKeyLine = null;
        if (string.IsNullOrWhiteSpace(privateKey)) return false;
        if (!TryReadOpenSshHeader(privateKey, out _, out var pubBlob) || pubBlob is null)
            return false;
        var offset = 0;
        if (!TryReadSshString(pubBlob, ref offset, out var algBytes))
            return false;
        var alg = Encoding.ASCII.GetString(algBytes);
        if (string.IsNullOrWhiteSpace(alg)) return false;
        publicKeyLine = $"{alg} {Convert.ToBase64String(pubBlob)}";
        return true;
    }

    private static bool TryReadOpenSshHeader(string armored, out string? cipherName, out byte[]? firstPubKeyBlob)
    {
        cipherName = null;
        firstPubKeyBlob = null;
        var start = armored.IndexOf(OpenSshBegin, StringComparison.Ordinal);
        var end = armored.IndexOf(OpenSshEnd, StringComparison.Ordinal);
        if (start < 0 || end <= start) return false;
        var body = armored[(start + OpenSshBegin.Length)..end]
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Trim();
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(body);
        }
        catch (FormatException)
        {
            return false;
        }
        ReadOnlySpan<byte> magic = "openssh-key-v1\0"u8;
        if (raw.Length < magic.Length || !raw.AsSpan(0, magic.Length).SequenceEqual(magic))
            return false;
        var offset = magic.Length;
        if (!TryReadSshString(raw, ref offset, out var cipherBytes)) return false;
        cipherName = Encoding.ASCII.GetString(cipherBytes);
        if (!TryReadSshString(raw, ref offset, out _)) return false; // kdfname
        if (!TryReadSshString(raw, ref offset, out _)) return false; // kdfoptions
        if (offset + 4 > raw.Length) return false;
        var nkeys = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(offset, 4));
        offset += 4;
        if (nkeys >= 1 && TryReadSshString(raw, ref offset, out var pub))
            firstPubKeyBlob = pub;
        return true;
    }

    private static bool TryReadSshString(byte[] data, ref int offset, out byte[] value)
    {
        value = [];
        if (offset + 4 > data.Length) return false;
        var len = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        offset += 4;
        if (len > (uint)(data.Length - offset)) return false;
        value = data.AsSpan(offset, (int)len).ToArray();
        offset += (int)len;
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

    private static void WriteSshString(Stream s, ReadOnlySpan<byte> bytes)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)bytes.Length);
        s.Write(len);
        s.Write(bytes);
    }
}
