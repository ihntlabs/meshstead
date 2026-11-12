using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class LeaveRoomEndpoint
{
    public const string LastPersonTitle = "You're the last person here. Delete the room instead.";

    /// <summary>
    /// A member leaves a shared room, archived or not, and loses its history at once. 404 when they are not in it, or for
    /// a private room (it belongs to the pair). 409 for the last person (they delete it instead) and for the owner (they
    /// hand it on first). Audited as a people change by the one leaving. 204.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/leave")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid roomId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is not { Kind: RoomKind.Shared } room) return (Results.NotFound(), none);

        // The last person first: an owner alone in the room has no one to hand it to.
        if (room.People.Count == 1) return (Results.Problem(statusCode: 409, title: LastPersonTitle), none);
        if (room.Owner == caller.Id) return (Results.Problem(statusCode: 409, title: SetRoomPeopleEndpoint.HandOnFirstTitle), none);

        var before = room.People.ToList();
        RoomOwnership.Remove(room, caller.Id);
        session.Store(room);
        RoomRecords.Note(session, room, RoomEventKind.PeopleChanged, caller.Id, caller.Id, clock.GetUtcNow());

        var cascade = new OutgoingMessages
        {
            new RoomPeopleChanged(room.Id, [caller.Id]),
            new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, before)),
        };
        return (Results.NoContent(), cascade);
    }
}
