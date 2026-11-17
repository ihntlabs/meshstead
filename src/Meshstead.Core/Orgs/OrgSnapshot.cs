namespace Meshstead.Orgs;

public enum OrgRole { Admin, Member, Guest }

/// <summary>An org policy rule: records carrying <see cref="Tag"/> are visible only to these people.</summary>
public sealed record TagRule(string Tag, IReadOnlySet<PersonId> VisibleOnlyTo);

/// <summary>
/// The org as the visibility rule sees it at one moment: who is in it, with what role, who is
/// currently in each room, and the tag rules. <see cref="GuestsSeeEarlierFiles"/> is the org's
/// <see cref="Organization.GuestsSeeEarlierFiles"/>: false unless an admin turned it on. <see cref="Zones"/> is each person's time zone
/// (a time zone id), as the people's own documents have it; null on a snapshot built without them.
/// <see cref="GuestJoins"/> is, for each shared room, each guest of the org listed in it and when they joined it (null when the room
/// has none for them). A private room has no entry; a room the snapshot does not know at all (being deleted, another org's) is
/// neither in this map nor in <see cref="RoomMembers"/>, and <see cref="GuestHistory"/> reads nothing in it. A snapshot built without it (null) reads every guest as having no join time
/// anywhere, which <see cref="GuestHistory"/> treats as "nothing earlier" (fail closed).
/// </summary>
public sealed record OrgSnapshot(
    OrgId Id,
    IReadOnlyDictionary<PersonId, OrgRole> People,
    IReadOnlyDictionary<RoomId, IReadOnlySet<PersonId>> RoomMembers,
    IReadOnlyList<TagRule> TagRules,
    bool GuestsSeeEarlierFiles = false,
    IReadOnlyDictionary<PersonId, string>? Zones = null,
    IReadOnlyDictionary<RoomId, IReadOnlyDictionary<PersonId, DateTimeOffset?>>? GuestJoins = null);
