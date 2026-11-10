using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Porchlight.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

/// <summary>The JSON array body of PUT /api/rooms/{id}/people. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomPeople : List<Guid>;

public static class SetRoomPeopleEndpoint
{
    /// <summary>Replaces a group room's people. Removed people lose the room's history at once.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/rooms/{roomId}/people")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid roomId, RoomPeople people, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null || room.CircleId != caller.CircleId) return (Results.NotFound(), none);
        if (room.Kind != RoomKind.Group) return (Results.Problem(statusCode: 400, title: "A private room's people can't be changed."), none);

        var next = people.Distinct().ToList();
        if (await RoomRules.CheckPeopleAsync(session, caller.CircleId, next, ct) is { } problem)
            return (Results.Problem(statusCode: 400, title: problem), none);

        var removed = room.People.Except(next).ToList();
        room.People = next;
        session.Store(room);

        var cascade = new OutgoingMessages();
        if (removed.Count > 0) cascade.Add(new RoomPeopleChanged(room.Id, removed));
        return (Results.NoContent(), cascade);
    }
}
