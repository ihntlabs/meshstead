using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Tools.Webhooks;
using Meshstead.Web.Auth;
using Meshstead.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Webhooks;

public sealed record AdminWebhookView(
    Guid Id,
    string Slug,
    string EndpointUrl,
    string Name,
    string? Description,
    WebhookProviderKind Provider,
    bool Enabled,
    bool AllowMemberBinding,
    IReadOnlyList<string> AllowedEvents,
    int MaxTimestampSkewSeconds,
    bool HasPreviousSecretOverlap,
    DateTimeOffset? PreviousSecretExpiresAt,
    long ReceivedCount,
    long DuplicateCount,
    long SkippedBusyCount,
    DateTimeOffset? LastReceivedAt,
    string? LastEventType,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static AdminWebhookView Of(InboundWebhook w, InboundWebhookStats? stats, PublicUrl publicUrl, DateTimeOffset now)
    {
        var baseUrl = publicUrl.Value.ToString().TrimEnd('/');
        var hasOverlap = w.PreviousSecretBlobId is not null
            && w.PreviousSecretExpiresAt is { } exp
            && exp > now;
        return new AdminWebhookView(
            w.Id,
            w.Slug,
            $"{baseUrl}/api/webhooks/{w.Slug}",
            w.Name,
            w.Description,
            w.Provider,
            w.Enabled,
            w.AllowMemberBinding,
            w.AllowedEvents ?? [],
            w.ClampedSkewSeconds(),
            hasOverlap,
            hasOverlap ? w.PreviousSecretExpiresAt : null,
            stats?.ReceivedCount ?? 0,
            stats?.DuplicateCount ?? 0,
            stats?.SkippedBusyCount ?? 0,
            stats?.LastReceivedAt,
            stats?.LastEventType,
            w.CreatedAt,
            w.UpdatedAt);
    }
}

public sealed record CreateWebhookInput(
    string Name,
    string? Description,
    WebhookProviderKind Provider,
    IReadOnlyList<string>? AllowedEvents = null,
    int? MaxTimestampSkewSeconds = null,
    bool AllowMemberBinding = true,
    string? SigningSecret = null);

public sealed record UpdateWebhookInput(
    string Name,
    string? Description,
    bool Enabled,
    IReadOnlyList<string>? AllowedEvents = null,
    int? MaxTimestampSkewSeconds = null,
    bool? AllowMemberBinding = null);

public sealed record RotateWebhookSecretInput(string? SigningSecret = null);

public sealed record CreateWebhookResponse(AdminWebhookView Webhook, string SigningSecret);

public sealed record RotateWebhookSecretResponse(AdminWebhookView Webhook, string SigningSecret, DateTimeOffset PreviousSecretExpiresAt);

public static class ListAdminWebhooksEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/webhooks")]
    public static async Task<IReadOnlyList<AdminWebhookView>> GetAsync(
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore store,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var list = await store.ListInOrgAsync(session, caller.OrgId, ct);
        var stats = await store.LoadStatsForOrgAsync(session, caller.OrgId, ct);
        return [.. list.Select(w => AdminWebhookView.Of(w, stats.GetValueOrDefault(w.Id), publicUrl, now))];
    }
}

public static class CreateAdminWebhookEndpoint
{
    public static ProblemDetails Validate(CreateWebhookInput? input)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 80)
            return Refusals.BadRequest("A webhook name between 1 and 80 characters is required.");
        if (!Enum.IsDefined(input.Provider))
            return Refusals.BadRequest("Unknown webhook provider.");
        if (!string.IsNullOrWhiteSpace(input.SigningSecret))
        {
            var len = input.SigningSecret.Trim().Length;
            if (len < 16 || len > 512)
                return Refusals.BadRequest("Custom signing secret must be between 16 and 512 characters.");
        }
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/webhooks")]
    public static (CreateWebhookResponse, IEnumerable<IMartenOp>) Post(
        CreateWebhookInput input,
        [NotBody] Person caller,
        InboundWebhookStore store,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var webhookId = Guid.NewGuid();
        var blobId = Guid.NewGuid();
        var slug = InboundWebhookStore.GenerateSlug();
        var secret = string.IsNullOrWhiteSpace(input.SigningSecret)
            ? InboundWebhookStore.GenerateSecret()
            : input.SigningSecret.Trim();

        var webhook = new InboundWebhook
        {
            Id = webhookId,
            OrgId = caller.OrgId,
            Slug = slug,
            Name = input.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
            Provider = input.Provider,
            Enabled = true,
            AllowMemberBinding = input.AllowMemberBinding,
            SecretBlobId = blobId,
            AllowedEvents = NormalizeEvents(input.AllowedEvents),
            MaxTimestampSkewSeconds = Math.Clamp(
                input.MaxTimestampSkewSeconds ?? InboundWebhook.DefaultSkewSeconds,
                InboundWebhook.MinSkewSeconds,
                InboundWebhook.MaxSkewSeconds),
            CreatedAt = now,
            CreatedBy = caller.Id,
            UpdatedAt = now,
        };

        var blob = store.SealSecret(webhook, blobId, secret, now);
        var stats = new InboundWebhookStats { Id = webhookId, OrgId = caller.OrgId };

        return (
            new CreateWebhookResponse(AdminWebhookView.Of(webhook, stats, publicUrl, now), secret),
            [MartenOps.Insert(webhook), MartenOps.Insert(blob), MartenOps.Insert(stats)]);
    }

    internal static List<string> NormalizeEvents(IReadOnlyList<string>? raw) =>
        raw is null
            ? []
            : [.. raw.Select(e => (e ?? "").Trim().ToLowerInvariant()).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal)];
}

public static class UpdateAdminWebhookEndpoint
{
    public static async Task<(ProblemDetails, InboundWebhook?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore store,
        CancellationToken ct)
    {
        var existing = await store.LoadAsync(session, caller.OrgId, id, ct);
        return existing is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, existing);
    }

    public static ProblemDetails Validate(UpdateWebhookInput? input)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 80)
            return Refusals.BadRequest("A webhook name between 1 and 80 characters is required.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/webhooks/{id:guid}")]
    public static async Task<(AdminWebhookView, IMartenOp)> PutAsync(
        Guid id,
        UpdateWebhookInput input,
        [NotBody] InboundWebhook webhook,
        IQuerySession session,
        InboundWebhookStore store,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        webhook.Name = input.Name.Trim();
        webhook.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        webhook.Enabled = input.Enabled;
        if (input.AllowMemberBinding is { } allowMember)
            webhook.AllowMemberBinding = allowMember;
        if (input.AllowedEvents is not null)
            webhook.AllowedEvents = CreateAdminWebhookEndpoint.NormalizeEvents(input.AllowedEvents);
        if (input.MaxTimestampSkewSeconds is { } skew)
        {
            webhook.MaxTimestampSkewSeconds = Math.Clamp(
                skew, InboundWebhook.MinSkewSeconds, InboundWebhook.MaxSkewSeconds);
        }
        webhook.UpdatedAt = now;

        var stats = await store.LoadOrNewStatsAsync(session, webhook.OrgId, webhook.Id, ct);
        return (AdminWebhookView.Of(webhook, stats, publicUrl, now), MartenOps.Update(webhook));
    }
}

public static class RotateAdminWebhookSecretEndpoint
{
    public static async Task<(ProblemDetails, InboundWebhook?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore store,
        CancellationToken ct)
    {
        var existing = await store.LoadAsync(session, caller.OrgId, id, ct);
        return existing is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, existing);
    }

    public static ProblemDetails Validate(RotateWebhookSecretInput? input)
    {
        if (input?.SigningSecret is { } s && !string.IsNullOrWhiteSpace(s))
        {
            var len = s.Trim().Length;
            if (len < 16 || len > 512)
                return Refusals.BadRequest("Custom signing secret must be between 16 and 512 characters.");
        }
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/webhooks/{id:guid}/rotate-secret")]
    public static async Task<(RotateWebhookSecretResponse, IEnumerable<IMartenOp>)> PostAsync(
        Guid id,
        RotateWebhookSecretInput? input,
        [NotBody] InboundWebhook webhook,
        IQuerySession session,
        InboundWebhookStore store,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var overlapUntil = now.AddHours(24);
        var ops = new List<IMartenOp>();

        if (webhook.PreviousSecretBlobId is { } oldPrevId)
            ops.Add(MartenOps.Delete<SecretBlob>(oldPrevId));

        webhook.PreviousSecretBlobId = webhook.SecretBlobId;
        webhook.PreviousSecretExpiresAt = overlapUntil;

        var newBlobId = Guid.NewGuid();
        var newSecret = string.IsNullOrWhiteSpace(input?.SigningSecret)
            ? InboundWebhookStore.GenerateSecret()
            : input!.SigningSecret!.Trim();
        webhook.SecretBlobId = newBlobId;
        webhook.UpdatedAt = now;

        var newBlob = store.SealSecret(webhook, newBlobId, newSecret, now);
        ops.Add(MartenOps.Insert(newBlob));
        ops.Add(MartenOps.Update(webhook));

        var stats = await store.LoadOrNewStatsAsync(session, webhook.OrgId, webhook.Id, ct);
        return (
            new RotateWebhookSecretResponse(AdminWebhookView.Of(webhook, stats, publicUrl, now), newSecret, overlapUntil),
            ops);
    }
}

public static class RevokePreviousWebhookSecretEndpoint
{
    public static async Task<(ProblemDetails, InboundWebhook?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore store,
        CancellationToken ct)
    {
        var existing = await store.LoadAsync(session, caller.OrgId, id, ct);
        return existing is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, existing);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/webhooks/{id:guid}/revoke-previous-secret")]
    public static async Task<(AdminWebhookView, IEnumerable<IMartenOp>)> PostAsync(
        Guid id,
        [NotBody] InboundWebhook webhook,
        IQuerySession session,
        InboundWebhookStore store,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ops = new List<IMartenOp>();
        if (webhook.PreviousSecretBlobId is { } prevId)
        {
            ops.Add(MartenOps.Delete<SecretBlob>(prevId));
            webhook.PreviousSecretBlobId = null;
            webhook.PreviousSecretExpiresAt = null;
            webhook.UpdatedAt = now;
            ops.Add(MartenOps.Update(webhook));
        }

        var stats = await store.LoadOrNewStatsAsync(session, webhook.OrgId, webhook.Id, ct);
        return (AdminWebhookView.Of(webhook, stats, publicUrl, now), ops);
    }
}

public static class DeleteAdminWebhookEndpoint
{
    public static async Task<(ProblemDetails, InboundWebhook?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore store,
        CancellationToken ct)
    {
        var existing = await store.LoadAsync(session, caller.OrgId, id, ct);
        return existing is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, existing);
    }

    [Authorize(Policy = Policies.Admin)]
    [EmptyResponse]
    [WolverineDelete("/api/admin/webhooks/{id:guid}")]
    public static IEnumerable<IMartenOp> Delete(
        Guid id,
        [NotBody] InboundWebhook webhook)
    {
        var ops = new List<IMartenOp>
        {
            MartenOps.Delete(webhook),
            MartenOps.Delete<InboundWebhookStats>(webhook.Id),
            MartenOps.Delete<SecretBlob>(webhook.SecretBlobId),
        };
        if (webhook.PreviousSecretBlobId is { } prevId)
            ops.Add(MartenOps.Delete<SecretBlob>(prevId));
        return ops;
    }
}
