namespace Meshstead.Orgs;

/// <summary>
/// A person's role in their org. Stored as a number (<c>Person.Role</c>), so the numbers never change. 2 was a role that was removed; it
/// is never reused. A new role takes 3 or more. A stored number this build does not define is not a role: such a person is not in the
/// org (<c>MartenOrgSnapshotSource</c>, <c>OrgPersonHandler</c>).
/// </summary>
public enum OrgRole { Admin = 0, Member = 1 }

/// <summary>
/// The org as the visibility rule sees it at one moment: who is in it, with what role, and who is
/// currently in each room. <see cref="Zones"/> is each person's time zone
/// (a time zone id), as the people's own documents have it; null on a snapshot built without them.
/// </summary>
public sealed record OrgSnapshot(
    OrgId Id,
    IReadOnlyDictionary<PersonId, OrgRole> People,
    IReadOnlyDictionary<RoomId, IReadOnlySet<PersonId>> RoomMembers,
    IReadOnlyDictionary<PersonId, string>? Zones = null,
    IReadOnlySet<RoomId>? PrivateRooms = null,
    IReadOnlyDictionary<Guid, IReadOnlySet<PersonId>>? GroupMembers = null,
    IReadOnlyDictionary<Guid, IReadOnlySet<PersonId>>? GroupManagers = null,
    IReadOnlySet<RoomId>? YoloDisabledRooms = null);
