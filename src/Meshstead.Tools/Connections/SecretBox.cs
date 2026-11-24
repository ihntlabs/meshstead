using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Connections;

/// <summary>
/// What a sealed secret is bound to: the connection it belongs to and what it may be used for. The store builds it from
/// the <c>Connection</c> it resolved, never from the stored blob, so a blob moved to another connection, or a connection
/// whose account or origins were edited, does not open.
/// </summary>
/// <param name="Origins">The canonical origins the secret may be sent to (<c>https://api.fastmail.com:443</c>,
/// <c>http://10.0.0.20:8123</c>). Their order does not matter.</param>
/// <param name="CommitName">The commit name kept on the connection; null for none.</param>
/// <param name="CommitEmail">The commit email kept on the connection; null for none.</param>
public readonly record struct SecretBinding(Guid Org, Guid Owner, Guid ConnectionId, string Kind, string Account, IReadOnlyList<string> Origins,
    string? CommitName = null, string? CommitEmail = null)
{
    private const byte Version = 1;
    private const byte VersionWithIdentity = 2;

    // Refuses text that is not valid UTF-16 (a lone surrogate), which a lenient encoder would turn into a replacement
    // character, so two different bindings would encode alike.
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The associated data a secret is sealed with. Version 1: the version byte, the three ids as 16 bytes each in RFC 4122
    /// byte order, then <see cref="Kind"/>, <see cref="Account"/>, the origin count (4 bytes) and the origins sorted
    /// ordinal; each text as a 4-byte big-endian length and its UTF-8. A binding with a commit identity is version 2: the same
    /// fields, then <see cref="CommitName"/> and <see cref="CommitEmail"/>, an absent one as length -1; one without stays version 1,
    /// so a secret sealed before there were identities still opens. A change to this is a new version: every stored secret is sealed
    /// with it.
    /// </summary>
    /// <exception cref="ArgumentException">A text is not valid Unicode.</exception>
    public byte[] Encode()
    {
        ArgumentNullException.ThrowIfNull(Kind);
        ArgumentNullException.ThrowIfNull(Account);
        ArgumentNullException.ThrowIfNull(Origins);
        var origins = Origins.Order(StringComparer.Ordinal).ToList();

        using var buffer = new MemoryStream();
        var identity = CommitName is not null || CommitEmail is not null;
        buffer.WriteByte(identity ? VersionWithIdentity : Version);
        WriteId(buffer, Org);
        WriteId(buffer, Owner);
        WriteId(buffer, ConnectionId);
        WriteText(buffer, Kind);
        WriteText(buffer, Account);
        WriteCount(buffer, origins.Count);
        foreach (var origin in origins) WriteText(buffer, origin ?? throw new ArgumentException("An origin is null.", nameof(Origins)));
        if (identity)
        {
            WriteOptional(buffer, CommitName);
            WriteOptional(buffer, CommitEmail);
        }
        return buffer.ToArray();
    }

    private static void WriteId(Stream buffer, Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        buffer.Write(bytes);
    }

    private static void WriteText(Stream buffer, string text)
    {
        byte[] bytes;
        try
        {
            bytes = Strict.GetBytes(text);
        }
        catch (EncoderFallbackException e)
        {
            throw new ArgumentException("A binding's text is not valid Unicode.", e);
        }
        WriteCount(buffer, bytes.Length);
        buffer.Write(bytes);
    }

    private static void WriteOptional(Stream buffer, string? text)
    {
        if (text is null) WriteCount(buffer, -1);
        else WriteText(buffer, text);
    }

    private static void WriteCount(Stream buffer, int count)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, count);
        buffer.Write(bytes);
    }
}

/// <summary>A sealed secret as stored: each ciphertext with its 16-byte tag appended.</summary>
/// <param name="WrapNonce">The 12-byte nonce the data key was wrapped with.</param>
/// <param name="WrappedDek">The data key (32 bytes) encrypted under the secrets key, and its tag.</param>
/// <param name="PayloadNonce">The 12-byte nonce the secret was sealed with.</param>
/// <param name="Payload">The secret's UTF-8 encrypted under the data key with the binding as associated data, and its tag.</param>
public sealed record SealedSecret(byte[] WrapNonce, byte[] WrappedDek, byte[] PayloadNonce, byte[] Payload);

/// <summary>
/// Seals and opens connection secrets: AES-256-GCM with a fresh random data key and fresh nonces per secret. The payload
/// is bound to its connection by associated data (<see cref="SecretBinding.Encode"/>); the data key is wrapped by the
/// secrets key with none, so a wrapped key moved alone gives the wrong data key, and a whole blob moved meets the
/// payload's binding.
/// </summary>
public static class SecretBox
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    /// <summary>Seals <paramref name="secret"/> for the connection <paramref name="binding"/> describes.</summary>
    /// <exception cref="InvalidOperationException">There is no secrets key: nothing may be stored.</exception>
    public static SealedSecret Seal(string secret, SecretBinding binding, SecretKey key)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (!key.Present) throw new InvalidOperationException("There is no secrets key, so no secret can be sealed.");

        var associated = binding.Encode();
        var dek = RandomNumberGenerator.GetBytes(KeySize);
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var payloadNonce = RandomNumberGenerator.GetBytes(NonceSize);
            var payload = new byte[plain.Length + TagSize];
            using (var aes = new AesGcm(dek, TagSize))
                aes.Encrypt(payloadNonce, plain, payload.AsSpan(0, plain.Length), payload.AsSpan(plain.Length), associated);

            var wrapNonce = RandomNumberGenerator.GetBytes(NonceSize);
            var wrapped = new byte[KeySize + TagSize];
            using (var aes = new AesGcm(key.Bytes, TagSize))
                aes.Encrypt(wrapNonce, dek, wrapped.AsSpan(0, KeySize), wrapped.AsSpan(KeySize));

            return new SealedSecret(wrapNonce, wrapped, payloadNonce, payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>
    /// Opens <paramref name="sealedSecret"/> if it was sealed for <paramref name="expected"/> under this key. False, with
    /// an empty <paramref name="secret"/>, when there is no key, a field has the wrong length, or anything fails to
    /// authenticate; it never throws for that.
    /// </summary>
    public static bool TryOpen(SealedSecret sealedSecret, SecretBinding expected, SecretKey key, out string secret)
    {
        secret = "";
        if (!key.Present || !WellFormed(sealedSecret)) return false;

        byte[] associated;
        try
        {
            associated = expected.Encode();
        }
        catch (ArgumentException)
        {
            return false;
        }

        var dek = new byte[KeySize];
        var plain = new byte[sealedSecret.Payload.Length - TagSize];
        try
        {
            using (var aes = new AesGcm(key.Bytes, TagSize))
                aes.Decrypt(sealedSecret.WrapNonce, sealedSecret.WrappedDek.AsSpan(0, KeySize), sealedSecret.WrappedDek.AsSpan(KeySize), dek);
            using (var aes = new AesGcm(dek, TagSize))
                aes.Decrypt(sealedSecret.PayloadNonce, sealedSecret.Payload.AsSpan(0, plain.Length), sealedSecret.Payload.AsSpan(plain.Length), plain, associated);
            secret = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Tests only: the data key inside <paramref name="sealedSecret"/>, to show that each seal has its own.</summary>
    internal static byte[] UnwrapForTest(SealedSecret sealedSecret, SecretKey key)
    {
        var dek = new byte[KeySize];
        using var aes = new AesGcm(key.Bytes, TagSize);
        aes.Decrypt(sealedSecret.WrapNonce, sealedSecret.WrappedDek.AsSpan(0, KeySize), sealedSecret.WrappedDek.AsSpan(KeySize), dek);
        return dek;
    }

    private static bool WellFormed(SealedSecret? s) =>
        s is { WrapNonce: not null, WrappedDek: not null, PayloadNonce: not null, Payload: not null }
        && s.WrapNonce.Length == NonceSize
        && s.WrappedDek.Length == KeySize + TagSize
        && s.PayloadNonce.Length == NonceSize
        && s.Payload.Length >= TagSize;
}
