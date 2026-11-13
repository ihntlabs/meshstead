using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class ArchiveRoomEndpoint
{
    /// <summary>
    /// Makes a shared room quiet, behind <see cref="RoomAccess.ManagedRoomAsync"/> (the owner or any admin; 403 for another
    /// member, 404 for anyone else and for a private room). Nothing is hidden from anyone: no read looks at the flag. In the
    /// commit that sets it: the room is noted (a notice and an audit record), and cascaded are <see cref="RoomArchived"/>
    /// (waiting turns skipped, waiting cards declined), <see cref="StopWorkspace"/> for the room's container (tried once; the
    /// room is archived whether or not the sandbox answers) and <c>roomChanged</c> for open pages. A room that is already
    /// archived is left exactly as it is. 204.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/archive")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid roomId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);
        if (room.Archived) return (Results.NoContent(), none);

        var now = clock.GetUtcNow();
        room.ArchivedAt = now;
        room.ArchivedBy = caller.Id;
        session.Store(room);
        RoomRecords.Note(session, room, RoomEventKind.Archived, caller.Id, null, now);
        return (Results.NoContent(),
        [
            new RoomArchived(room.Id),
            new StopWorkspace(WorkspaceKey.ForRoom(room.Id)),
            new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, room.People)),
        ]);
    }
}
