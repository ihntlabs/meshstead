namespace Porchlight.Circles;

public enum CircleRole { Admin, Member, Guest }

/// <summary>A circle policy rule: records carrying <see cref="Tag"/> are visible only to these people.</summary>
public sealed record TagRule(string Tag, IReadOnlySet<PersonId> VisibleOnlyTo);

/// <summary>
/// The circle as the visibility rule sees it at one moment: who is in it, with what role, who is
/// currently in each room, and the tag rules.
/// </summary>
public sealed record CircleSnapshot(
    CircleId Id,
    IReadOnlyDictionary<PersonId, CircleRole> People,
    IReadOnlyDictionary<RoomId, IReadOnlySet<PersonId>> RoomMembers,
    IReadOnlyList<TagRule> TagRules);
