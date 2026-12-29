using Marten;
using Meshstead.Agents;
using Meshstead.Apps;
using Meshstead.Boards;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record DeleteGroupContext(
    IReadOnlyList<AgentDefinition> Agents,
    IReadOnlyList<Room> Rooms,
    IReadOnlyList<MeshsteadApp> Apps,
    IReadOnlyList<KnowledgeCollection> KnowledgeCollections,
    IReadOnlyList<WorkBoard> Boards);

public static class DeleteGroupEndpoint
{
    public static async Task<(ProblemDetails, OrgGroup?, DeleteGroupContext?)> LoadAsync(
        Guid groupId,
        [NotBody] Person caller,
        IQuerySession session,
        KnowledgeStore knowledge,
        CancellationToken ct)
    {
        var group = await session.LoadAsync<OrgGroup>(groupId, ct);
        if (group is null || group.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        var batch = session.CreateBatchQuery();
        var agentsRead = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.GroupIds.Contains(groupId))
            .ToList();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.GroupId == groupId && r.DeletingAt == null)
            .ToList();
        var appsRead = batch.Query<MeshsteadApp>()
            .Where(a => a.OrgId == caller.OrgId && a.GroupIds.Contains(groupId))
            .ToList();
        var boardsRead = batch.Query<WorkBoard>()
            .Where(b => b.OrgId == caller.OrgId && b.GroupId == groupId)
            .ToList();
        await batch.Execute(ct);

        var collections = await knowledge.ListByGroupAsync(session, caller.OrgId, groupId, ct);

        return (
            WolverineContinue.NoProblems,
            group,
            new DeleteGroupContext(
                await agentsRead,
                await roomsRead,
                await appsRead,
                collections,
                await boardsRead));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/groups/{groupId}"), EmptyResponse]
    public static IEnumerable<IMartenOp> Delete(
        [NotBody] OrgGroup group, [NotBody] DeleteGroupContext ctx)
    {
        List<IMartenOp> ops = [MartenOps.Delete<OrgGroup>(group.Id)];
        foreach (var agent in ctx.Agents)
        {
            agent.GroupIds.RemoveAll(id => id == group.Id);
            ops.Add(MartenOps.Store(agent));
        }
        foreach (var room in ctx.Rooms)
        {
            room.GroupId = null;
            room.OpenToGroup = false;
            ops.Add(MartenOps.Update(room));
        }
        foreach (var app in ctx.Apps)
        {
            app.GroupIds.RemoveAll(id => id == group.Id);
            ops.Add(MartenOps.Store(app));
        }
        foreach (var col in ctx.KnowledgeCollections)
        {
            col.GroupIds.RemoveAll(id => id == group.Id);
            ops.Add(MartenOps.Store(col));
        }
        foreach (var board in ctx.Boards)
        {
            board.GroupId = null;
            ops.Add(MartenOps.Update(board));
        }
        return ops;
    }
}
