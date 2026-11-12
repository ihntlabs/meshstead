using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>The JSON array body of PUT /api/rooms/{id}/agents. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomAgents : List<string>;

public static class SetRoomAgentsEndpoint
{
    /// <summary>
    /// Replaces a shared room's agents, behind <see cref="RoomAccess.ManagedRoomAsync"/> (the owner or any admin; 403 for
    /// another member, 404 for anyone else and for a private room). 400 when it names an agent that does not exist in the
    /// room's org. Audited as <see cref="RoomEventKind.AgentsChanged"/> and announced with
    /// <see cref="HubRoomNotifier.RoomChanged"/>. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/agents")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid roomId, RoomAgents agents, ClaimsPrincipal user, IDocumentSession session,
        TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);

        if (await RoomRules.CheckAgentsAsync(session, caller.OrgId, agents, ct) is { } problem)
            return (Results.Problem(statusCode: 400, title: problem), none);

        room.Agents = agents.Distinct().ToList();
        session.Store(room);
        RoomRecords.Note(session, room, RoomEventKind.AgentsChanged, caller.Id, null, clock.GetUtcNow());
        return (Results.NoContent(), [new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, room.People))]);
    }
}
