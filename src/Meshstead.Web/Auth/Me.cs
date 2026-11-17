using Marten;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public static class MeEndpoint
{
    /// <summary>
    /// The signed-in person and their org's name. The caller is the caller middleware's (<c>[NotBody] Person caller</c>, from the
    /// principal); the org is read here, as the other list reads do (an org that is gone reads as an empty name, as before).
    /// </summary>
    [WolverineGet("/api/me")]
    public static async Task<MeResponse> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        return new MeResponse(caller.Id, caller.DisplayName, caller.Role, org?.Name ?? "");
    }
}
