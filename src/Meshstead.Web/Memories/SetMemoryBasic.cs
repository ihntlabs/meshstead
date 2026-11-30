using Marten;
using Marten.Patching;
using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>Shared in the person's rooms (<c>true</c>) or kept private.</summary>
public sealed record BasicInput(bool Basic);

/// <summary>Which store the flipped memory is in: a learned fact, or a note.</summary>
public sealed record MarkTarget(bool Learned);

public static class SetMemoryBasicEndpoint
{
    /// <summary>
    /// The memory's person alone, admin or not, and only while memory reach is "Where it was said": their own note, or a fact about
    /// them from their own private chat that they may still read. Anything else is the same 404 as an unknown id.
    /// </summary>
    public static async Task<(ProblemDetails, MarkTarget?)> LoadAsync(Guid id, [NotBody] Person caller, MemoryStore notes, LearnedStore learned,
        IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);
        if ((await snapshots.GetAsync(org, ct)).MemoryReachEveryone) return (Refusals.NotFound(), null);
        if (await notes.FindForAsync(org, person, id, ct) is { } note && MemoryStore.IsMarkableBy(note, person))
            return (WolverineContinue.NoProblems, new MarkTarget(Learned: false));
        if (await learned.FindUsableForPersonAsync(org, person, id, ct) is { } fact && LearnedStore.IsMarkableBy(fact, person))
            return (WolverineContinue.NoProblems, new MarkTarget(Learned: true));
        return (Refusals.NotFound(), null);
    }

    /// <summary>
    /// Flips one memory between shared in its person's rooms and private. A patch of the one field, so a memory forgotten meanwhile
    /// stays forgotten (it changes no row) and nothing else of it is written back.
    /// </summary>
    [WolverinePut("/api/me/known/{id}/basic")]
    public static IResult Put(Guid id, BasicInput input, [NotBody] MarkTarget target, IDocumentSession session)
    {
        if (target.Learned) session.Patch<LearnedMemory>(id).Set(m => m.Basic, input.Basic);
        else session.Patch<Memory>(id).Set(m => m.Basic, input.Basic);
        return TypedResults.NoContent();
    }
}
