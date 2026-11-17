namespace Meshstead.Orgs;

public enum OrgRole { Admin, Member, Guest }

/// <summary>An org policy rule: records carrying <see cref="Tag"/> are visible only to these people.</summary>
public sealed record TagRule(string Tag, IReadOnlySet<PersonId> VisibleOnlyTo);

/// <summary>
/// The org as the visibility rule sees it at one moment: who is in it, with what role, who is
/// currently in each room, and the tag rules. <see cref="GuestsSeeEarlierFiles"/> is the org's
/// <see cref="Organization.GuestsSeeEarlierFiles"/>: false unless an admin turned it on. <see cref="Zones"/> is each person's time zone
/// (a time zone id), as the people's own documents have it; null on a snapshot built without them.
/// </summary>
public sealed record OrgSnapshot(
    OrgId Id,
    IReadOnlyDictionary<PersonId, OrgRole> People,
    IReadOnlyDictionary<RoomId, IReadOnlySet<PersonId>> RoomMembers,
    IReadOnlyList<TagRule> TagRules,
    bool GuestsSeeEarlierFiles = false,
    IReadOnlyDictionary<PersonId, string>? Zones = null);
