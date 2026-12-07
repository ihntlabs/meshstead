using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public static class ReactivatePersonEndpoint
{
    public static async Task<(ProblemDetails, TargetPerson?)> LoadAsync(
        Guid personId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var target = await session.LoadAsync<Person>(personId, ct);
        if (target is null || target.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, new TargetPerson(target));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/people/{personId}/reactivate"), EmptyResponse]
    public static IStorageAction<Person> Post([NotBody] TargetPerson target)
    {
        target.Value.DisabledAt = null;
        return Storage.Store(target.Value);
    }
}
