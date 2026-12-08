using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Meshstead.Sandbox.Protocol;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>The JSON array body of PUT /api/rooms/{id}/agents. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomAgents : List<string>;

/// <summary>Which agents involved in a room update have <see cref="AgentDefinition.MachineContainers"/> enabled.</summary>
public sealed record RoomAgentContainers(IReadOnlySet<string> AgentsWithContainers);

public static class SetRoomAgentsEndpoint
{
    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as a 403 problem (another member) or a 404 problem (anyone else, a private room), each with the
    /// fixed RFC body (<see cref="Refusals"/>). The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<(ProblemDetails, Room?, RoomAgentContainers?)> LoadAsync(Guid roomId, RoomAgents agents,
        [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (gate, room) = await session.ManagedAsync(roomId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems) || room is null)
            return (gate, null, null);

        var ids = room.Agents.Concat(agents).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return (WolverineContinue.NoProblems, room, new RoomAgentContainers(new HashSet<string>(StringComparer.Ordinal)));

        var defs = await session.LoadManyAsync<AgentDefinition>(ct, ids);
        var withContainers = defs.Where(d => d.MachineContainers).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        return (WolverineContinue.NoProblems, room, new RoomAgentContainers(withContainers));
    }

    /// <summary>After the gate: 400 when the body names an agent that does not exist in the caller's org; 403 when a non-admin lacks group access.</summary>
    public static async Task<ProblemDetails> ValidateAsync(RoomAgents agents, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await RoomRules.CheckAgentsForCallerAsync(session, caller, agents, ct) is { } problem
            ? new ProblemDetails { Status = problem.Status, Title = problem.Title }
            : WolverineContinue.NoProblems;

    /// <summary>
    /// Replaces a shared room's agents (each once), audited as <see cref="RoomEventKind.AgentsChanged"/> and announced with
    /// <see cref="LifecycleNotice.RoomChanged"/>, in the endpoint's one commit. Any removed agent is recorded in
    /// <see cref="Room.FormerAgents"/> so room deletion also cleans up any legacy per-agent workspace; re-adding an agent removes
    /// it from <see cref="Room.FormerAgents"/>. The room's shared workspace container is stopped (<see cref="StopWorkspace"/>)
    /// when the room becomes empty or when removing an agent drops its effective <see cref="AgentDefinition.MachineContainers"/>
    /// flag from true to false. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/agents"), EmptyResponse]
    public static (RoomChange, LifecycleNotice, OutgoingMessages) Put(RoomAgents agents, [NotBody] Room room,
        [NotBody] RoomAgentContainers containers, [NotBody] Person caller, TimeProvider clock)
    {
        var next = agents.Distinct(StringComparer.Ordinal).ToList();
        var removed = room.Agents.Where(a => !next.Contains(a, StringComparer.Ordinal)).ToList();
        var hadContainers = room.Agents.Any(a => containers.AgentsWithContainers.Contains(a));
        var hasContainers = next.Any(a => containers.AgentsWithContainers.Contains(a));
        foreach (var a in removed)
            if (!room.FormerAgents.Contains(a, StringComparer.Ordinal)) room.FormerAgents.Add(a);
        room.FormerAgents.RemoveAll(a => next.Contains(a, StringComparer.Ordinal));
        room.Agents = next;
        OutgoingMessages stops = next.Count == 0 || (removed.Count > 0 && hadContainers && !hasContainers)
            ? [new StopWorkspace(WorkspaceKey.ForRoom(room.Id))]
            : [];
        return (RoomChange.Of(room).Noted(RoomEventKind.AgentsChanged, caller.Id, null, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People), stops);
    }
}
