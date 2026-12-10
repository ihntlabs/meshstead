using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.OAuth;

[Authorize(Policy = Policies.Admin)]
public static class DeleteAdminOAuthClientEndpoint
{
    public sealed record PreparedDelete(OAuthAppDescriptor Descriptor, OAuthClientsConfig? Config);

    public static async Task<(ProblemDetails, PreparedDelete?)> LoadAsync(
        string provider,
        [NotBody] Person caller,
        IQuerySession session,
        IOAuthAppCatalog catalog,
        CancellationToken ct)
    {
        if (!catalog.TryGet(provider, out var descriptor) || descriptor is null)
            return (Refusals.NotFound(), null);

        var config = await session.LoadAsync<OAuthClientsConfig>(caller.OrgId, ct);
        return (WolverineContinue.NoProblems, new PreparedDelete(descriptor, config));
    }

    [WolverineDelete("/api/admin/oauth-clients/{provider}")]
    public static (OAuthClientAdminView, IStorageAction<OAuthClientsConfig>, IStorageAction<OrgAudit>) Delete(
        [NotBody] Person caller,
        [NotBody] PreparedDelete prepared,
        IOptions<OAuthClientFallbackOptions> fallback,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var cfg = prepared.Config;
        IStorageAction<OAuthClientsConfig> configOp = Storage.Nothing<OAuthClientsConfig>();
        IStorageAction<OrgAudit> auditOp = Storage.Nothing<OrgAudit>();
        if (cfg is not null && cfg.EntryOf(prepared.Descriptor.Id) is not null)
        {
            cfg.SetEntry(prepared.Descriptor.Id, null);
            cfg.UpdatedAt = clock.GetUtcNow();
            configOp = Storage.Update(cfg);
            auditOp = Storage.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.OAuthClientsUpdated, caller.Id, clock.GetUtcNow()));
        }

        var view = OAuthAdminViewBuilder.BuildOne(
            prepared.Descriptor,
            null,
            fallback.Value.EntryOf(prepared.Descriptor.Id),
            publicUrl);
        return (view, configOp, auditOp);
    }
}
