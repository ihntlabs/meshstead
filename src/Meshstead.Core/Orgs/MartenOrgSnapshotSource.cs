using Marten;
using Meshstead.Rooms;

namespace Meshstead.Orgs;

/// <summary>Builds an <see cref="OrgSnapshot"/> from the current Organization, Person and Room documents.</summary>
public sealed class MartenOrgSnapshotSource(IQuerySession session) : IOrgSnapshotSource
{
    public async Task<OrgSnapshot> GetAsync(OrgId id, CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(id.Value, ct);
        if (org is null)
        {
            // Unknown org: nobody is in it, so nothing is visible.
            return new OrgSnapshot(id, new Dictionary<PersonId, OrgRole>(),
                new Dictionary<RoomId, IReadOnlySet<PersonId>>(), [],
                GuestJoins: new Dictionary<RoomId, IReadOnlyDictionary<PersonId, DateTimeOffset?>>());
        }

        var people = await session.Query<Person>().Where(p => p.OrgId == id.Value).ToListAsync(ct);

        // A room being deleted has no members: what was kept for it is not visible to anyone while it is erased.
        var rooms = await session.Query<Room>().Where(r => r.OrgId == id.Value && r.DeletingAt == null).ToListAsync(ct);

        // Only people currently in the org count as room members.
        var inOrg = people.Select(p => p.Id).ToHashSet();
        var roomMembers = rooms.ToDictionary(
            r => new RoomId(r.Id),
            r => (IReadOnlySet<PersonId>)r.People.Where(inOrg.Contains).Select(p => new PersonId(p)).ToHashSet());

        // Each shared room's guests of the org and when they joined it (null: the room has none for them). A private room has no entry.
        var guests = people.Where(p => p.Role == OrgRole.Guest).Select(p => p.Id).ToHashSet();
        var guestJoins = rooms.Where(r => r.Kind == RoomKind.Shared).ToDictionary(
            r => new RoomId(r.Id),
            r => (IReadOnlyDictionary<PersonId, DateTimeOffset?>)r.People.Where(guests.Contains)
                .ToDictionary(p => new PersonId(p), p => r.JoinedAt.TryGetValue(p, out var at) ? (DateTimeOffset?)at : null));

        return new OrgSnapshot(
            id,
            people.ToDictionary(p => new PersonId(p.Id), p => p.Role),
            roomMembers,
            org.TagRules.Select(r => r.ToRule()).ToList(),
            org.GuestsSeeEarlierFiles,
            people.ToDictionary(p => new PersonId(p.Id), p => p.TimeZone),
            guestJoins);
    }
}
