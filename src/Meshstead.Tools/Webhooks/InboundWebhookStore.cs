using System.Security.Cryptography;
using JasperFx;
using Marten;
using Marten.Exceptions;
using Meshstead.Connections;
using Meshstead.Webhooks;

namespace Meshstead.Tools.Webhooks;

/// <summary>
/// Persists org-scoped <see cref="InboundWebhook"/> configs, sealed HMAC signing secrets via <see cref="SecretBox"/>,
/// non-versioned <see cref="InboundWebhookStats"/>, atomic <see cref="WebhookDeliveryReceipt"/>s, and short-lived
/// <see cref="WebhookPayloadDoc"/>s.
/// </summary>
public sealed class InboundWebhookStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueSlugIndex = "mt_doc_inboundwebhook_slug_uidx";
    public const string SecretKind = "inbound-webhook";

    public static SecretBinding BindOf(InboundWebhook w) =>
        new(w.OrgId, Guid.Empty, w.Id, SecretKind, w.Slug, [w.Provider.ToString()]);

    public static string GenerateSlug()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string GenerateSecret()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return "whsec_" + Convert.ToBase64String(bytes);
    }

    public async Task<InboundWebhook?> FindBySlugAsync(IQuerySession session, string slug, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        return await session.Query<InboundWebhook>()
            .Where(w => w.Slug == slug.Trim())
            .SingleOrDefaultAsync(ct);
    }

    public async Task<InboundWebhook?> LoadAsync(IQuerySession session, Guid orgId, Guid id, CancellationToken ct)
    {
        var w = await session.LoadAsync<InboundWebhook>(id, ct);
        return w is not null && w.OrgId == orgId ? w : null;
    }

    public async Task<IReadOnlyList<InboundWebhook>> ListInOrgAsync(IQuerySession session, Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<InboundWebhook>()
            .Where(w => w.OrgId == orgId)
            .ToListAsync(ct);
        return [.. list.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Id)];
    }

    public async Task<IReadOnlyList<InboundWebhook>> ListEnabledInOrgAsync(IQuerySession session, Guid orgId, CancellationToken ct)
    {
        var list = await session.Query<InboundWebhook>()
            .Where(w => w.OrgId == orgId && w.Enabled)
            .ToListAsync(ct);
        return [.. list.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Id)];
    }

    public async Task<IReadOnlyDictionary<Guid, InboundWebhookStats>> LoadStatsForOrgAsync(IQuerySession session, Guid orgId, CancellationToken ct)
    {
        var stats = await session.Query<InboundWebhookStats>()
            .Where(s => s.OrgId == orgId)
            .ToListAsync(ct);
        return stats.ToDictionary(s => s.Id);
    }

    public async Task<InboundWebhookStats> LoadOrNewStatsAsync(IQuerySession session, Guid orgId, Guid webhookId, CancellationToken ct)
    {
        var s = await session.LoadAsync<InboundWebhookStats>(webhookId, ct);
        if (s is not null && s.OrgId == orgId) return s;
        return new InboundWebhookStats { Id = webhookId, OrgId = orgId };
    }

    public async Task<WebhookPayloadDoc?> LoadPayloadAsync(IQuerySession session, Guid orgId, Guid payloadId, CancellationToken ct)
    {
        var doc = await session.LoadAsync<WebhookPayloadDoc>(payloadId, ct);
        return doc is not null && doc.OrgId == orgId ? doc : null;
    }

    public async Task<(IReadOnlyList<WebhookDeliveryReceipt> Receipts, IReadOnlyList<WebhookPayloadDoc> Payloads, IReadOnlyList<InboundWebhook> ExpiredOverlaps)>
        FindExpiredAsync(IQuerySession session, DateTimeOffset now, CancellationToken ct)
    {
        var receipts = await session.Query<WebhookDeliveryReceipt>().Where(r => r.ExpiresAt <= now).ToListAsync(ct);
        var payloads = await session.Query<WebhookPayloadDoc>().Where(p => p.ExpiresAt <= now).ToListAsync(ct);
        var overlaps = await session.Query<InboundWebhook>()
            .Where(w => w.PreviousSecretBlobId != null && w.PreviousSecretExpiresAt <= now)
            .ToListAsync(ct);
        return (receipts, payloads, overlaps);
    }

    public SecretBlob SealSecret(InboundWebhook webhook, Guid blobId, string plaintextSecret, DateTimeOffset now)
    {
        var sealedSecret = SecretBox.Seal(plaintextSecret, BindOf(webhook), key);
        return new SecretBlob
        {
            Id = blobId,
            OrgId = webhook.OrgId,
            Owner = Guid.Empty,
            CreatedAt = now,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
        };
    }

    public async Task<IReadOnlyList<string>> ReadCandidateSecretsAsync(
        IQuerySession session,
        InboundWebhook webhook,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present) return [];
        var ids = new List<Guid>(2) { webhook.SecretBlobId };
        if (webhook.PreviousSecretBlobId is { } prevId
            && webhook.PreviousSecretExpiresAt is { } exp
            && exp > now)
        {
            ids.Add(prevId);
        }

        var blobs = (await qLoadManyAsync(session, ids, ct)).ToDictionary(b => b.Id);
        var result = new List<string>(2);
        var binding = BindOf(webhook);
        foreach (var id in ids)
        {
            if (blobs.TryGetValue(id, out var blob) && SecretBox.TryOpen(blob.ToSealed(), binding, key, out var plain))
                result.Add(plain);
        }
        return result;
    }

    private static Task<IReadOnlyList<SecretBlob>> qLoadManyAsync(IQuerySession session, List<Guid> ids, CancellationToken ct) =>
        session.LoadManyAsync<SecretBlob>(ct, ids);

    /// <summary>
    /// Atomically inserts a delivery receipt in a dedicated session; returns <c>false</c> on replay/concurrent duplicate.
    /// </summary>
    public async Task<bool> TryRecordReceiptAsync(WebhookDeliveryReceipt receipt, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        if (await session.LoadAsync<WebhookDeliveryReceipt>(receipt.Id, ct) is not null)
            return false;

        session.Insert(receipt);
        try
        {
            await session.SaveChangesAsync(ct);
            return true;
        }
        catch (DocumentAlreadyExistsException)
        {
            return false;
        }
        catch (MartenCommandException ex) when (ex.InnerException?.Message.Contains("23505", StringComparison.Ordinal) == true)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];
        await using var q = store.QuerySession();
        var webhooks = await q.Query<InboundWebhook>().ToListAsync(ct);
        if (webhooks.Count == 0) return [];
        var blobIds = webhooks.SelectMany(w =>
            w.PreviousSecretBlobId is { } prev
                ? new[] { w.SecretBlobId, prev }
                : [w.SecretBlobId])
            .Distinct()
            .ToList();
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, blobIds)).ToDictionary(b => b.Id);
        var result = new List<string>();
        foreach (var w in webhooks)
        {
            var binding = BindOf(w);
            if (blobs.TryGetValue(w.SecretBlobId, out var cur)
                && SecretBox.TryOpen(cur.ToSealed(), binding, key, out var curPlain))
            {
                result.Add(curPlain);
            }
            if (w.PreviousSecretBlobId is { } prevId
                && blobs.TryGetValue(prevId, out var prevBlob)
                && SecretBox.TryOpen(prevBlob.ToSealed(), binding, key, out var prevPlain))
            {
                result.Add(prevPlain);
            }
        }
        return result;
    }
}
