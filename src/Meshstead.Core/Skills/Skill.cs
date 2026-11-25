namespace Meshstead.Skills;

/// <summary>
/// Who made a change to a skill. Stored as a number on <see cref="SkillVersion"/>: members are only ever added at the end.
/// </summary>
public enum SkillAuthor { Agent, Reviewer, Person, Import }

/// <summary>What a change did. Stored as a number on <see cref="SkillVersion"/>: members are only ever added at the end.</summary>
public enum SkillChangeKind { Created, Patched, FileWritten, FileRemoved, Split, Deleted, Forked, Imported, Shared, Restored }

/// <summary>
/// The kind of specific (a home path, a person's name, ...) the specifics check found. Stored on <see cref="Skill"/> and
/// <see cref="SpecificFinding"/>: members are only ever added at the end.
/// </summary>
public enum SpecificKind { HomePath, PersonName, Email, InternalAddress, HostName, Id }

/// <summary>
/// How well a change is backed. <see cref="PersonCorrection"/> means the reviewer cited a message by a member or admin in
/// the room. Never an authorisation input. Stored on <see cref="SkillVersion"/>: members are only ever added at the end.
/// </summary>
public enum SkillEvidence { Unstated, AgentConclusion, PersonCorrection }

/// <summary>
/// One skill, as the index sees it: name, description, where it can be used and what it was built from. It has no body: the
/// index never loads content (that is <see cref="SkillVersion"/>). Only the skill store reads or writes it.
/// </summary>
public sealed class Skill
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    /// <summary>The <see cref="AgentId"/> of the agent that owns the skill.</summary>
    public string Agent { get; set; } = "";
    /// <summary>The <see cref="SkillReach"/> as text: <c>agent</c> or <c>room:&lt;guid&gt;</c>. Never changes once written, except by Share (a new skill).</summary>
    public string Reach { get; set; } = "";
    /// <summary>
    /// <c>"{Reach}|{Name}"</c> while the skill is live and <c>"{Reach}|{Name}|{Id:N}"</c> once deleted, so a unique index on it keeps
    /// live names unique within a reach and lets a deleted one be brought back or its name reused.
    /// </summary>
    public string LiveKey { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public int Version { get; set; }
    /// <summary>The id of the current <see cref="SkillVersion"/>.</summary>
    public Guid CurrentVersion { get; set; }
    public long BodyBytes { get; set; }
    public long FilesBytes { get; set; }
    /// <summary>The union of the source tags of every turn that wrote the skill: it only grows.</summary>
    public List<string> Tags { get; set; } = [];
    /// <summary>
    /// Some of what the skill holds was kept from a turn that had read content from outside, with no person's approval (friction slice 2:
    /// a save in the owner's own private chat needs no card). Like <see cref="Tags"/> it only grows, and a fork or a share carries it;
    /// <c>skill_view</c> marks the chat that reads such a skill as having read from outside, so its words never count as the owner's own
    /// (a job asked for after reading it waits on its card). False on a skill stored before it existed: none was kept that way then.
    /// </summary>
    public bool FromOutside { get; set; }
    /// <summary>The one person of a private room the skill was written in, else null.</summary>
    public Guid? PrivateTo { get; set; }
    public bool Imported { get; set; }
    /// <summary>What an import left out, for the person to read.</summary>
    public List<string> Dropped { get; set; } = [];
    /// <summary>The kinds of specifics the last check found (never their text).</summary>
    public List<SpecificKind> FindingKinds { get; set; } = [];
    public Guid? ForkedFrom { get; set; }
    /// <summary>The version last shared with every conversation of the agent, or null.</summary>
    public int? SharedVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
}

/// <summary>A file that belongs to a skill: a path under <c>references/</c>, <c>scripts/</c> or <c>templates/</c>, and its text.</summary>
public sealed record SkillFile(string Path, string Text);

/// <summary>What the specifics check found and where. Never the text found. <paramref name="Place"/> is <c>body</c>, <c>note</c>, <c>description</c> or a file path.</summary>
public sealed record SpecificFinding(SpecificKind Kind, string Place);

/// <summary>
/// What the specifics check found, with the text: only for someone shown the content it is in, worked out as they read it and never
/// stored. <paramref name="Text"/> is null when a pattern ran out of time.
/// </summary>
public sealed record SpecificMatch(SpecificKind Kind, string Place, string? Text);

/// <summary>
/// One change to a skill, with the skill as it stood after the change. <see cref="Id"/> is the change id. The history
/// of a skill is its versions; Undo writes a new one.
/// </summary>
public sealed class SkillVersion
{
    public Guid Id { get; set; }
    public Guid SkillId { get; set; }
    public Guid OrgId { get; set; }
    public string Agent { get; set; } = "";
    public string Reach { get; set; } = "";
    public int Number { get; set; }
    public SkillChangeKind Kind { get; set; }
    public SkillAuthor By { get; set; }
    /// <summary>The person whose act (or whose turn) caused the change, when there is one.</summary>
    public Guid? Person { get; set; }
    public Guid? ThreadId { get; set; }
    public Guid? TurnId { get; set; }
    public string? CallId { get; set; }
    public DateTimeOffset At { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Body { get; set; } = "";
    public string Note { get; set; } = "";
    public List<SkillFile> Files { get; set; } = [];
    public List<SpecificFinding> Findings { get; set; } = [];
    public DateTimeOffset? UndoneAt { get; set; }
    public SkillEvidence Evidence { get; set; }
    /// <summary>Ids of the messages of this version's thread that the change cites; erased with the thread.</summary>
    public List<Guid> EvidenceMessages { get; set; } = [];
    /// <summary>
    /// This change was kept from a turn that had read content from outside, with no person's approval. History only: nothing reads it to
    /// decide anything; what a view answers is the skill's own <see cref="Skill.FromOutside"/>, which a later clean change never clears.
    /// </summary>
    public bool FromOutside { get; set; }
}
