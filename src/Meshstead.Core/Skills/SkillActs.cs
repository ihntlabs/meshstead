using Marten;
using Marten.Patching;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>The act a gate is asked about. (Undo has its own gate: <see cref="SkillStore.ChangeTargetAsync"/>.)</summary>
public enum SkillAct { Share, ManageSharing, Erase, Edit }

/// <summary>What a gate decided about a person acting on a skill: a 404 (they may not see it), a 403 (they may see it and not act), or on.</summary>
public enum SkillGate { Allowed, Forbidden, NotFound }

/// <summary>
/// What a gate read, for the act to go on with: the caller's skill, the change when it is an Undo, the skill's room (null for the
/// agent's own) and the org as it is now. On a refusal every value is null (<see cref="None"/>): nothing beyond the gate's own reads.
/// </summary>
public sealed record SkillActTarget(Skill? Skill, SkillVersion? Change, Room? Room, OrgSnapshot? Org,
    IReadOnlyList<AgentDefinition>? Agents = null)
{
    public static SkillActTarget None { get; } = new(null, null, null, null);
}

/// <summary>
/// What only an allowed act needs, read after the gate let the caller through: the skill's current version (what a person was
/// shown, or an Undo's skill as it is now), the version before the change (an Undo), the live skill now holding the name the act would
/// write under and its current version (a Share), and how many live skills of the reach the act would add one to (a Share that makes a
/// new skill of the agent's own, an Undo that brings a removed room's skill back). On a refusal nothing is read (<see cref="None"/>).
/// </summary>
public sealed record SkillActReads(SkillVersion? Current, SkillVersion? Previous, Skill? Holder, SkillVersion? HolderCurrent, int Count)
{
    public static SkillActReads None { get; } = new(null, null, null, null, 0);
}

/// <summary>What a person's Edit changes: null leaves a thing as it is. <see cref="Files"/> are the files it changes, each by a path the skill has.</summary>
public sealed record SkillEdit(string? Description, string? Body, IReadOnlyList<SkillFile>? Files);

/// <summary>How an act that was asked for ends, before anything is written: it goes on, finds nothing to act on, is forbidden, is a conflict, or breaks a rule.</summary>
public enum SkillActResult { Done, NotFound, Forbidden, Conflict, Invalid }

/// <summary>An act's answer. <see cref="Title"/> is the conflict's or the rule's sentence (a <see cref="SkillCopy"/> constant).</summary>
public sealed record SkillActAnswer(SkillActResult Result, string? Title = null)
{
    public static SkillActAnswer Done { get; } = new(SkillActResult.Done);
    public static SkillActAnswer NotFound { get; } = new(SkillActResult.NotFound);
    public static SkillActAnswer Forbidden { get; } = new(SkillActResult.Forbidden);
    public static SkillActAnswer Conflict(string title) => new(SkillActResult.Conflict, title);
    public static SkillActAnswer Invalid(string title) => new(SkillActResult.Invalid, title);
}

/// <summary>
/// What an act writes, all of it in one commit (the endpoint returns it and the framework commits it): the skill's head, the
/// version it adds, the change an Undo marks undone, the source of a Share (marked with the version shared), and the oldest versions
/// beyond the newest fifty. Or, for a person's Delete, the skill and every version of it, erased. Built once per request, by
/// <see cref="SkillStore"/>'s decisions, from the documents the endpoint loaded.
/// </summary>
public sealed class SkillChange
{
    /// <summary>
    /// The head to write: stored as new when <see cref="IsNew"/>, else an update (version-checked: a stale head is a lost write). An act
    /// that changes nothing stores it as it was, for that check alone.
    /// </summary>
    public Skill? Head { get; init; }
    public bool IsNew { get; init; }
    /// <summary>A Share's source skill, marked with the version that was shared.</summary>
    public Skill? Source { get; init; }
    /// <summary>The version this change adds.</summary>
    public SkillVersion? Version { get; init; }
    /// <summary>An Undo's change, with <see cref="SkillVersion.UndoneAt"/> set.</summary>
    public SkillVersion? Undone { get; init; }
    /// <summary>Versions numbered up to this one are deleted (never the version this change adds), or null.</summary>
    public int? PruneThrough { get; init; }
    /// <summary>A person's Delete: this skill and every version of it are erased.</summary>
    public Guid? Erased { get; init; }

    /// <summary>
    /// Stages the writes in <paramref name="session"/>. The head comes first: when two writers race to make the same name, the
    /// unique index on the head is what the loser meets.
    /// </summary>
    public void Apply(IDocumentSession session)
    {
        if (Head is { } head)
        {
            if (IsNew) session.Insert(head);
            else session.Update(head);
        }
        if (Source is { } source) session.Update(source);
        if (Version is { } version) session.Insert(version);
        // Its mark alone: a whole row loaded before its chat was erased would bring the chat's ids back.
        if (Undone is { } undone) session.Patch<SkillVersion>(undone.Id).Set(v => v.UndoneAt, undone.UndoneAt);
        if (PruneThrough is { } through && Head is { } owner && Version is { } added)
        {
            var skill = owner.Id;
            var keep = added.Id;
            session.DeleteWhere<SkillVersion>(v => v.SkillId == skill && v.Number <= through && v.Id != keep);
        }
        if (Erased is { } erased)
        {
            session.Delete<Skill>(erased);
            session.DeleteWhere<SkillVersion>(v => v.SkillId == erased);
        }
    }
}
