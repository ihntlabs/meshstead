using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Boards;

public static class DeleteCardEndpoint
{
    public static async Task<(ProblemDetails, WorkCard?)> LoadAsync(
        Guid boardId,
        Guid cardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, _, card) = await BoardAccess.LoadCardAsync(boardId, cardId, caller, session, snapshots, ct);
        return (problem, card);
    }

    [WolverineDelete("/api/boards/{boardId:guid}/cards/{cardId:guid}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, BoardChangedNotice, CardDeleted) Delete([NotBody] Person caller, [NotBody] WorkCard card) =>
    (
        [
            MartenOps.Delete(card),
            MartenOps.DeleteWhere<WorkCardCommentRecord>(c => c.CardId == card.Id),
        ],
        new BoardChangedNotice(card.OrgId, card.BoardId, BoardChangeKinds.CardDeleted, card.Id),
        new CardDeleted(card.Id));
}
