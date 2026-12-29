using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Delivery;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record AssignCard(string? AssigneeId = null, AssigneeKind? AssigneeKind = null);

public static class AssignCardEndpoint
{
    public sealed record PreparedAssign(
        WorkBoard Board,
        WorkCard Card,
        CardAssignee? Assignee,
        IReadOnlyList<WorkCardCommentRecord> Comments);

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
        var (problem, board, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        if (board is null || card is null)
            return (problem, null);

        var kindStr = cmd?.AssigneeKind?.ToString().ToLowerInvariant();
        var (assignee, err) = await store.ResolveAssigneeAsync(caller.OrgId, cmd?.AssigneeId, kindStr, ct);
        if (err is not null)
            return (Refusals.BadRequest(err), null);
        if (assignee is { Kind: AssigneeKind.Agent })
        {
            var agent = await session.LoadAsync<AgentDefinition>(assignee.Id, ct);
            if (agent is { OwnerPersonId: not null } && agent.OwnerPersonId != caller.Id)
                return (Refusals.BadRequest($"Agent '{assignee.Id}' was not found."), null);
            if (agent is { IsPersonalExternal: true })
                return (Refusals.BadRequest(RoomRules.PersonalExternalBoardRefusal), null);
        }

        var comments = await BoardStore.LoadCommentsForCardAsync(session, card.Id, ct);
        return (WolverineContinue.NoProblems, new PreparedAssign(board, card, assignee, comments));
    }

    [WolverinePut("/api/boards/{boardId:guid}/cards/{cardId:guid}/assignee")]
    public static (WorkCardView, Update<WorkCard>, OutgoingMessages) Put(
        Guid boardId,
        Guid cardId,
        AssignCard cmd,
        [NotBody] Person caller,
        [NotBody] PreparedAssign prepared,
        TimeProvider clock)
    {
        var previousAssignee = prepared.Card.Assignee;
        var now = clock.GetUtcNow();
        BoardStore.ApplyAssign(prepared.Card, prepared.Assignee, CardActor.Person(caller.Id, caller.DisplayName), now);
        var cascade = new OutgoingMessages
        {
            new BoardChangedNotice(prepared.Card.OrgId, prepared.Card.BoardId, BoardChangeKinds.CardAssigned, prepared.Card.Id),
        };
        if (prepared.Board.AutoDispatch
            && prepared.Card.Column == CardColumn.Ready
            && prepared.Card.Assignee?.Kind == AssigneeKind.Agent)
        {
            cascade.Add(new DispatchCard(prepared.Card.Id, prepared.Card.BoardId, caller.Id, Manual: false));
        }
        if (!BoardStore.IsSameAssignee(previousAssignee, prepared.Assignee)
            && BoardStore.TryParsePersonAssignee(prepared.Assignee, out var assigneePersonId)
            && assigneePersonId != caller.Id)
        {
            cascade.Add(new RequestBoardCardDelivery(
                prepared.Card.OrgId,
                prepared.Board.Id,
                prepared.Card.Id,
                assigneePersonId,
                caller.Id.ToString(),
                caller.DisplayName,
                DeliveryKind.BoardCardAssigned,
                $"board-assign:{prepared.Card.Id:N}:{now.ToUnixTimeMilliseconds()}:{assigneePersonId:N}",
                prepared.Card.Title,
                prepared.Card.Number,
                $"{prepared.Board.Name}: {prepared.Card.Title}"));
        }
        return (WorkCardView.Of(prepared.Card, prepared.Comments), Storage.Update(prepared.Card), cascade);
    }
}
