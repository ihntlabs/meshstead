using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

public static class ForgetLearnedEndpoint
{
    public static async Task<(ProblemDetails, LearnedMemory?)> LoadAsync(Guid id, [NotBody] Person caller, LearnedStore learned, CancellationToken ct)
    {
        var memory = await learned.FindUsableForPersonAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        return memory is not null ? (WolverineContinue.NoProblems, memory) : (Refusals.NotFound(), null);
    }

    /// <summary>Forgets a learned memory the caller can currently read: deletes it, re-links any predecessors, and records ForgottenSource per source.</summary>
    // Idiom deviation: FetchForExclusiveWriting runs in Delete rather than via [WriteAggregate] so LoadAsync's usability gate rejects
    // callers who cannot read the memory before acquiring the stream lock, and LearnedMemory is guarded by ReadPathTests;
    // closed or unusable under the lock returns ProblemDetails matching LoadAsync while success returns 204.
    [WolverineDelete("/api/me/learned/{id}")]
    public static async Task<IResult> Delete([NotBody] LearnedMemory memory, [NotBody] Person caller, IDocumentSession session,
        LearnedStore learned, TimeProvider clock, CancellationToken ct)
    {
        // A deleted chat's memory has no chat to lock: who knew it is fixed, so the check below is all there is.
        if (memory.KnownTo is null)
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(memory.ThreadId, ct);
            if (stream.Aggregate is not { Closed: false }) return TypedResults.Problem(Refusals.NotFound());
        }

        if (await learned.FindUsableForPersonAsync(session, new OrgId(caller.OrgId), new PersonId(caller.Id), memory.Id, ct) is not { } current)
            return TypedResults.Problem(Refusals.NotFound());

        await LearnedStore.ForgetAsync(session, current, clock.GetUtcNow(), ct);
        return TypedResults.NoContent();
    }
}
