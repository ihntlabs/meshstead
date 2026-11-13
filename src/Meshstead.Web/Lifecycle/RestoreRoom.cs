using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class RestoreRoomEndpoint
{
    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as an empty 403 (another member) or 404 (anyone else, a private room).
    /// </summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, user, ct);

    /// <summary>
    /// Brings an archived room back as it was. The room is noted and open pages told. Nothing is started again: the
    /// workspace's container starts on demand, and cards and turns that ended stay ended. A room that is not archived is
    /// left exactly as it is: no change and nothing sent. 204.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/restore"), EmptyResponse]
    public static (RoomChange?, OutgoingMessages) Post([NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        if (!room.Archived) return (null, []);

        room.ArchivedAt = null;
        room.ArchivedBy = null;
        return (RoomChange.Of(room).Noted(RoomEventKind.Restored, caller.Id, null, clock.GetUtcNow()),
            [LifecycleNotice.RoomChanged(room, room.People)]);
    }
}
