using Marten;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Skills;

public static class ListThreadSkillChangesEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): someone not in the
    /// chat's room now, a deleted chat and none at all are each a 404 problem with the fixed RFC body, read no skill. Otherwise the
    /// changes the agent made in the chat's turns, of skills the caller would see (<see cref="SkillStore.ThreadChangesForViewerAsync"/>).
    /// The caller is the caller middleware's.
    /// </summary>
    public static async Task<(ProblemDetails, IReadOnlyList<SeenChange>?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session,
        CancellationToken ct)
    {
        var (gate, _, _) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null);
        return (gate, await SkillStore.ThreadChangesForViewerAsync(session, threadId, caller, ct));
    }

    /// <summary>The chat's skill notices, oldest first, as the live ones were: after a reload, with whether each was undone.</summary>
    [WolverineGet("/api/threads/{threadId}/skill-changes")]
    public static IReadOnlyList<ThreadSkillChange> Get([NotBody] IReadOnlyList<SeenChange> changes, [NotBody] Person caller) =>
        [.. changes.Select(c => SkillViews.Notice(c, caller))];
}
