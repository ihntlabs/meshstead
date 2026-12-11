using Marten.Schema;

namespace Meshstead.Webhooks;

/// <summary>Supported inbound webhook verification providers. Stored numerically; append only.</summary>
public enum WebhookProviderKind
{
    Generic = 0,
    GitHub = 1,
    Linear = 2,
}

/// <summary>
/// Organization-scoped inbound webhook endpoint (<c>POST /api/webhooks/{slug}</c>).
/// Slugs are server-generated 128-bit random URL-safe tokens so endpoints are unguessable.
/// </summary>
public sealed class InboundWebhook
{
    public const int DefaultSkewSeconds = 300;
    public const int MinSkewSeconds = 30;
    public const int MaxSkewSeconds = 900;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public WebhookProviderKind Provider { get; set; } = WebhookProviderKind.Generic;
    public bool Enabled { get; set; } = true;
    public bool AllowMemberBinding { get; set; } = true;

    public Guid SecretBlobId { get; set; }
    public Guid? PreviousSecretBlobId { get; set; }
    public DateTimeOffset? PreviousSecretExpiresAt { get; set; }

    /// <summary>Optional allowlist of normalized event names (empty = accept all events).</summary>
    public List<string> AllowedEvents { get; set; } = [];

    /// <summary>Maximum allowed timestamp drift in seconds for timestamped providers (30..900).</summary>
    public int MaxTimestampSkewSeconds { get; set; } = DefaultSkewSeconds;

    public DateTimeOffset CreatedAt { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [Version]
    public Guid Version { get; set; }

    public int ClampedSkewSeconds() => Math.Clamp(MaxTimestampSkewSeconds, MinSkewSeconds, MaxSkewSeconds);

    public bool AcceptsEvent(string? eventType)
    {
        if (AllowedEvents is not { Count: > 0 }) return true;
        var ev = (eventType ?? "").Trim();
        if (ev.Length == 0) return false;
        foreach (var pattern in AllowedEvents)
        {
            var p = (pattern ?? "").Trim();
            if (p.Length == 0) continue;
            if (p == "*") return true;
            if (p.EndsWith('*'))
            {
                var prefix = p[..^1];
                if (ev.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(ev, p, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Non-versioned delivery counter document for <see cref="InboundWebhook"/> (same <see cref="Id"/>), avoiding
/// optimistic-concurrency exceptions on concurrent webhook bursts.
/// </summary>
public sealed class InboundWebhookStats
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public long ReceivedCount { get; set; }
    public long DuplicateCount { get; set; }
    public long SkippedBusyCount { get; set; }
    public DateTimeOffset? LastReceivedAt { get; set; }
    public string? LastEventType { get; set; }
}

/// <summary>Atomic replay-protection receipt keyed by <c>{webhookId:N}:{dedupHash}</c>.</summary>
public sealed class WebhookDeliveryReceipt
{
    public string Id { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid WebhookId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Short-lived scrubbed webhook payload stored outside Wolverine's durable message envelope.</summary>
public sealed class WebhookPayloadDoc
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid WebhookId { get; set; }
    public string ReceiptId { get; set; } = "";
    public string EventType { get; set; } = "";
    public string FormattedBody { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
