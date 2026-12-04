using Marten;
using Meshstead.Boards;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Boards;

/// <summary>
/// Visibility gates for Kanban endpoints. A board whose scope the caller cannot see is indistinguishable
/// from a missing board (404), preventing cross-org or private-room board ID enumeration.
/// </summary>
internal static class BoardAccess
{
    public static async Task<(ProblemDetails, WorkBoard?)> LoadBoardAsync(
        Guid boardId,
        Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var board = await session.LoadAsync<WorkBoard>(boardId, ct);
        if (board is null || board.OrgId != caller.OrgId || board.Archived)
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!BoardStore.CanSee(board, new PersonId(caller.Id), org))
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, board);
    }

    public static async Task<(ProblemDetails, WorkBoard?, WorkCard?)> LoadCardAsync(
        Guid boardId,
        Guid cardId,
        Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, board) = await LoadBoardAsync(boardId, caller, session, snapshots, ct);
        if (board is null)
            return (problem, null, null);

        var card = await session.LoadAsync<WorkCard>(cardId, ct);
        if (card is null || card.OrgId != caller.OrgId || card.BoardId != board.Id)
            return (Refusals.NotFound(), null, null);

        return (WolverineContinue.NoProblems, board, card);
    }
}
