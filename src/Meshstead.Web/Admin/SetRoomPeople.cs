using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>The JSON array body of PUT /api/rooms/{id}/people. A named type so it binds as the body, not the query string.</summary>
public sealed class RoomPeople : List<Guid>;

/// <summary>
/// What <see cref="SetRoomPeopleEndpoint.LoadAsync"/> read about the org once the gate allowed the caller: every person id
/// (to check the list against), and the people themselves only when an admin who is not the owner takes the owner out
/// (<see cref="RoomOwnership.HandOn"/> needs their roles and dates). <see cref="None"/> for a caller the gate refused.
/// </summary>
public sealed record OrgPeople(IReadOnlyList<Guid> Ids, IReadOnlyList<Person>? People)
{
    /// <summary>Nothing read: what a refused caller is handed.</summary>
    public static OrgPeople None { get; } = new([], null);
}

public static class SetRoomPeopleEndpoint
{
    public const string HandOnFirstTitle = "Hand this room to someone before you leave.";

    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner or any admin (403 for another member, 404 for
    /// anyone else and for a private room), then, only for a caller it allowed, the org's person ids, and the org's people
    /// when an admin who is not the owner removes an owner who is in the room. An owner who removes themselves is refused by
    /// <see cref="Validate"/>, so the people are not read for them. They are read, and then unused, when <see cref="Validate"/>
    /// goes on to refuse that same list: with the 400 (someone listed is not in the org) or the archived 409 (someone added
    /// to an archived room). Not reading them there would mean repeating those rules here. A refused caller is handed
    /// <see cref="OrgPeople.None"/>.
    /// </summary>
    public static async Task<(IResult, Room?, Person, OrgPeople)> LoadAsync(Guid roomId, RoomPeople people, ClaimsPrincipal user,
        IQuerySession session, CancellationToken ct)
    {
        var (result, room, caller) = await session.ManagedAsync(roomId, user, ct);
        if (room is null) return (result, null, caller, OrgPeople.None);

        var ids = await RoomRules.OrgPersonIdsAsync(session, room.OrgId, ct);
        if (room.Owner is not { } owner || owner == caller.Id || !room.People.Contains(owner) || people.Contains(owner))
            return (result, room, caller, new OrgPeople(ids, null));

        var everyone = await session.Query<Person>().Where(p => p.OrgId == room.OrgId).ToListAsync(ct);
        return (result, room, caller, new OrgPeople(ids, everyone));
    }

    /// <summary>
    /// After the gate, in this order: 400 when someone listed is not in the org; 409 when it would add anyone to an archived
    /// room; 409 when the owner leaves themselves out.
    /// </summary>
    public static IResult Validate(RoomPeople people, [NotBody] Room room, [NotBody] Person caller, [NotBody] OrgPeople org)
    {
        var next = people.Distinct().ToList();
        if (RoomRules.CheckPeople(org.Ids, next) is { } problem) return Results.Problem(statusCode: 400, title: problem);

        if (next.Except(room.People).Any() && room.Archived) return RoomAccess.ArchivedRefusal();
        if (room.Owner == caller.Id && room.People.Contains(caller.Id) && !next.Contains(caller.Id))
            return Results.Problem(statusCode: 409, title: HandOnFirstTitle);
        return WolverineContinue.Result();
    }

    /// <summary>
    /// Replaces a shared room's people, in the order asked. Removed people lose the room's history at once. Removing the
    /// owner hands the room on (<see cref="RoomOwnership.HandOn"/>). Audited, in the endpoint's one commit, as the owner
    /// going (<see cref="RoomEventKind.OwnerChanged"/>), an admin joining (<see cref="RoomEventKind.AdminJoined"/>) and always
    /// <see cref="RoomEventKind.PeopleChanged"/>; the removed are told by <see cref="RoomPeopleChanged"/>, and open pages,
    /// those of the removed too, by <see cref="LifecycleNotice.RoomChanged"/>. A stale write loses with a 409, never merges. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/people"), EmptyResponse]
    public static (RoomChange, OutgoingMessages) Put(RoomPeople people, [NotBody] Room room, [NotBody] Person caller, [NotBody] OrgPeople org,
        TimeProvider clock)
    {
        var next = people.Distinct().ToList();
        List<Guid> before = [.. room.People]; // a copy: the list is changed below, and the removed must still hear of it
        var removed = before.Except(next).ToList();
        var added = next.Except(before).ToList();

        var now = clock.GetUtcNow();
        foreach (var person in removed) RoomOwnership.Remove(room, person);
        foreach (var person in added) RoomOwnership.Join(room, person, now);
        room.People = next; // the same set, in the order asked for

        var change = RoomChange.Of(room);
        // Only an admin who is not the owner gets here with the owner removed, so the org has an admin to fall back on.
        if (room.Owner is { } owner && removed.Contains(owner))
        {
            var everyone = org.People ?? throw new InvalidOperationException("The org's people were not read for a change that removes the owner.");
            var roles = everyone.ToDictionary(p => new PersonId(p.Id), p => p.Role);
            var successor = RoomOwnership.HandOn(room, owner, roles, RoomOwnership.FallbackAdmin(everyone));
            change.Noted(RoomEventKind.OwnerChanged, caller.Id, successor, now);
        }
        if (caller.Role == OrgRole.Admin && added.Contains(caller.Id))
            change.Noted(RoomEventKind.AdminJoined, caller.Id, caller.Id, now);
        change.Noted(RoomEventKind.PeopleChanged, caller.Id, null, now);

        var cascade = new OutgoingMessages();
        if (removed.Count > 0) cascade.Add(new RoomPeopleChanged(room.Id, removed));
        cascade.Add(LifecycleNotice.RoomChanged(room, before));
        return (change, cascade);
    }
}
