using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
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
    public static async Task<(IResult, OutgoingMessages)> Delete(
        [NotBody] LearnedMemory memory,
        [NotBody] Person caller,
        IDocumentSession session,
        LearnedStore learned,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(memory.ThreadId, ct);
        if (stream.Aggregate is not { Closed: false }) return (TypedResults.Problem(Refusals.NotFound()), []);

        if (await learned.FindUsableForPersonAsync(session, new OrgId(caller.OrgId), new PersonId(caller.Id), memory.Id, ct) is not { } current)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        await LearnedStore.ForgetAsync(session, current, clock.GetUtcNow(), ct);

        var outgoing = new OutgoingMessages();
        var extConfig = await session.LoadAsync<ExternalMemoryConfig>(current.OrgId, ct);
        if (extConfig is { ProviderKind: not ExternalMemoryProviderKind.None })
        {
            var orgSnap = await snapshots.GetAsync(new OrgId(current.OrgId), ct);
            var audience = new HashSet<PersonId> { new(caller.Id) };
            if (Scope.TryParse(current.Home, out var parsed) && parsed.Kind == ScopeKind.Room && Guid.TryParse(parsed.Id, out var roomId))
            {
                if (await session.LoadAsync<Room>(roomId, ct) is { } room)
                    audience = [.. room.People.Select(p => new PersonId(p))];
            }
            var target = ExternalMemoryBankResolver.ResolveTarget(
                current.OrgId,
                current.Home,
                current.Agent,
                ExternalMemoryBankResolver.CommonGroupIds(audience, orgSnap));
            if (target is not null)
            {
                outgoing.Add(new ForgetExternalMemory(
                    current.OrgId,
                    target.ScopeKey,
                    [ExternalMemoryDocumentId.ForLearned(current.Id)],
                    AgentId: target.AgentId,
                    PersonId: target.PersonId,
                    RoomId: target.RoomId,
                    IsPrivateChat: target.IsPrivateChat,
                    SharedAgentMemory: target.SharedAgentMemory,
                    ExcludePrivateWritesFromShared: target.ExcludePrivateWritesFromShared,
                    AudienceGroupIds: target.AudienceGroupIds));
            }
        }

        return (TypedResults.NoContent(), outgoing);
    }
}
