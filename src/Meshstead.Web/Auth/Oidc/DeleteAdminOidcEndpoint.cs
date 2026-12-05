using Marten;
using Meshstead.Auth;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth.Oidc;

public static class DeleteAdminOidcEndpoint
{
    public static Task<OidcProviderConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/oidc"), EmptyResponse]
    public static IStorageAction<OidcProviderConfig> Delete([NotBody] OidcProviderConfig? existing) =>
        existing is null ? Storage.Nothing<OidcProviderConfig>() : Storage.Delete(existing);
}
