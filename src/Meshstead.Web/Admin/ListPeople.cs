using Marten;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record PersonSummary(
    Guid Id,
    string DisplayName,
    OrgRole Role,
    DateTimeOffset? DisabledAt = null,
    DateTimeOffset? ErasedAt = null);

public static class ListPeopleEndpoint
{
    /// <summary>The org's people, by name. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).</summary>
    [WolverineGet("/api/people")]
    public static async Task<IReadOnlyList<PersonSummary>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var people = await session.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .OrderBy(p => p.DisplayName)
            .ToListAsync(ct);
        return people.Select(p => new PersonSummary(p.Id, p.DisplayName, p.Role, p.DisabledAt, p.ErasedAt)).ToList();
    }
}
