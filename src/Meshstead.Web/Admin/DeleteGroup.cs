using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record DeleteGroupContext(IReadOnlyList<AgentDefinition> Agents, IReadOnlyList<Room> Rooms);

public static class DeleteGroupEndpoint
{
    public static async Task<(ProblemDetails, OrgGroup?, DeleteGroupContext?)> LoadAsync(
        Guid groupId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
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
        await batch.Execute(ct);

        return (WolverineContinue.NoProblems, group, new DeleteGroupContext(await agentsRead, await roomsRead));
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
        return ops;
    }
}
