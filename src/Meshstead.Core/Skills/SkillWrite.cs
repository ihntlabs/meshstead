namespace Meshstead.Skills;

/// <summary>
/// Who is writing a skill, from where, and what their turn had read. <see cref="Use"/> is the conversation: a write lands only
/// in its room. <see cref="SourceTags"/> are marked on the skill; <see cref="ReadPrivate"/> and <see cref="ReadOutside"/> refuse the
/// write (Rulings 1 and 25). <see cref="ReadOutside"/> means read from outside <em>and not approved</em>: <c>skill_manage</c> asks a
/// person first and, once approved, writes with it false (Ruling 32). <see cref="Evidence"/> and <see cref="EvidenceMessages"/> are
/// copied onto the version; only the reviewer sets them, and nothing decides on them (Ruling 27). <see cref="FromOutside"/>: the turn
/// read from outside and the change is kept with no card (the owner's own private chat, friction slice 2); it marks the version and the
/// skill (<see cref="Skill.FromOutside"/>) and refuses nothing. <see cref="Expected"/>: the version a review read; a change to a skill that
/// has moved on since is refused, so a review never overwrites what someone saved while it ran. Null in a turn.
/// </summary>
public sealed record SkillWrite(SkillUse Use, SkillAuthor By, PersonId? Person, ThreadId? Thread, TurnId? Turn, string? CallId,
    IReadOnlyList<string> SourceTags, bool ReadPrivate, bool ReadOutside = false,
    SkillEvidence Evidence = SkillEvidence.Unstated, IReadOnlyList<Guid>? EvidenceMessages = null, bool FromOutside = false, Guid? Expected = null);

/// <summary>What a write did: made its change, was refused with a reason, or found no skill of that name here.</summary>
public enum SkillResult { Done, Refused, NotFound }

/// <summary>
/// A write's answer. <see cref="Message"/> is the notice sentence when <see cref="SkillResult.Done"/>, else the reason (a
/// <see cref="SkillCopy"/> sentence). <see cref="Skill"/>, <see cref="ChangeId"/> and <see cref="Kind"/> are set only when done.
/// </summary>
public sealed record SkillOutcome(SkillResult Result, string Message, Skill? Skill = null, Guid? ChangeId = null, SkillChangeKind? Kind = null);
