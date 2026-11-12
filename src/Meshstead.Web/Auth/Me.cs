using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class MeEndpoint
{
    [WolverineGet("/api/me")]
    public static async Task<MeResponse> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var person = await session.LoadCallerAsync(user, ct);
        var org = await session.LoadAsync<Organization>(person.OrgId, ct);
        return new MeResponse(person.Id, person.DisplayName, person.Role, org?.Name ?? "");
    }
}
