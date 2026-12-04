using Marten;
using Meshstead.Boards;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record AssignCard(string? AssigneeId = null, AssigneeKind? AssigneeKind = null);

public static class AssignCardEndpoint
{
    public sealed record PreparedAssign(WorkCard Card, CardAssignee? Assignee);

    public static async Task<(ProblemDetails, PreparedAssign?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        AssignCard cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        BoardStore store,
        CancellationToken ct)
    {
        var (problem, _, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        if (card is null)
            return (problem, null);

        var kindStr = cmd?.AssigneeKind?.ToString().ToLowerInvariant();
        var (assignee, err) = await store.ResolveAssigneeAsync(caller.OrgId, cmd?.AssigneeId, kindStr, ct);
        if (err is not null)
            return (Refusals.BadRequest(err), null);

        return (WolverineContinue.NoProblems, new PreparedAssign(card, assignee));
    }

    [WolverinePut("/api/boards/{boardId:guid}/cards/{cardId:guid}/assignee")]
    public static (WorkCardView, Update<WorkCard>, BoardChangedNotice) Put(
        Guid boardId,
        Guid cardId,
        AssignCard cmd,
        [NotBody] Person caller,
        [NotBody] PreparedAssign prepared,
        TimeProvider clock)
    {
        BoardStore.ApplyAssign(prepared.Card, prepared.Assignee, CardActor.Person(caller.Id, caller.DisplayName), clock.GetUtcNow());
        return (
            WorkCardView.Of(prepared.Card),
            Storage.Update(prepared.Card),
            new BoardChangedNotice(prepared.Card.OrgId, prepared.Card.BoardId, BoardChangeKinds.CardAssigned, prepared.Card.Id));
    }
}
