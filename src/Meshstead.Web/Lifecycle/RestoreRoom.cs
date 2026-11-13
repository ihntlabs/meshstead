using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class RestoreRoomEndpoint
{
    /// <summary>
    /// Brings an archived room back as it was, behind <see cref="RoomAccess.ManagedRoomAsync"/> (the owner or any admin; 403
    /// for another member, 404 for anyone else and for a private room). The room is noted and open pages told. Nothing is
    /// started again: the workspace's container starts on demand, and cards and turns that ended stay ended. A room that
    /// is not archived is left exactly as it is. 204.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/restore")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid roomId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);
        if (!room.Archived) return (Results.NoContent(), none);

        room.ArchivedAt = null;
        room.ArchivedBy = null;
        session.Store(room);
        RoomRecords.Note(session, room, RoomEventKind.Restored, caller.Id, null, clock.GetUtcNow());
        return (Results.NoContent(),
            [new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, room.People))]);
    }
}
