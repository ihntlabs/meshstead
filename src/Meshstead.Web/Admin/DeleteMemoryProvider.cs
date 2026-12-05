using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class DeleteMemoryProviderEndpoint
{
    public static Task<ExternalMemoryConfig?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<ExternalMemoryConfig>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/memory-provider"), EmptyResponse]
    public static IStorageAction<ExternalMemoryConfig> Delete([NotBody] ExternalMemoryConfig? existing) =>
        existing is null ? Storage.Nothing<ExternalMemoryConfig>() : Storage.Delete(existing);
}
