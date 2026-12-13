using Marten;
using Meshstead.Rooms;

namespace Meshstead.Orgs;

/// <summary>Builds an <see cref="OrgSnapshot"/> from the current Organization, Person and Room documents.</summary>
public sealed class MartenOrgSnapshotSource(IQuerySession session) : IOrgSnapshotSource
{
    public async Task<OrgSnapshot> GetAsync(OrgId id, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgTask = batch.Load<Organization>(id.Value);
        // A person whose stored role this build does not know (a removed role, or one from a later build) is not in the org: in no
        // room's members here, so they see nothing. It fails closed: a room that still lists them (a turn's audience is built from the
        // room's own list) withholds from its turns what they cannot see.
        var peopleTask = batch.Query<Person>().Where(p => p.OrgId == id.Value && p.DisabledAt == null).ToList();
        // A room being deleted has no members: what was kept for it is not visible to anyone while it is erased.
        var roomsTask = batch.Query<Room>().Where(r => r.OrgId == id.Value && r.DeletingAt == null).ToList();
        var groupsTask = batch.Query<OrgGroup>().Where(g => g.OrgId == id.Value).ToList();
        await batch.Execute(ct);

        var org = await orgTask;
        var people = await peopleTask;
        var rooms = await roomsTask;
        var groups = await groupsTask;
        return BuildSnapshot(id, org, people, rooms, groups);
    }

    /// <summary>Builds an <see cref="OrgSnapshot"/> from already-loaded org documents.</summary>
    public static OrgSnapshot BuildSnapshot(
        OrgId id,
        Organization? org,
        IEnumerable<Person> people,
        IEnumerable<Room> rooms,
        IEnumerable<OrgGroup> groups)
    {
        if (org is null)
        {
            // Unknown org: nobody is in it, so nothing is visible.
            return new OrgSnapshot(id, new Dictionary<PersonId, OrgRole>(), new Dictionary<RoomId, IReadOnlySet<PersonId>>());
        }

        // A person whose stored role this build does not know (a removed role, or one from a later build) is not in the org: in no
        // room's members here, so they see nothing. It fails closed: a room that still lists them (a turn's audience is built from the
        // room's own list) withholds from its turns what they cannot see.
        var activePeople = people.Where(p => p.DisabledAt == null && Enum.IsDefined(p.Role)).ToList();
        // A room being deleted has no members: what was kept for it is not visible to anyone while it is erased.
        var activeRooms = rooms.Where(r => r.DeletingAt == null).ToList();

        // Only people currently in the org count as room or group members.
        var inOrg = activePeople.Select(p => p.Id).ToHashSet();
        var roomMembers = activeRooms.ToDictionary(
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
            activePeople.ToDictionary(p => new PersonId(p.Id), p => p.Role),
            roomMembers,
            activePeople.ToDictionary(p => new PersonId(p.Id), p => p.TimeZone),
            activeRooms.Where(r => r.Kind == RoomKind.Private).Select(r => new RoomId(r.Id)).ToHashSet(),
            groupMembers,
            groupManagers,
            activeRooms.Where(r => r.Kind == RoomKind.Shared && !r.AllowMemberYolo).Select(r => new RoomId(r.Id)).ToHashSet());
    }
}
