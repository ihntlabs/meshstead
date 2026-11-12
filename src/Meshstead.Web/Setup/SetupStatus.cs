using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Setup;

public sealed record SetupStatus(bool NeedsSetup);

public static class SetupStatusEndpoint
{
    [AllowAnonymous]
    [WolverineGet("/api/setup/status")]
    public static async Task<SetupStatus> Get(IQuerySession session, CancellationToken ct) =>
        new(!await session.Query<Organization>().AnyAsync(ct));
}
