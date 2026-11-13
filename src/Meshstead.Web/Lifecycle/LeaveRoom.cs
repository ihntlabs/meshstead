using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class LeaveRoomEndpoint
{
    public const string LastPersonTitle = "You're the last person here. Delete the room instead.";

    /// <summary>The member gate (<see cref="RoomAccess.MemberAsync"/>): a continue for someone in the room, otherwise an empty 404.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, user, ct);

    /// <summary>
    /// After the gate, in this order: 404 for a private room (it belongs to the pair); 409 for the last person (they delete
    /// it instead: an owner alone in the room has no one to hand it to); 409 for the owner (they hand it on first).
    /// </summary>
    public static IResult Validate([NotBody] Room room, [NotBody] Person caller)
    {
        if (room.Kind != RoomKind.Shared) return Results.NotFound();
        if (room.People.Count == 1) return Results.Problem(statusCode: 409, title: LastPersonTitle);
        if (room.Owner == caller.Id) return Results.Problem(statusCode: 409, title: SetRoomPeopleEndpoint.HandOnFirstTitle);
        return WolverineContinue.Result();
    }

    /// <summary>
    /// A member leaves a shared room, archived or not, and loses its history at once. Audited as a people change by the one
    /// leaving, in the endpoint's one commit; the leaver is told by <see cref="RoomPeopleChanged"/>, and open pages, the
    /// leaver's too, by <see cref="LifecycleNotice.RoomChanged"/>. 204.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/leave"), EmptyResponse]
    public static (RoomChange, OutgoingMessages) Post([NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        List<Guid> before = [.. room.People]; // a copy: the leaver is taken out below, and must still hear of it
        RoomOwnership.Remove(room, caller.Id);
        return (RoomChange.Of(room).Noted(RoomEventKind.PeopleChanged, caller.Id, caller.Id, clock.GetUtcNow()),
        [
            new RoomPeopleChanged(room.Id, [caller.Id]),
            LifecycleNotice.RoomChanged(room, before),
        ]);
    }
}
