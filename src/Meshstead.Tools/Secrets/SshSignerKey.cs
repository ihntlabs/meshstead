using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Secrets;

/// <summary>
/// In-memory SSH private key signer parsed from an unencrypted OpenSSH v1 or PEM private key.
/// Private key material stays strictly inside core memory and is zeroed/disposed on <see cref="Dispose"/>.
/// </summary>
public sealed class SshSignerKey : IDisposable
{
    public const uint RsaSha2_256Flag = 0x02;
    public const uint RsaSha2_512Flag = 0x04;

    private readonly object _gate = new();
    private byte[]? _edSeed;
    private byte[]? _edPublic;
    private ECDsa? _ecdsa;
    private int _ecCoordBytes;
    private HashAlgorithmName _ecHash;
    private RSA? _rsa;
    private bool _disposed;

    private SshSignerKey(
        string keyType,
        byte[] publicKeyBlob,
        string comment,
        byte[]? edSeed = null,
        byte[]? edPublic = null,
        ECDsa? ecdsa = null,
        int ecCoordBytes = 0,
        HashAlgorithmName ecHash = default,
        RSA? rsa = null)
    {
        KeyType = keyType;
        PublicKeyBlob = publicKeyBlob;
        Comment = comment;
        PublicKeyLine = string.IsNullOrEmpty(comment)
            ? $"{keyType} {Convert.ToBase64String(publicKeyBlob)}"
            : $"{keyType} {Convert.ToBase64String(publicKeyBlob)} {comment}";
        _edSeed = edSeed;
        _edPublic = edPublic;
        _ecdsa = ecdsa;
        _ecCoordBytes = ecCoordBytes;
        _ecHash = ecHash;
        _rsa = rsa;
    }

    public string KeyType { get; }
    public byte[] PublicKeyBlob { get; }
    public string PublicKeyLine { get; }
    public string Comment { get; }

    public bool IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }

    public static bool TryParse(string? privateKeyPem, string? fallbackComment, out SshSignerKey? signer)
    {
        signer = null;
        if (string.IsNullOrWhiteSpace(privateKeyPem)) return false;

        var clean = privateKeyPem.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (clean.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal)
            || clean.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.OrdinalIgnoreCase)
            || clean.Contains("DEK-Info:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (clean.Contains("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal))
            return TryParseOpenSsh(clean, fallbackComment, out signer);

        return TryParsePem(clean, fallbackComment, out signer);
    }

    public byte[]? Sign(ReadOnlySpan<byte> data, uint flags)
    {
        lock (_gate)
        {
            if (_disposed) return null;

            if (_edSeed is not null && _edPublic is not null)
            {
                var sig = SshKeyGen.SignEd25519(_edSeed, _edPublic, data);
                using var ms = new MemoryStream();
                SshKeyGen.WriteSshString(ms, Encoding.ASCII.GetBytes(KeyType));
                SshKeyGen.WriteSshString(ms, sig);
                return ms.ToArray();
            }

            if (_ecdsa is not null)
            {
                var raw = _ecdsa.SignData(data, _ecHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                if (raw.Length != _ecCoordBytes * 2) return null;
                using var inner = new MemoryStream();
                SshKeyGen.WriteMpInt(inner, raw.AsSpan(0, _ecCoordBytes));
                SshKeyGen.WriteMpInt(inner, raw.AsSpan(_ecCoordBytes, _ecCoordBytes));

                using var ms = new MemoryStream();
                SshKeyGen.WriteSshString(ms, Encoding.ASCII.GetBytes(KeyType));
                SshKeyGen.WriteSshString(ms, inner.ToArray());
                return ms.ToArray();
            }

            if (_rsa is not null)
            {
                string alg;
                HashAlgorithmName hash;
                if ((flags & RsaSha2_512Flag) != 0)
                {
                    alg = "rsa-sha2-512";
                    hash = HashAlgorithmName.SHA512;
                }
                else if ((flags & RsaSha2_256Flag) != 0)
                {
                    alg = "rsa-sha2-256";
                    hash = HashAlgorithmName.SHA256;
                }
                else
                {
                    alg = "ssh-rsa";
                    hash = HashAlgorithmName.SHA1;
                }

                var sig = _rsa.SignData(data, hash, RSASignaturePadding.Pkcs1);
                using var ms = new MemoryStream();
                SshKeyGen.WriteSshString(ms, Encoding.ASCII.GetBytes(alg));
                SshKeyGen.WriteSshString(ms, sig);
                return ms.ToArray();
            }

            return null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_edSeed is not null)
            {
                CryptographicOperations.ZeroMemory(_edSeed);
                _edSeed = null;
            }
            _edPublic = null;
            _ecdsa?.Dispose();
            _ecdsa = null;
            _rsa?.Dispose();
            _rsa = null;
        }
    }

    private static bool TryParseOpenSsh(string clean, string? fallbackComment, out SshSignerKey? signer)
    {
        signer = null;
        if (!SshKeyGen.TryReadOpenSshContainer(clean, out var cipherName, out var pubBlob, out var privSection))
            return false;
        if (!string.Equals(cipherName, "none", StringComparison.Ordinal) || pubBlob is null || privSection is null)
            return false;

        try
        {
            var offset = 0;
            if (privSection.Length < 8) return false;
            var check1 = BinaryPrimitives.ReadUInt32BigEndian(privSection.AsSpan(offset, 4));
            offset += 4;
            var check2 = BinaryPrimitives.ReadUInt32BigEndian(privSection.AsSpan(offset, 4));
            offset += 4;
            if (check1 != check2) return false;

            if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var algBytes)) return false;
            var keyType = Encoding.ASCII.GetString(algBytes);

            if (keyType == "ssh-ed25519")
            {
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var pub)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var priv64)) return false;
                var comment = ReadCommentOrDefault(privSection, ref offset, fallbackComment);
                if (pub.Length != 32 || priv64.Length != 64) return false;
                var seed = priv64.AsSpan(0, 32).ToArray();
                var derived = SshKeyGen.DeriveEd25519PublicKey(seed);
                if (!derived.AsSpan().SequenceEqual(pub))
                {
                    CryptographicOperations.ZeroMemory(seed);
                    return false;
                }
                signer = new SshSignerKey(keyType, pubBlob, comment, edSeed: seed, edPublic: pub);
                return true;
            }

            if (TryGetEcCurveInfo(keyType, out var curveName, out var curve, out var coordBytes, out var ecHash))
            {
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var readCurve)) return false;
                if (Encoding.ASCII.GetString(readCurve) != curveName) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var qPoint)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var dMpInt)) return false;
                var comment = ReadCommentOrDefault(privSection, ref offset, fallbackComment);

                if (qPoint.Length != 1 + coordBytes * 2 || qPoint[0] != 0x04) return false;
                var dPadded = NormalizeFixedUnsigned(dMpInt, coordBytes);
                if (dPadded is null) return false;

                var ecParams = new ECParameters
                {
                    Curve = curve,
                    Q = new ECPoint
                    {
                        X = qPoint.AsSpan(1, coordBytes).ToArray(),
                        Y = qPoint.AsSpan(1 + coordBytes, coordBytes).ToArray(),
                    },
                    D = dPadded,
                };
                var ecdsa = ECDsa.Create(ecParams);
                signer = new SshSignerKey(keyType, pubBlob, comment, ecdsa: ecdsa, ecCoordBytes: coordBytes, ecHash: ecHash);
                return true;
            }

            if (keyType == "ssh-rsa")
            {
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var nBytes)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var eBytes)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var dBytes)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var iqmpBytes)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var pBytes)) return false;
                if (!SshKeyGen.TryReadSshString(privSection, ref offset, out var qBytes)) return false;
                var comment = ReadCommentOrDefault(privSection, ref offset, fallbackComment);

                var nBig = new BigInteger(nBytes, isUnsigned: true, isBigEndian: true);
                var eBig = new BigInteger(eBytes, isUnsigned: true, isBigEndian: true);
                var dBig = new BigInteger(dBytes, isUnsigned: true, isBigEndian: true);
                var pBig = new BigInteger(pBytes, isUnsigned: true, isBigEndian: true);
                var qBig = new BigInteger(qBytes, isUnsigned: true, isBigEndian: true);
                if (nBig <= 0 || eBig <= 0 || dBig <= 0 || pBig <= 1 || qBig <= 1) return false;

                var modulus = nBig.ToByteArray(isUnsigned: true, isBigEndian: true);
                var modLen = modulus.Length;
                var halfLen = (modLen + 1) / 2;

                var dpBytes = (dBig % (pBig - 1)).ToByteArray(isUnsigned: true, isBigEndian: true);
                var dqBytes = (dBig % (qBig - 1)).ToByteArray(isUnsigned: true, isBigEndian: true);

                var rsaParams = new RSAParameters
                {
                    Modulus = modulus,
                    Exponent = eBig.ToByteArray(isUnsigned: true, isBigEndian: true),
                    D = NormalizeFixedUnsigned(dBytes, modLen) ?? throw new CryptographicException("Invalid RSA D length."),
                    P = NormalizeFixedUnsigned(pBytes, halfLen) ?? throw new CryptographicException("Invalid RSA P length."),
                    Q = NormalizeFixedUnsigned(qBytes, halfLen) ?? throw new CryptographicException("Invalid RSA Q length."),
                    DP = NormalizeFixedUnsigned(dpBytes, halfLen) ?? throw new CryptographicException("Invalid RSA DP length."),
                    DQ = NormalizeFixedUnsigned(dqBytes, halfLen) ?? throw new CryptographicException("Invalid RSA DQ length."),
                    InverseQ = NormalizeFixedUnsigned(iqmpBytes, halfLen) ?? throw new CryptographicException("Invalid RSA InverseQ length."),
                };
                var rsa = RSA.Create(rsaParams);
                signer = new SshSignerKey("ssh-rsa", pubBlob, comment, rsa: rsa);
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privSection);
        }
    }

    private static bool TryParsePem(string clean, string? fallbackComment, out SshSignerKey? signer)
    {
        signer = null;
        var comment = string.IsNullOrWhiteSpace(fallbackComment) ? "" : fallbackComment.Trim();

        try
        {
            var ecdsa = ECDsa.Create();
            try
            {
                ecdsa.ImportFromPem(clean);
                var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
                if (!TryGetEcCurveInfoByOid(parameters.Curve.Oid?.Value, out var keyType, out var curveName, out var coordBytes, out var ecHash))
                {
                    ecdsa.Dispose();
                    return false;
                }
                var qx = NormalizeFixedUnsigned(parameters.Q.X!, coordBytes);
                var qy = NormalizeFixedUnsigned(parameters.Q.Y!, coordBytes);
                if (qx is null || qy is null)
                {
                    ecdsa.Dispose();
                    return false;
                }
                var ecPoint = new byte[1 + coordBytes * 2];
                ecPoint[0] = 0x04;
                Buffer.BlockCopy(qx, 0, ecPoint, 1, coordBytes);
                Buffer.BlockCopy(qy, 0, ecPoint, 1 + coordBytes, coordBytes);

                using var ms = new MemoryStream();
                SshKeyGen.WriteSshString(ms, Encoding.ASCII.GetBytes(keyType));
                SshKeyGen.WriteSshString(ms, Encoding.ASCII.GetBytes(curveName));
                SshKeyGen.WriteSshString(ms, ecPoint);
                signer = new SshSignerKey(keyType, ms.ToArray(), comment, ecdsa: ecdsa, ecCoordBytes: coordBytes, ecHash: ecHash);
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                ecdsa.Dispose();
            }

            var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(clean);
                var parameters = rsa.ExportParameters(includePrivateParameters: false);
                using var ms = new MemoryStream();
                SshKeyGen.WriteSshString(ms, "ssh-rsa"u8);
                SshKeyGen.WriteMpInt(ms, parameters.Exponent!);
                SshKeyGen.WriteMpInt(ms, parameters.Modulus!);
                signer = new SshSignerKey("ssh-rsa", ms.ToArray(), comment, rsa: rsa);
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                rsa.Dispose();
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }

        return false;
    }

    private static string ReadCommentOrDefault(byte[] privSection, ref int offset, string? fallbackComment)
    {
        var comment = "";
        if (SshKeyGen.TryReadSshString(privSection, ref offset, out var commentBytes))
            comment = Encoding.UTF8.GetString(commentBytes).Trim();
        if (string.IsNullOrEmpty(comment) && !string.IsNullOrWhiteSpace(fallbackComment))
            comment = fallbackComment.Trim();
        return comment;
    }

    private static byte[]? NormalizeFixedUnsigned(ReadOnlySpan<byte> unsignedBigEndian, int targetBytes)
    {
        var span = unsignedBigEndian;
        while (span.Length > 0 && span[0] == 0)
            span = span[1..];
        if (span.Length > targetBytes) return null;
        var result = new byte[targetBytes];
        span.CopyTo(result.AsSpan(targetBytes - span.Length));
        return result;
    }

    private static bool TryGetEcCurveInfo(string keyType, out string curveName, out ECCurve curve, out int coordBytes, out HashAlgorithmName hash)
    {
        switch (keyType)
        {
            case "ecdsa-sha2-nistp256":
                curveName = "nistp256";
                curve = ECCurve.NamedCurves.nistP256;
                coordBytes = 32;
                hash = HashAlgorithmName.SHA256;
                return true;
            case "ecdsa-sha2-nistp384":
                curveName = "nistp384";
                curve = ECCurve.NamedCurves.nistP384;
                coordBytes = 48;
                hash = HashAlgorithmName.SHA384;
                return true;
            case "ecdsa-sha2-nistp521":
                curveName = "nistp521";
                curve = ECCurve.NamedCurves.nistP521;
                coordBytes = 66;
                hash = HashAlgorithmName.SHA512;
                return true;
            default:
                curveName = "";
                curve = default;
                coordBytes = 0;
                hash = default;
                return false;
        }
    }

    private static bool TryGetEcCurveInfoByOid(string? oid, out string keyType, out string curveName, out int coordBytes, out HashAlgorithmName hash)
    {
        switch (oid)
        {
            case "1.2.840.10045.3.1.7": // nistP256
                keyType = "ecdsa-sha2-nistp256";
                curveName = "nistp256";
                coordBytes = 32;
                hash = HashAlgorithmName.SHA256;
                return true;
            case "1.3.132.0.34": // nistP384
                keyType = "ecdsa-sha2-nistp384";
                curveName = "nistp384";
                coordBytes = 48;
                hash = HashAlgorithmName.SHA384;
                return true;
            case "1.3.132.0.35": // nistP521
                keyType = "ecdsa-sha2-nistp521";
                curveName = "nistp521";
                coordBytes = 66;
                hash = HashAlgorithmName.SHA512;
                return true;
            default:
                keyType = "";
                curveName = "";
                coordBytes = 0;
                hash = default;
                return false;
        }
    }
}
