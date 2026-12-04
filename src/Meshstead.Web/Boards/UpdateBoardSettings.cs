using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Messages;
using Meshstead.Orgs;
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
    bool DenyAndCarryOn = false);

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
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Board settings payload is required.");

        if (!string.IsNullOrWhiteSpace(cmd.ReviewerAgentId))
        {
            var reviewer = await session.LoadAsync<AgentDefinition>(cmd.ReviewerAgentId.Trim(), ct);
            if (reviewer is null || reviewer.OrgId != board.OrgId)
                return Refusals.BadRequest("Selected reviewer agent was not found.");
        }

        if (!string.IsNullOrWhiteSpace(cmd.CoordinatorAgentId))
        {
            var coordinator = await session.LoadAsync<AgentDefinition>(cmd.CoordinatorAgentId.Trim(), ct);
            if (coordinator is null || coordinator.OrgId != board.OrgId)
                return Refusals.BadRequest("Selected coordinator agent was not found.");
        }

        var err = BoardStore.ApplySettings(
            board,
            cmd.AutoDispatch,
            cmd.ReviewerAgentId,
            cmd.CoordinatorAgentId,
            cmd.MaxConcurrentDispatches,
            cmd.MaxHandoffsPerCard,
            cmd.DenyAndCarryOn,
            clock.GetUtcNow());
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
