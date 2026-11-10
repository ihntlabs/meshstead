using System.Security.Claims;
using Marten;
using Porchlight.Circles;
using Wolverine.Http;

namespace Porchlight.Web.Auth;

public static class MeEndpoint
{
    [WolverineGet("/api/me")]
    public static async Task<MeResponse> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var person = await session.LoadCallerAsync(user, ct);
        var circle = await session.LoadAsync<Circle>(person.CircleId, ct);
        return new MeResponse(person.Id, person.DisplayName, person.Role, circle?.Name ?? "");
    }
}
