using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Boards;

public sealed record UpdateBoardSettings(
    bool AutoDispatch = true,
    string? ReviewerAgentId = null,
    string? CoordinatorAgentId = null,
    int MaxConcurrentDispatches = 2,
    int MaxHandoffsPerCard = 6,
    bool DenyAndCarryOn = false,
    Guid? WorkflowRoomId = null,
    bool AllowCodeShip = false);

public static class UpdateBoardSettingsEndpoint
{
    public static async Task<(ProblemDetails, WorkBoard?)> LoadAsync(
        Guid boardId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        await BoardAccess.LoadBoardAsync(boardId, caller, session, snapshots, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        UpdateBoardSettings? cmd,
        [NotBody] WorkBoard board,
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Board settings payload is required.");

        if (!string.IsNullOrWhiteSpace(cmd.ReviewerAgentId))
        {
            var reviewer = await session.LoadAsync<AgentDefinition>(cmd.ReviewerAgentId.Trim(), ct);
            if (reviewer is null || reviewer.OrgId != board.OrgId
                || (reviewer.OwnerPersonId is { } revOwner && revOwner != caller.Id))
                return Refusals.BadRequest("Selected reviewer agent was not found.");
            if (reviewer.IsPersonalExternal)
                return Refusals.BadRequest(RoomRules.PersonalExternalBoardRefusal);
        }

        if (!string.IsNullOrWhiteSpace(cmd.CoordinatorAgentId))
        {
            var coordinator = await session.LoadAsync<AgentDefinition>(cmd.CoordinatorAgentId.Trim(), ct);
            if (coordinator is null || coordinator.OrgId != board.OrgId
                || (coordinator.OwnerPersonId is { } coordOwner && coordOwner != caller.Id))
                return Refusals.BadRequest("Selected coordinator agent was not found.");
            if (coordinator.IsPersonalExternal)
                return Refusals.BadRequest(RoomRules.PersonalExternalBoardRefusal);
        }

        if (cmd.WorkflowRoomId is { } wfRoomId)
        {
            var wfRoom = await session.LoadAsync<Room>(wfRoomId, ct);
            if (wfRoom is null || wfRoom.OrgId != board.OrgId || wfRoom.Kind != RoomKind.Shared
                || wfRoom.Gone || wfRoom.Archived || !wfRoom.People.Contains(caller.Id))
            {
                return Refusals.BadRequest("Selected workflow room was not found.");
            }
        }

        var err = BoardStore.ApplySettings(
            board,
            cmd.AutoDispatch,
            cmd.ReviewerAgentId,
            cmd.CoordinatorAgentId,
            cmd.MaxConcurrentDispatches,
            cmd.MaxHandoffsPerCard,
            cmd.DenyAndCarryOn,
            clock.GetUtcNow(),
            cmd.WorkflowRoomId,
            cmd.AllowCodeShip);
        return err is null ? WolverineContinue.NoProblems : Refusals.BadRequest(err);
    }

    [WolverinePut("/api/boards/{boardId:guid}/settings")]
    public static (BoardWorkflowSettingsView, Update<WorkBoard>, BoardChangedNotice) Put(
        Guid boardId,
        UpdateBoardSettings cmd,
        [NotBody] WorkBoard board) =>
        (
            BoardWorkflowSettingsView.Of(board),
            Storage.Update(board),
            new BoardChangedNotice(board.OrgId, board.Id, BoardChangeKinds.BoardUpdated));
}
