using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Memories;

public static class DeleteMyMemoryEndpoint
{
    public static async Task<(ProblemDetails, Memory?)> LoadAsync(Guid id, [NotBody] Person caller, MemoryStore memories, CancellationToken ct)
    {
        return await memories.FindForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct) is { } memory
            ? (WolverineContinue.NoProblems, memory) : (Refusals.NotFound(), null);
    }

    /// <summary>Forgets one of the caller's own memories.</summary>
    [WolverineDelete("/api/me/memories/{id}"), EmptyResponse]
    public static IMartenOp Delete([NotBody] Memory memory) => MartenOps.Delete(memory);
}
