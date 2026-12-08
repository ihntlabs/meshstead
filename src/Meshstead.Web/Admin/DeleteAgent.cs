using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record AgentSharedRooms(IReadOnlyList<Room> Rooms, IReadOnlySet<string> AgentsWithContainers);

public static class DeleteAgentEndpoint
{
    public static async Task<(ProblemDetails, AgentDefinition?, AgentSharedRooms?)> LoadAsync(
        string id,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null && r.Agents.Contains(agent.Id))
            .ToListAsync(ct);

        HashSet<string> withContainers = new(StringComparer.Ordinal);
        if (agent.MachineContainers && rooms.Count > 0)
        {
            var otherIds = rooms.SelectMany(r => r.Agents)
                .Where(a => !string.Equals(a, agent.Id, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (otherIds.Count > 0)
            {
                var others = await session.LoadManyAsync<AgentDefinition>(ct, otherIds);
                foreach (var o in others)
                    if (o.MachineContainers) withContainers.Add(o.Id);
            }
        }

        return (WolverineContinue.NoProblems, agent, new AgentSharedRooms(rooms, withContainers));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/agents/{id}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete(
        [NotBody] AgentDefinition agent,
        [NotBody] Person caller,
        [NotBody] AgentSharedRooms sharedRooms,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (agent.ArchivedAt is null)
            agent.ArchivedAt = now;

        List<IMartenOp> ops = [MartenOps.Store(agent)];
        var cascade = new OutgoingMessages();

        foreach (var room in sharedRooms.Rooms)
        {
            room.Agents.RemoveAll(a => string.Equals(a, agent.Id, StringComparison.Ordinal));
            if (!room.FormerAgents.Contains(agent.Id, StringComparer.Ordinal))
                room.FormerAgents.Add(agent.Id);

            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.AgentsChanged,
                Actor = caller.Id,
                At = now,
            }));
            if (room.Agents.Count == 0 || (agent.MachineContainers && !room.Agents.Any(a => sharedRooms.AgentsWithContainers.Contains(a))))
                cascade.Add(new StopWorkspace(WorkspaceKey.ForRoom(room.Id)));
            cascade.Add(LifecycleNotice.RoomChanged(room, room.People));
        }

        return (ops, cascade);
    }
}
