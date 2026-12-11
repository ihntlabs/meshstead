using Marten;
using Meshstead.Orgs;
using Meshstead.Tools.Webhooks;
using Meshstead.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Webhooks;

public sealed record AvailableWebhookView(
    Guid Id,
    string Slug,
    string Name,
    string? Description,
    WebhookProviderKind Provider,
    IReadOnlyList<string> AllowedEvents);

public static class ListAvailableWebhooksEndpoint
{
    [Authorize]
    [WolverineGet("/api/webhooks")]
    public static async Task<IReadOnlyList<AvailableWebhookView>> GetAsync(
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore store,
        CancellationToken ct)
    {
        var list = await store.ListAvailableForCallerAsync(session, caller.OrgId, caller.Role == OrgRole.Admin, ct);
        return [.. list.Select(w => new AvailableWebhookView(
            w.Id, w.Slug, w.Name, w.Description, w.Provider, w.AllowedEvents ?? []))];
    }
}
