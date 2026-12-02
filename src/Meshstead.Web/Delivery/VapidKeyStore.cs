using System.Security.Cryptography;
using JasperFx;
using Marten;
using Meshstead.Delivery;
using Meshstead.Secrets;

namespace Meshstead.Web.Delivery;

/// <summary>Decrypted P-256 VAPID keypair ready for signing Web Push requests.</summary>
public sealed record VapidKeyPair(string PublicKey, string PrivateKey);

/// <summary>
/// Loads or creates the single install-wide P-256 VAPID keypair in Marten, sealing the private scalar with <see cref="ISecretProtector"/>.
/// </summary>
public sealed class VapidKeyStore(IDocumentStore store, ISecretProtector protector)
{
    public async Task<VapidKeyPair> GetOrCreateAsync(CancellationToken ct = default)
    {
        await using (var q = store.QuerySession())
        {
            if (await q.LoadAsync<VapidKeys>(DeliveryIds.VapidKeyId, ct) is { } existing && TryOpen(existing, out var pair))
                return pair!;
        }

        var (pub, priv) = Generate();
        var doc = new VapidKeys
        {
            Id = DeliveryIds.VapidKeyId,
            PublicKey = pub,
            ProtectedPrivateKey = protector.Protect(priv),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        try
        {
            await using var session = store.LightweightSession();
            session.Insert(doc);
            await session.SaveChangesAsync(ct);
            return new VapidKeyPair(pub, priv);
        }
        catch (DocumentAlreadyExistsException)
        {
            await using var q = store.QuerySession();
            var existing = await q.LoadAsync<VapidKeys>(DeliveryIds.VapidKeyId, ct)
                ?? throw new InvalidOperationException("VAPID keys disappeared during concurrent creation.");
            if (TryOpen(existing, out var pair)) return pair!;
            throw new InvalidOperationException("Stored VAPID private key could not be decrypted.");
        }
    }

    private bool TryOpen(VapidKeys keys, out VapidKeyPair? pair)
    {
        if (protector.TryUnprotect(keys.ProtectedPrivateKey, out var priv) && !string.IsNullOrEmpty(priv))
        {
            pair = new VapidKeyPair(keys.PublicKey, priv);
            return true;
        }
        pair = null;
        return false;
    }

    internal static (string PublicKey, string PrivateKey) Generate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(includePrivateParameters: true);

        Span<byte> pub = stackalloc byte[65];
        pub[0] = 0x04;
        CopyPadded32(p.Q.X!, pub.Slice(1, 32));
        CopyPadded32(p.Q.Y!, pub.Slice(33, 32));

        Span<byte> priv = stackalloc byte[32];
        CopyPadded32(p.D!, priv);

        return (DeliveryIds.Base64UrlEncode(pub), DeliveryIds.Base64UrlEncode(priv));
    }

    private static void CopyPadded32(byte[] source, Span<byte> target)
    {
        if (source.Length >= 32)
            source.AsSpan(source.Length - 32, 32).CopyTo(target);
        else
            source.AsSpan().CopyTo(target.Slice(32 - source.Length));
    }
}
