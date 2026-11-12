using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record PersonSummary(Guid Id, string DisplayName, OrgRole Role);

public static class ListPeopleEndpoint
{
    [WolverineGet("/api/people")]
    public static async Task<IReadOnlyList<PersonSummary>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var people = await session.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .OrderBy(p => p.DisplayName)
            .ToListAsync(ct);
        return people.Select(p => new PersonSummary(p.Id, p.DisplayName, p.Role)).ToList();
    }
}
