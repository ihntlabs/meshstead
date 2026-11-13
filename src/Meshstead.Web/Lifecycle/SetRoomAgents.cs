using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>The JSON array body of PUT /api/rooms/{id}/agents. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomAgents : List<string>;

public static class SetRoomAgentsEndpoint
{
    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as an empty 403 (another member) or 404 (anyone else, a private room).
    /// </summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, user, ct);

    /// <summary>After the gate: 400 when the body names an agent that does not exist in the caller's org (a query, so it stays here).</summary>
    public static async Task<IResult> ValidateAsync(RoomAgents agents, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct) is { } problem
            ? Results.Problem(statusCode: 400, title: problem)
            : WolverineContinue.Result();

    /// <summary>
    /// Replaces a shared room's agents (each once), audited as <see cref="RoomEventKind.AgentsChanged"/> and announced with
    /// <see cref="LifecycleNotice.RoomChanged"/>, in the endpoint's one commit. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/agents"), EmptyResponse]
    public static (RoomChange, LifecycleNotice) Put(RoomAgents agents, [NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        room.Agents = agents.Distinct().ToList();
        return (RoomChange.Of(room).Noted(RoomEventKind.AgentsChanged, caller.Id, null, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People));
    }
}
