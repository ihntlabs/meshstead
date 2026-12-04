using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class LeaveRoomEndpoint
{
    public const string LastPersonTitle = "You're the last person here. Delete the room instead.";
    public const string OpenToOrgTitle = "Everyone in the organization is in this room. Ask the room owner or an admin to turn off \"Everyone in org\" first.";

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync"/>): a continue for someone in the room, otherwise a 404 problem with the
    /// fixed RFC body. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    /// <summary>
    /// After the gate, in this order: 404 problem for a private room (it belongs to the pair); 409 for the last person (they delete
    /// it instead: an owner alone in the room has no one to hand it to); 409 for the owner (they hand it on first).
    /// </summary>
    public static ProblemDetails Validate([NotBody] Room room, [NotBody] Person caller)
    {
        if (room.Kind != RoomKind.Shared) return Refusals.NotFound();
        if (room.OpenToOrg) return Refusals.Conflict(OpenToOrgTitle);
        if (room.People.Count == 1) return Refusals.Conflict(LastPersonTitle);
        if (room.Owner == caller.Id) return Refusals.Conflict(SetRoomPeopleEndpoint.HandOnFirstTitle);
        return WolverineContinue.NoProblems;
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
