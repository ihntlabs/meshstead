using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Memories;

public static class DeleteMyMemoryEndpoint
{
    public static async Task<(ProblemDetails, Memory?, ForgetExternalMemory?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        MemoryStore memories,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        if (await memories.FindForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct) is not { } memory)
            return (Refusals.NotFound(), null, null);

        ForgetExternalMemory? forget = null;
        var extConfig = await session.LoadAsync<ExternalMemoryConfig>(caller.OrgId, ct);
        if (extConfig is { ProviderKind: not ExternalMemoryProviderKind.None })
        {
            var orgSnap = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
            var audienceGroups = ExternalMemoryBankResolver.CommonGroupIds(new HashSet<PersonId> { new(caller.Id) }, orgSnap);
            var target = ExternalMemoryBankResolver.ResolveTarget(
                memory.OrgId,
                memory.Scope,
                memory.Agent,
                audienceGroups);
            if (target is not null)
            {
                forget = new ForgetExternalMemory(
                    memory.OrgId,
                    target.ScopeKey,
                    [ExternalMemoryDocumentId.ForNote(memory.Id)],
                    AgentId: target.AgentId,
                    PersonId: target.PersonId,
                    RoomId: target.RoomId,
                    IsPrivateChat: target.IsPrivateChat,
                    SharedAgentMemory: target.SharedAgentMemory,
                    ExcludePrivateWritesFromShared: target.ExcludePrivateWritesFromShared,
                    AudienceGroupIds: target.AudienceGroupIds);
            }
        }

        return (WolverineContinue.NoProblems, memory, forget);
    }

    /// <summary>Forgets one of the caller's own memories.</summary>
    [WolverineDelete("/api/me/memories/{id}"), EmptyResponse]
    public static (IMartenOp, OutgoingMessages) Delete([NotBody] Memory memory, [NotBody] ForgetExternalMemory? forget) =>
        (MartenOps.Delete(memory), forget is null ? [] : [forget]);
}
