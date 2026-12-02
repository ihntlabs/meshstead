using Marten;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class ArchiveRoomEndpoint
{
    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as a 403 problem (another member) or a 404 problem (anyone else, a private room), each with the
    /// fixed RFC body (<see cref="Refusals"/>). The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, caller, ct);

    /// <summary>
    /// Makes a shared room quiet. Nothing is hidden from anyone: no read looks at the flag. In the commit that sets it: the
    /// room is noted (a notice and an audit record), and cascaded are <see cref="RoomArchived"/> (waiting turns skipped,
    /// waiting cards declined), <see cref="StopWorkspace"/> for the room's container (tried once; the room is archived
    /// whether or not the sandbox answers) and <c>roomChanged</c> for open pages. A room that is already archived is left
    /// exactly as it is: no change and nothing sent. 204.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/archive"), EmptyResponse]
    public static (RoomChange?, OutgoingMessages) Post([NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        if (room.Archived) return (null, []);

        var now = clock.GetUtcNow();
        room.ArchivedAt = now;
        room.ArchivedBy = caller.Id;
        OutgoingMessages messages =
        [
            new RoomArchived(room.Id),
            LifecycleNotice.RoomChanged(room, room.People),
        ];
        foreach (var agent in room.Agents.Distinct(StringComparer.Ordinal))
            messages.Add(new StopWorkspace(WorkspaceKey.ForRoom(room.Id, agent)));
        return (RoomChange.Of(room).Noted(RoomEventKind.Archived, caller.Id, null, now), messages);
    }
}
