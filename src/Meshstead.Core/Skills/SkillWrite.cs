namespace Meshstead.Skills;

/// <summary>
/// Who is writing a skill, from where, and how. <see cref="Use"/> is the conversation: a write lands only
/// in its room. <see cref="Evidence"/> and <see cref="EvidenceMessages"/> are
/// copied onto the version; only the reviewer sets them, and nothing decides on them (Ruling 27).
/// <see cref="Expected"/>: the version a review read; a change to a skill that
/// has moved on since is refused, so a review never overwrites what someone saved while it ran. Null in a turn.
/// </summary>
public sealed record SkillWrite(SkillUse Use, SkillAuthor By, PersonId? Person, ThreadId? Thread, TurnId? Turn, string? CallId,
    SkillEvidence Evidence = SkillEvidence.Unstated, IReadOnlyList<Guid>? EvidenceMessages = null, Guid? Expected = null);

/// <summary>What a write did: made its change, was refused with a reason, or found no skill of that name here.</summary>
public enum SkillResult { Done, Refused, NotFound }

/// <summary>
/// A write's answer. <see cref="Message"/> is the notice sentence when <see cref="SkillResult.Done"/>, else the reason (a
/// <see cref="SkillCopy"/> sentence). <see cref="Skill"/>, <see cref="ChangeId"/> and <see cref="Kind"/> are set only when done.
/// </summary>
public sealed record SkillOutcome(SkillResult Result, string Message, Skill? Skill = null, Guid? ChangeId = null, SkillChangeKind? Kind = null);
