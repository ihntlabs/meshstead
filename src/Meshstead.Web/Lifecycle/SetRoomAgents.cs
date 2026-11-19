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

/// <summary>The ids of the room's org's agents that have containers now: whether the room's machine has them before and after the change.</summary>
public sealed record OrgTickedAgents(IReadOnlySet<string> Ids);

public static class SetRoomAgentsEndpoint
{
    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as a 403 problem (another member) or a 404 problem (anyone else, a private room), each with the
    /// fixed RFC body (<see cref="Refusals"/>). The caller is the caller middleware's (<c>[NotBody] Person caller</c>). With the room, the
    /// ids of its org's agents that have containers (<see cref="OrgTickedAgents"/>).
    /// </summary>
    public static async Task<(ProblemDetails, Room?, OrgTickedAgents?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.ManagedAsync(roomId, caller, ct);
        if (room is null) return (problem, null, null);
        var ticked = await session.Query<AgentDefinition>().Where(a => a.OrgId == room.OrgId && a.MachineContainers).Select(a => a.Id).ToListAsync(ct);
        return (problem, room, new OrgTickedAgents(new HashSet<string>(ticked, StringComparer.Ordinal)));
    }

    /// <summary>After the gate: 400 when the body names an agent that does not exist in the caller's org (a query, so it stays here).</summary>
    public static async Task<ProblemDetails> ValidateAsync(RoomAgents agents, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct) is { } problem
            ? Refusals.BadRequest(problem)
            : WolverineContinue.NoProblems;

    /// <summary>
    /// Replaces a shared room's agents (each once), audited as <see cref="RoomEventKind.AgentsChanged"/> and announced with
    /// <see cref="LifecycleNotice.RoomChanged"/>, in the endpoint's one commit. When the change takes the room's last agent with
    /// containers out (the room's machine had them and no longer has), it also sends, in that commit, one <see cref="StopWorkspace"/>
    /// for the room's machine: the sandbox removes it, which ends what runs in it at once, as unticking that agent would; the next
    /// command makes it again without containers. Otherwise nothing is sent (adding a ticked agent needs none: the next request carries
    /// the room's new flag). 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/agents"), EmptyResponse]
    public static (RoomChange, LifecycleNotice, OutgoingMessages) Put(RoomAgents agents, [NotBody] Room room, [NotBody] OrgTickedAgents ticked,
        [NotBody] Person caller, TimeProvider clock)
    {
        var hadContainers = room.Agents.Any(ticked.Ids.Contains);
        room.Agents = agents.Distinct().ToList();
        OutgoingMessages stops = hadContainers && !room.Agents.Any(ticked.Ids.Contains) ? [new StopWorkspace(WorkspaceKey.ForRoom(room.Id))] : [];
        return (RoomChange.Of(room).Noted(RoomEventKind.AgentsChanged, caller.Id, null, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People), stops);
    }
}
