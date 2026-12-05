using Marten;
using Meshstead.ApiKeys;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.ApiKeys;

public static class RevokeApiKeyEndpoint
{
    public static async Task<(ProblemDetails, PersonalApiKey?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var key = await session.LoadAsync<PersonalApiKey>(id, ct);
        if (key is null || key.OrgId != caller.OrgId || key.PersonId != caller.Id || key.RevokedAt is not null)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, key);
    }

    [WolverineDelete("/api/me/api-keys/{id}"), EmptyResponse]
    public static IStorageAction<PersonalApiKey> Delete(
        [NotBody] PersonalApiKey key,
        TimeProvider clock)
    {
        key.RevokedAt = clock.GetUtcNow();
        return Storage.Store(key);
    }
}
