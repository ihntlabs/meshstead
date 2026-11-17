using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>
/// One skill a person may see (<see cref="SkillReach.Visible"/>), with its room (null for the agent's own) and the version last shared
/// with every conversation, while the agent's own skill of its name is live and the person may see it (else null: a share that was
/// undone leaves the source's mark behind, Ruling 33).
/// </summary>
public sealed record ListedSkill(Skill Skill, Room? Room, int? SharedVersion);

/// <summary>
/// What an admin is told of a room's live skills they may not see: whose private chats (<see cref="PrivateTo"/>) or which shared room
/// (<see cref="RoomName"/>), how many, and when the newest changed. Never a name, a description or content (Ruling 6).
/// </summary>
public sealed record HiddenSkills(Guid RoomId, Guid? PrivateTo, string? RoomName, int Count, DateTimeOffset LastChangeAt);

/// <summary>What a person may see of one agent's skills: the skills, by name; for an admin, the rooms' others as counts; the bundled ones.</summary>
public sealed record SkillListing(IReadOnlyList<ListedSkill> Skills, IReadOnlyList<HiddenSkills> Hidden, IReadOnlyList<BundledSkill> Bundled);

/// <summary>
/// One change as a person may read it: its skill and the skill's room, the change with its content left out (its name, kind, author,
/// number and evidence tier only), the first line of the message it cites when the person may read that line (else null), and whether
/// it is a reviewer's change that replaced a person's correction (Ruling 27).
/// </summary>
public sealed record SeenChange(Skill Skill, SkillVersion Change, Room? Room, string? CitedLine, bool ReplacedCorrection);

/// <summary>
/// A skill as its page shows it: the skill, its current version (the note left empty unless the person is in the skill's own room),
/// and its history, newest first, with no content.
/// </summary>
public sealed record ShownSkill(ListedSkill Listed, SkillVersion Current, IReadOnlyList<SeenChange> History);

/// <summary>
/// What a person may read of one agent's recent skill changes: the changes of the last <see cref="SkillStore.DigestDays"/> days, newest
/// first, at most <see cref="SkillStore.DigestChanges"/>; the reviewed skills they may share that would change something if shared
/// (<see cref="Ready"/>); and the reviewed skills that stay where they are because of what they hold (<see cref="Stays"/>), by name.
/// </summary>
public sealed record SkillDigest(IReadOnlyList<SeenChange> Changes, IReadOnlyList<Skill> Ready, IReadOnlyList<Skill> Stays)
{
    /// <summary>
    /// How many of it the person has not read: the reviewer's changes after <paramref name="seenAt"/>, and the ready and staying skills
    /// reviewed after it (all of them, when the person has never read the agent's changes).
    /// </summary>
    public int Unread(DateTimeOffset? seenAt) =>
        Changes.Count(c => c.Change.By == SkillAuthor.Reviewer && After(c.Change.At, seenAt))
        + Ready.Count(s => After(s.ReviewedAt, seenAt))
        + Stays.Count(s => After(s.ReviewedAt, seenAt));

    private static bool After(DateTimeOffset? at, DateTimeOffset? seenAt) => at is { } when && (seenAt is null || when > seenAt);
}
