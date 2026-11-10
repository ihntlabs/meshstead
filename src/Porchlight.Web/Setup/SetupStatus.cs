using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Circles;
using Wolverine.Http;

namespace Porchlight.Web.Setup;

public sealed record SetupStatus(bool NeedsSetup);

public static class SetupStatusEndpoint
{
    [AllowAnonymous]
    [WolverineGet("/api/setup/status")]
    public static async Task<SetupStatus> Get(IQuerySession session, CancellationToken ct) =>
        new(!await session.Query<Circle>().AnyAsync(ct));
}
