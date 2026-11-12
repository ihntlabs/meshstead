using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>The JSON array body of PUT /api/rooms/{id}/people. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomPeople : List<Guid>;

public static class SetRoomPeopleEndpoint
{
    public const string ArchivedTitle = "This room is archived";
    public const string HandOnFirstTitle = "Hand this room to someone before you leave.";

    /// <summary>
    /// Replaces a shared room's people, behind <see cref="RoomAccess.ManagedRoomAsync"/> (the owner or any admin; 403 for
    /// another member, 404 for anyone else and for a private room). Removed people lose the room's history at once. 409
    /// when it would add anyone to an archived room, or when the owner leaves themselves out. Removing the owner hands the
    /// room on (<see cref="RoomOwnership.HandOn"/>). A stale write loses with a 409, never merges.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/people")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid roomId, RoomPeople people, ClaimsPrincipal user, IDocumentSession session,
        TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);

        var next = people.Distinct().ToList();
        if (await RoomRules.CheckPeopleAsync(session, caller.OrgId, next, ct) is { } problem)
            return (Results.Problem(statusCode: 400, title: problem), none);

        var before = room.People.ToList();
        var removed = before.Except(next).ToList();
        var added = next.Except(before).ToList();
        if (added.Count > 0 && room.Archived) return (Results.Problem(statusCode: 409, title: ArchivedTitle), none);
        if (room.Owner == caller.Id && removed.Contains(caller.Id)) return (Results.Problem(statusCode: 409, title: HandOnFirstTitle), none);

        var now = clock.GetUtcNow();
        foreach (var person in removed) RoomOwnership.Remove(room, person);
        foreach (var person in added) RoomOwnership.Join(room, person, now);
        room.People = next; // the same set, in the order asked for

        // Only an admin who is not the owner gets here with the owner removed, so the org has an admin to fall back on.
        if (room.Owner is { } owner && removed.Contains(owner))
        {
            var orgPeople = await session.Query<Person>().Where(p => p.OrgId == room.OrgId).ToListAsync(ct);
            var roles = orgPeople.ToDictionary(p => new PersonId(p.Id), p => p.Role);
            var successor = RoomOwnership.HandOn(room, owner, roles, RoomOwnership.FallbackAdmin(orgPeople));
            RoomRecords.Note(session, room, RoomEventKind.OwnerChanged, caller.Id, successor, now);
        }
        if (caller.Role == OrgRole.Admin && added.Contains(caller.Id))
            RoomRecords.Note(session, room, RoomEventKind.AdminJoined, caller.Id, caller.Id, now);
        RoomRecords.Note(session, room, RoomEventKind.PeopleChanged, caller.Id, null, now);
        session.Store(room);

        var cascade = new OutgoingMessages();
        if (removed.Count > 0) cascade.Add(new RoomPeopleChanged(room.Id, removed));
        cascade.Add(new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, before)));
        return (Results.NoContent(), cascade);
    }
}
