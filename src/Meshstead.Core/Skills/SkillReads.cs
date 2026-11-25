using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>
/// One skill a person may see (<see cref="SkillReach.Visible"/>), with its room (null for the agent's own) and the version last shared
/// with every conversation, while the agent's own skill of its name is live and the person may see it (else null: a share that was
/// undone leaves the source's mark behind, Ruling 33).
/// </summary>
public sealed record ListedSkill(Skill Skill, Room? Room, int? SharedVersion);

/// <summary>
/// What a person may see of one agent's skills: the skills, by name; for an admin, how many live skills of the agent sit in rooms of the
/// org they may not see (<see cref="HiddenCount"/>: one total, never which room, whose, or when); the bundled ones.
/// </summary>
public sealed record SkillListing(IReadOnlyList<ListedSkill> Skills, int HiddenCount, IReadOnlyList<BundledSkill> Bundled);

/// <summary>
/// One change as a person may read it: its skill and the skill's room, the change with its content left out (its name, kind, author,
/// number and evidence tier only), the first line of the message it cites when the person may read that line (else null), and whether
/// it is a reviewer's change that replaced a person's correction (Ruling 27).
/// </summary>
public sealed record SeenChange(Skill Skill, SkillVersion Change, Room? Room, string? CitedLine, bool ReplacedCorrection);

/// <summary>
/// A skill as its page shows it: the skill, its current version (the note left empty unless the person is in the skill's own room),
/// its history, newest first, with no content, and what the specifics check finds in what they are shown.
/// </summary>
public sealed record ShownSkill(ListedSkill Listed, SkillVersion Current, IReadOnlyList<SeenChange> History, IReadOnlyList<SpecificMatch> Matches);

/// <summary>A reviewed skill that stays in its room, and the kinds of specifics that keep it there.</summary>
public sealed record StayingSkill(Skill Skill, IReadOnlyList<SpecificKind> Kinds);

/// <summary>
/// What a person may read of one agent's recent skill changes: the changes of the last <see cref="SkillStore.DigestDays"/> days, newest
/// first, at most <see cref="SkillStore.DigestChanges"/>; the reviewed skills they may share that would change something if shared
/// (<see cref="Ready"/>); and the reviewed skills that stay where they are because of what they hold (<see cref="Stays"/>), by name.
/// </summary>
public sealed record SkillDigest(IReadOnlyList<SeenChange> Changes, IReadOnlyList<Skill> Ready, IReadOnlyList<StayingSkill> Stays)
{
    /// <summary>The time of the newest thing <see cref="Unread"/> counts, or null for none: reading the digest reads that far and no further.</summary>
    public DateTimeOffset? Newest => Changes.Where(c => c.Change.By == SkillAuthor.Reviewer).Select(c => (DateTimeOffset?)c.Change.At)
        .Concat(Ready.Concat(Stays.Select(s => s.Skill)).Select(s => s.ReviewedAt)).Max();

    /// <summary>
    /// How many of it the person has not read: the reviewer's changes after <paramref name="seenAt"/>, and the ready and staying skills
    /// reviewed after it (all of them, when the person has never read the agent's changes).
    /// </summary>
    public int Unread(DateTimeOffset? seenAt) =>
        Changes.Count(c => c.Change.By == SkillAuthor.Reviewer && After(c.Change.At, seenAt))
        + Ready.Count(s => After(s.ReviewedAt, seenAt))
        + Stays.Count(s => After(s.Skill.ReviewedAt, seenAt));

    private static bool After(DateTimeOffset? at, DateTimeOffset? seenAt) => at is { } when && (seenAt is null || when > seenAt);
}
