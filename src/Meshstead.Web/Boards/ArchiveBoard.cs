using Marten;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public static class ArchiveBoardEndpoint
{
    public static Task<(ProblemDetails, WorkBoard?)> LoadAsync(
        Guid boardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        BoardAccess.LoadBoardAsync(boardId, caller, session, snapshots, ct);

    [WolverineDelete("/api/boards/{boardId:guid}"), EmptyResponse]
    public static (Update<WorkBoard>, BoardChangedNotice) Delete([NotBody] Person caller, [NotBody] WorkBoard board, TimeProvider clock)
    {
        board.Archived = true;
        board.LiveNameKey = $"{board.NameKey}|{board.Id:N}";
        board.UpdatedAt = clock.GetUtcNow();
        return (Storage.Update(board), new BoardChangedNotice(board.OrgId, board.Id, BoardChangeKinds.BoardArchived));
    }
}
