namespace Meshstead.Skills;

/// <summary>
/// Who is writing a skill, from where, and what their turn had read. <see cref="Use"/> is the conversation: a write lands only
/// in its room. <see cref="SourceTags"/> are marked on the skill; <see cref="ReadPrivate"/> and <see cref="ReadOutside"/> refuse the
/// write (Rulings 1 and 25). <see cref="ReadOutside"/> means read from outside <em>and not approved</em>: <c>skill_manage</c> asks a
/// person first and, once approved, writes with it false (Ruling 32). The store marks a write made with no guest listening from <see cref="Use"/>'s audience and the org
/// as it is, never from the caller. <see cref="Evidence"/> and <see cref="EvidenceMessages"/> are
/// copied onto the version; only the reviewer sets them, and nothing decides on them (Ruling 27).
/// </summary>
public sealed record SkillWrite(SkillUse Use, SkillAuthor By, PersonId? Person, ThreadId? Thread, TurnId? Turn, string? CallId,
    IReadOnlyList<string> SourceTags, bool ReadPrivate, bool ReadOutside = false,
    SkillEvidence Evidence = SkillEvidence.Unstated, IReadOnlyList<Guid>? EvidenceMessages = null);

/// <summary>What a write did: made its change, was refused with a reason, or found no skill of that name here.</summary>
public enum SkillResult { Done, Refused, NotFound }

/// <summary>
/// A write's answer. <see cref="Message"/> is the notice sentence when <see cref="SkillResult.Done"/>, else the reason (a
/// <see cref="SkillCopy"/> sentence). <see cref="Skill"/>, <see cref="ChangeId"/> and <see cref="Kind"/> are set only when done.
/// </summary>
public sealed record SkillOutcome(SkillResult Result, string Message, Skill? Skill = null, Guid? ChangeId = null, SkillChangeKind? Kind = null);
