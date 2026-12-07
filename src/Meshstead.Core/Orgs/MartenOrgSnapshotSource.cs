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
            return new OrgSnapshot(id, new Dictionary<PersonId, OrgRole>(), new Dictionary<RoomId, IReadOnlySet<PersonId>>());
        }

        // A person whose stored role this build does not know (a removed role, or one from a later build) is not in the org: in no
        // room's members here, so they see nothing. It fails closed: a room that still lists them (a turn's audience is built from the
        // room's own list) withholds from its turns what they cannot see.
        var people = (await session.Query<Person>().Where(p => p.OrgId == id.Value && p.DisabledAt == null).ToListAsync(ct)).Where(p => Enum.IsDefined(p.Role)).ToList();

        // A room being deleted has no members: what was kept for it is not visible to anyone while it is erased.
        var rooms = await session.Query<Room>().Where(r => r.OrgId == id.Value && r.DeletingAt == null).ToListAsync(ct);

        var groups = await session.Query<OrgGroup>().Where(g => g.OrgId == id.Value).ToListAsync(ct);

        // Only people currently in the org count as room or group members.
        var inOrg = people.Select(p => p.Id).ToHashSet();
        var roomMembers = rooms.ToDictionary(
            r => new RoomId(r.Id),
            r => (IReadOnlySet<PersonId>)r.People.Where(inOrg.Contains).Select(p => new PersonId(p)).ToHashSet());

        var groupMembers = groups.ToDictionary(
            g => g.Id,
            g => (IReadOnlySet<PersonId>)g.Members.Where(inOrg.Contains).Select(p => new PersonId(p)).ToHashSet());

        var groupManagers = groups.ToDictionary(
            g => g.Id,
            g => (IReadOnlySet<PersonId>)g.Managers.Where(inOrg.Contains).Select(p => new PersonId(p)).ToHashSet());

        return new OrgSnapshot(
            id,
            people.ToDictionary(p => new PersonId(p.Id), p => p.Role),
            roomMembers,
            people.ToDictionary(p => new PersonId(p.Id), p => p.TimeZone),
            rooms.Where(r => r.Kind == RoomKind.Private).Select(r => new RoomId(r.Id)).ToHashSet(),
            groupMembers,
            groupManagers);
    }
}
