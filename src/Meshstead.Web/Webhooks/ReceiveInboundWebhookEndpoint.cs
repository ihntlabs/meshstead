using System.Collections.Concurrent;
using Marten;
using Meshstead.Jobs;
using Meshstead.Secrets;
using Meshstead.Tools.Webhooks;
using Meshstead.Web.Auth;
using Meshstead.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Webhooks;

/// <summary>
/// Anonymous org-scoped webhook ingress (<c>POST /api/webhooks/{slug}</c>).
/// Enforces bounded 256 KiB raw body reads, uniform <c>401</c> timing on unknown/disabled/bad-sig requests,
/// IP rate limiting + per-resolved-webhook rate limiting, atomic replay protection inside the single
/// <see cref="IDocumentSession"/> outbox transaction, and pre-storage secret scrubbing.
/// Never logs headers, bodies, or secrets.
/// </summary>
public static class ReceiveInboundWebhookEndpoint
{
    public const int MaxBodyBytes = 262_144;
    private const int PerWebhookPermitsPerMinute = 60;

    private sealed class WindowCounter
    {
        public long MinuteBucket;
        public int Count;
    }

    private static readonly ConcurrentDictionary<Guid, WindowCounter> WebhookRateBuckets = new();

    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.WebhookPolicy)]
    [RequestSizeLimit(MaxBodyBytes)]
    [WolverinePost("/api/webhooks/{slug}")]
    public static async Task<(IResult, IEnumerable<IMartenOp>, OutgoingMessages)> PostAsync(
        string slug,
        HttpContext http,
        IDocumentSession session,
        InboundWebhookStore webhookStore,
        IEnumerable<IKnownSecrets> secretSources,
        TimeProvider clock,
        CancellationToken ct)
    {
        var maxBodyFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is { IsReadOnly: false })
            maxBodyFeature.MaxRequestBodySize = MaxBodyBytes;

        var (tooLarge, rawBody) = await ReadBoundedBodyAsync(http.Request.Body, MaxBodyBytes, ct);
        if (tooLarge)
            return (Results.StatusCode(StatusCodes.Status413PayloadTooLarge), [], new OutgoingMessages());

        var webhook = await webhookStore.FindBySlugAsync(session, slug, ct);
        if (webhook is null || !webhook.Enabled)
        {
            WebhookVerifier.DummyVerify(rawBody);
            return (Results.Unauthorized(), [], new OutgoingMessages());
        }

        var now = clock.GetUtcNow();
        var secrets = await webhookStore.ReadCandidateSecretsAsync(session, webhook, now, ct);
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in http.Request.Headers)
            headers[h.Key] = h.Value.ToString();

        var verify = WebhookVerifier.Verify(
            webhook.Provider,
            headers,
            rawBody,
            secrets,
            webhook.ClampedSkewSeconds(),
            now);

        if (!verify.Verified)
            return (Results.Unauthorized(), [], new OutgoingMessages());

        if (!TryAcquireWebhookSlot(webhook.Id, now))
            return (Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: SignInRules.TooManyTitle), [], new OutgoingMessages());

        var stats = await webhookStore.LoadOrNewStatsAsync(session, webhook.OrgId, webhook.Id, ct);
        var receiptId = $"{webhook.Id:N}:{verify.DedupKey}";

        if (await webhookStore.ReceiptExistsAsync(session, receiptId, ct))
        {
            stats.DuplicateCount++;
            return (Results.Ok(new { accepted = true, duplicate = true }), [MartenOps.Store(stats)], new OutgoingMessages());
        }

        var receipt = new WebhookDeliveryReceipt
        {
            Id = receiptId,
            OrgId = webhook.OrgId,
            WebhookId = webhook.Id,
            ReceivedAt = now,
            ExpiresAt = now.Add(verify.ReceiptTtl),
        };

        if (verify.IsPing)
        {
            stats.LastReceivedAt = now;
            stats.LastEventType = "ping";
            return (
                Results.Ok(new { accepted = true, ping = true }),
                [MartenOps.Insert(receipt), MartenOps.Store(stats)],
                new OutgoingMessages());
        }

        var eventType = verify.EventType ?? "webhook";
        if (!webhook.AcceptsEvent(eventType))
        {
            return (
                Results.Ok(new { accepted = false, filtered = true }),
                [MartenOps.Insert(receipt)],
                new OutgoingMessages());
        }

        var heldList = new List<string>();
        foreach (var src in secretSources)
        {
            var listed = await src.ListAsync(ct);
            heldList.AddRange(src.ForContent(listed));
        }
        var held = HeldSecrets.Of(heldList);

        var deliveryId = Guid.NewGuid();
        var deliveryHeader = http.Request.Headers["X-GitHub-Delivery"].FirstOrDefault()
            ?? http.Request.Headers["webhook-id"].FirstOrDefault()
            ?? http.Request.Headers["X-Meshstead-Delivery"].FirstOrDefault();

        var formatted = WebhookVerifier.FormatPayload(
            webhook.Name,
            webhook.Provider,
            eventType,
            deliveryHeader,
            rawBody,
            held);

        var payloadDoc = new WebhookPayloadDoc
        {
            Id = deliveryId,
            OrgId = webhook.OrgId,
            WebhookId = webhook.Id,
            ReceiptId = receiptId,
            EventType = eventType,
            FormattedBody = formatted,
            ReceivedAt = now,
            ExpiresAt = now.AddDays(7),
        };

        stats.ReceivedCount++;
        stats.LastReceivedAt = now;
        stats.LastEventType = eventType;

        var outgoing = new OutgoingMessages();
        outgoing.Add(new InboundWebhookReceived(webhook.OrgId, webhook.Id, deliveryId, receiptId, eventType, now));

        return (
            Results.Accepted(value: new { accepted = true, deliveryId }),
            [MartenOps.Insert(receipt), MartenOps.Store(payloadDoc), MartenOps.Store(stats)],
            outgoing);
    }

    private static bool TryAcquireWebhookSlot(Guid webhookId, DateTimeOffset now)
    {
        if (WebhookRateBuckets.Count > 4096)
            WebhookRateBuckets.Clear();

        var bucket = now.ToUnixTimeSeconds() / 60;
        var counter = WebhookRateBuckets.GetOrAdd(webhookId, static _ => new WindowCounter());
        lock (counter)
        {
            if (counter.MinuteBucket != bucket)
            {
                counter.MinuteBucket = bucket;
                counter.Count = 0;
            }
            if (counter.Count >= PerWebhookPermitsPerMinute)
                return false;
            counter.Count++;
            return true;
        }
    }

    private static async Task<(bool TooLarge, byte[] Bytes)> ReadBoundedBodyAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        while (true)
        {
            var read = await body.ReadAsync(buffer, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                return (true, []);
            ms.Write(buffer, 0, read);
        }
        return (false, ms.ToArray());
    }
}
