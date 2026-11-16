using System.Data.Common;
using System.Text;
using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>One line of the skills block in the head: a skill's name and description, and nothing else.</summary>
public sealed record SkillIndexLine(string Name, string Description);

/// <summary>The skill a name resolves to in one conversation. Exactly one of the two is set.</summary>
public sealed record ResolvedSkill(Skill? Stored, BundledSkill? Bundled);

/// <summary>
/// A skill as <c>skill_view</c> shows it. <paramref name="Note"/> (the specifics a skill was split from) is empty unless
/// <see cref="SkillReach.NoteUsable"/>.
/// </summary>
public sealed record SkillText(string Name, string Description, string Body, string Note, IReadOnlyList<SkillFile> Files, IReadOnlyList<string> Tags);

/// <summary>
/// The one place <see cref="Skill"/> and <see cref="SkillVersion"/> are read. A skill is found, listed or shown only when
/// <see cref="SkillReach.Usable"/> says so for the whole audience, against the org as it is now; anything else reads as
/// "no such skill", and "not usable" and "does not exist" are never told apart. Fails closed: an empty audience, an org that
/// is gone and a head whose version is missing give nothing. Registered scoped.
/// <para>
/// Precedence, for the index and for a name: the skill of the conversation's own room; then the agent's own; then a bundled
/// one. One line, and one skill, per name.
/// </para>
/// <para>
/// The one place they are written, too. A write lands only on a skill whose reach is the writing conversation's room; a name
/// that resolves to the agent's own is forked into the room first, and the agent's own is never deleted from here. A write
/// sees no bundled skill: until one ships, a bundled name is not found by a write. Every change is a new version, made by one version-checked commit of its own, retried when
/// another write got there first.
/// </para>
/// </summary>
public sealed class SkillStore(IDocumentSession session, IOrgSnapshotSource snapshots, IBundledSkills bundled, TimeProvider clock,
    ILogger<SkillStore> logger)
{
    /// <summary>The name of the unique index on a skill's (org, agent, live key). A conflict handler tells this violation from any other by it.</summary>
    public const string LiveKeyIndex = "skill_live_key";

    private readonly TimeProvider _clock = clock;

    /// <summary>
    /// The skills <paramref name="use"/> may use, one line per name, by name (ordinal, in code: a database collation or the
    /// culture would put <c>a0</c> before <c>a-b</c>). Loads heads only, never a body.
    /// </summary>
    public static async Task<IReadOnlyList<SkillIndexLine>> IndexAsync(IQuerySession query, IBundledSkills bundled, SkillUse use,
        OrgSnapshot org, CancellationToken ct)
    {
        var winners = Winners(await UsableAsync(query, use, org, name: null, ct), use);
        var lines = winners.Values.Select(s => new SkillIndexLine(s.Name, s.Description)).ToList();
        if (SkillReach.BundledUsable(use, org))
        {
            // A name already listed (a stored skill's, or an earlier bundled one) keeps its line.
            var listed = lines.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var b in bundled.All)
                if (listed.Add(b.Name))
                    lines.Add(new SkillIndexLine(b.Name, b.Description));
        }
        return [.. lines.OrderBy(l => l.Name, StringComparer.Ordinal)];
    }

    /// <summary>The skill <paramref name="name"/> is in this conversation, or null when it is none that is usable.</summary>
    public async Task<ResolvedSkill?> ResolveAsync(SkillUse use, string name, CancellationToken ct) =>
        (await ResolveWithOrgAsync(use, name, ct)).Resolved;

    /// <summary>The skill <paramref name="name"/> in full (its current version), or null when it does not resolve.</summary>
    public async Task<SkillText?> ViewAsync(SkillUse use, string name, CancellationToken ct)
    {
        var (resolved, org) = await ResolveWithOrgAsync(use, name, ct);
        if (resolved is null) return null;

        if (resolved.Bundled is { } b)
            return new SkillText(b.Name, b.Description, b.Body, "", b.Files, []);

        var head = resolved.Stored!;
        var version = await session.LoadAsync<SkillVersion>(head.CurrentVersion, ct);
        // A head whose current version is gone, or is another skill's, shows nothing.
        if (version is null || version.SkillId != head.Id) return null;

        var note = SkillReach.NoteUsable(head, use, org!) ? version.Note : "";
        return new SkillText(head.Name, head.Description, version.Body, note, version.Files, head.Tags);
    }

    /// <summary>
    /// The version a change wrote, by its id, or null. For the in-turn notice only (<c>ToolOutputChecks</c>, for <c>skill_manage</c>'s
    /// own output): it answers what the change was, never whether anyone may use the skill.
    /// </summary>
    public Task<SkillVersion?> ChangeAsync(Guid changeId, CancellationToken ct) => session.LoadAsync<SkillVersion>(changeId, ct);

    private async Task<(ResolvedSkill? Resolved, OrgSnapshot? Org)> ResolveWithOrgAsync(SkillUse use, string name, CancellationToken ct)
    {
        // A name the write path could not have stored is no skill: answered before any query, the org's included (a NUL cannot
        // even be sent to the database).
        if (!LegalName(name)) return (null, null);
        var org = await snapshots.GetAsync(use.Org, ct);
        return (await ResolveInAsync(use, org, name, ct), org);
    }

    // The precedence above, for one name, against an org already loaded.
    private async Task<ResolvedSkill?> ResolveInAsync(SkillUse use, OrgSnapshot org, string name, CancellationToken ct, bool bundledToo = true)
    {
        if (!LegalName(name)) return null;
        var winners = Winners(await UsableAsync(session, use, org, name, ct), use);
        if (winners.TryGetValue(name, out var stored)) return new ResolvedSkill(stored, null);

        if (bundledToo && SkillReach.BundledUsable(use, org) && bundled.All.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal)) is { } b)
            return new ResolvedSkill(null, b);
        return null;
    }

    // ---- writes ----

    /// <summary>How many times a write is tried when another write to the same skill (or name) got there first.</summary>
    public const int WriteAttempts = 5;

    /// <summary>Saves a new skill in the writing conversation's room. Refused when the name already resolves here at all.</summary>
    public Task<SkillOutcome> CreateAsync(SkillWrite w, string name, string description, string body, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name) ?? DescriptionRefusal(description), SkillChangeKind.Created, d =>
        {
            d.Description = description.Trim();
            d.Body = body;
            return null;
        }, ct);

    /// <summary>
    /// Changes a skill's body (all of it, or one place by <paramref name="find"/> and <paramref name="replace"/>), its description or its
    /// name. A skill wider than this room is forked into it first.
    /// </summary>
    public Task<SkillOutcome> PatchAsync(SkillWrite w, string name, string? find, string? replace, string? body, string? description,
        string? newName, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name) ?? PatchRefusal(find, replace, body, description, newName), SkillChangeKind.Patched, d =>
        {
            var before = (d.Name, d.Description, d.Body);
            if (find is not null)
            {
                var places = Places(d.Body, find);
                if (places == 0) return SkillCopy.FindNotFound;
                if (places > 1) return SkillCopy.FindMatchesMany(places);
                var at = d.Body.IndexOf(find, StringComparison.Ordinal);
                d.Body = d.Body[..at] + replace + d.Body[(at + find.Length)..];
            }
            if (body is not null) d.Body = body;
            if (description is not null) d.Description = description.Trim();
            if (newName is not null) d.Name = newName;
            // A patch that leaves everything as it was writes no version (nothing to notice, nothing to undo).
            return (d.Name, d.Description, d.Body) == before ? SkillCopy.PatchNeeds : null;
        }, ct);

    /// <summary>Adds a file to a skill, or replaces the one at <paramref name="path"/>.</summary>
    public Task<SkillOutcome> WriteFileAsync(SkillWrite w, string name, string path, string content, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name) ?? PathRefusal(path), SkillChangeKind.FileWritten, d =>
        {
            var at = d.Files.FindIndex(f => string.Equals(f.Path, path, StringComparison.Ordinal));
            if (at >= 0) d.Files[at] = new SkillFile(path, content);
            else d.Files.Add(new SkillFile(path, content));
            return null;
        }, ct);

    /// <summary>Removes a skill's file at <paramref name="path"/>.</summary>
    public Task<SkillOutcome> RemoveFileAsync(SkillWrite w, string name, string path, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name) ?? PathRefusal(path), SkillChangeKind.FileRemoved, d =>
            d.Files.RemoveAll(f => string.Equals(f.Path, path, StringComparison.Ordinal)) == 0 ? SkillCopy.NoSuchFile(name, path) : null, ct);

    /// <summary>Replaces a skill's body with its general steps and keeps this conversation's specifics in its note.</summary>
    public Task<SkillOutcome> SplitAsync(SkillWrite w, string name, string body, string note, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name), SkillChangeKind.Split, d =>
        {
            d.Body = body;
            d.Note = note;
            return null;
        }, ct);

    /// <summary>Removes this room's skill (it can be brought back for 30 days). A wider skill is refused: only a person removes it.</summary>
    public Task<SkillOutcome> DeleteAsync(SkillWrite w, string name, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name), SkillChangeKind.Deleted, apply: null, ct);

    /// <summary>
    /// Stages the erasure of this agent's skills of <paramref name="reach"/> removed more than <see cref="SkillLimits.DeletedDays"/>
    /// days before <paramref name="now"/>, with all their versions. Run by every write (and by the reviewer); the caller saves.
    /// </summary>
    public static async Task PurgeRemovedAsync(IDocumentSession session, AgentId agent, SkillReach reach, DateTimeOffset now, CancellationToken ct)
    {
        var agentId = agent.Value;
        var reachText = reach.ToString();
        var cutoff = now - TimeSpan.FromDays(SkillLimits.DeletedDays);
        var gone = (await session.Query<Skill>()
            .Where(s => s.Agent == agentId && s.Reach == reachText && s.DeletedAt != null && s.DeletedAt < cutoff)
            .Select(s => s.Id)
            .ToListAsync(ct)).ToArray();
        if (gone.Length == 0) return;
        session.DeleteWhere<SkillVersion>(v => gone.Contains(v.SkillId));
        foreach (var id in gone) session.Delete<Skill>(id);
    }

    // ---- what a person does from the Skills page: Undo, Share, Delete ----
    //
    // The gates and reads are static (an endpoint's loader calls them with its session); the decisions are pure but for the documents
    // they were handed. An endpoint decides once (in its Validate): a refusal changes nothing, and an act changes the loaded documents
    // and returns them to be written as a SkillChange. Share (below) is the only code that makes a skill of the agent's own reach, or
    // writes one from a room's; Undo writes versions of the agent's own too (a restore, a removal), but only ever the reach the skill
    // already has, and refuses to bring a removed shared skill back.

    /// <summary>
    /// The gate of Share and Delete: reads the skill, the org as it is now and, for a room's skill, the room, and nothing else. A skill
    /// the caller may not see (<see cref="SkillReach.Visible"/>: not in its room, off a tag rule, deleted, another org's) is
    /// <see cref="SkillGate.NotFound"/>; one they may see and may not <paramref name="act"/> on is <see cref="SkillGate.Forbidden"/>.
    /// A person's Delete is for good, so it also erases a skill the agent already removed: for Delete, a removed skill is judged as if
    /// it were live (<see cref="SkillReach.VisibleIfLive"/>: its room, tags and guest mark still decide who may), and one the caller may
    /// not erase is not found rather than forbidden. Anything but Allowed returns <see cref="SkillActTarget.None"/>.
    /// </summary>
    public static async Task<(SkillGate Gate, SkillActTarget Target)> ActTargetAsync(IQuerySession q, Guid skillId, Person caller, SkillAct act,
        CancellationToken ct)
    {
        var skill = await q.LoadAsync<Skill>(skillId, ct);
        if (skill is null || skill.OrgId != caller.OrgId) return (SkillGate.NotFound, SkillActTarget.None);

        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(caller.OrgId), ct);
        var seen = act == SkillAct.Erase
            ? SkillReach.VisibleIfLive(skill, new PersonId(caller.Id), org)
            : SkillReach.Visible(skill, new PersonId(caller.Id), org);
        if (!seen) return (SkillGate.NotFound, SkillActTarget.None);

        var room = await RoomOfAsync(q, skill, ct);
        var may = act == SkillAct.Share ? SkillAuthority.MayShare(skill, room, caller) : SkillAuthority.MayErase(skill, room, caller);
        // A removed skill is never "forbidden", only not there (as Undo's gate answers).
        if (may) return (SkillGate.Allowed, new SkillActTarget(skill, null, room, org));
        return (skill.DeletedAt is null ? SkillGate.Forbidden : SkillGate.NotFound, SkillActTarget.None);
    }

    /// <summary>
    /// The gate of Undo: reads the change, its skill, the org and the room. A skill the caller may not see is
    /// <see cref="SkillGate.NotFound"/>, and one they may see and not undo is <see cref="SkillGate.Forbidden"/>. A removed skill is
    /// not <see cref="SkillReach.Visible"/> to anyone, so it is judged as if it were live (<see cref="SkillReach.VisibleIfLive"/>: its
    /// tags and guest mark still hide it), and then by <see cref="SkillAuthority.MayUndo"/> (the room's people, or an admin, or whoever
    /// shared it): anyone else reads it as not there, never as forbidden. <c>MayUndo</c> is handed the loaded change, which must be a
    /// version of the skill.
    /// </summary>
    public static async Task<(SkillGate Gate, SkillActTarget Target)> ChangeTargetAsync(IQuerySession q, Guid changeId, Person caller,
        CancellationToken ct)
    {
        var change = await q.LoadAsync<SkillVersion>(changeId, ct);
        if (change is null) return (SkillGate.NotFound, SkillActTarget.None);
        var skill = await q.LoadAsync<Skill>(change.SkillId, ct);
        if (skill is null || skill.OrgId != caller.OrgId) return (SkillGate.NotFound, SkillActTarget.None);

        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(caller.OrgId), ct);
        if (!SkillReach.VisibleIfLive(skill, new PersonId(caller.Id), org)) return (SkillGate.NotFound, SkillActTarget.None);

        var room = await RoomOfAsync(q, skill, ct);
        if (SkillAuthority.MayUndo(skill, change, room, caller)) return (SkillGate.Allowed, new SkillActTarget(skill, change, room, org));
        return (skill.DeletedAt is null ? SkillGate.Forbidden : SkillGate.NotFound, SkillActTarget.None);
    }

    /// <summary>
    /// What an allowed Share needs: the skill's current version (what the person was shown), the agent's own skill already holding the
    /// name and its current version (to tell a share that would change nothing), and, only when there is none, how many skills of the
    /// agent's own the agent has. The holder's version is read even when <see cref="Share"/> then refuses it as hidden from the caller
    /// (deciding that here would repeat the decision's rule).
    /// </summary>
    public static async Task<SkillActReads> ShareReadsAsync(IQuerySession q, SkillActTarget t, CancellationToken ct)
    {
        var skill = t.Skill!;
        var current = await CurrentOfAsync(q, skill, ct);
        var holder = await LiveHolderAsync(q, skill, SkillReach.Agent.ToString(), skill.Name, ct);
        if (holder is not null) return new SkillActReads(current, null, holder, await CurrentOfAsync(q, holder, ct), 0);
        return new SkillActReads(current, null, null, null, await LiveCountInAsync(q, skill, SkillReach.Agent.ToString(), ct));
    }

    /// <summary>
    /// What an allowed Undo needs: for the first version of a live skill, its current version (the content its removal keeps); for
    /// any other change of a live skill but a removal, the version before it and the current one (to tell an undo that would change
    /// nothing; the change itself when it is the current one); the live skill that holds the name the undo would write under (a
    /// removal's own name, or the earlier name of a rename), when it is not the skill itself; and, for the removal of a removed room's
    /// skill, how many live skills that room has (bringing it back must not make the 201st).
    /// </summary>
    public static async Task<SkillActReads> UndoReadsAsync(IQuerySession q, SkillActTarget t, CancellationToken ct)
    {
        var skill = t.Skill!;
        var change = t.Change!;
        var removal = change.Kind == SkillChangeKind.Deleted;
        SkillVersion? current = null;
        SkillVersion? previous = null;
        if (!removal && change.Number == 1)
        {
            if (skill.DeletedAt is null) current = await CurrentOfAsync(q, skill, ct);
        }
        else if (!removal && skill.DeletedAt is null)
        {
            var id = skill.Id;
            var before = change.Number - 1;
            previous = await q.Query<SkillVersion>().FirstOrDefaultAsync(v => v.SkillId == id && v.Number == before, ct);
            current = change.Id == skill.CurrentVersion ? change : await CurrentOfAsync(q, skill, ct);
        }

        var name = removal ? change.Name : previous?.Name;
        var holder = name is not null && (removal || name != skill.Name) ? await LiveHolderAsync(q, skill, skill.Reach, name, ct) : null;
        var count = removal && skill.DeletedAt is not null && !IsAgentsOwn(skill) ? await LiveCountInAsync(q, skill, skill.Reach, ct) : 0;
        return new SkillActReads(current, previous, holder, null, count);
    }

    /// <summary>
    /// Undo: puts the skill back as it was just before <see cref="SkillActTarget.Change"/>, as a new version of kind
    /// <see cref="SkillChangeKind.Restored"/> by the person; later changes stay in the history and tags never shrink. The first
    /// version (a create, a fork, an import, the first share) removes the skill, as the agent's delete does. A removal is brought
    /// back as it was, unless a live skill took the name meanwhile or the room has its 200 skills again (a conflict each), and unless the
    /// skill is the agent's own: that is shared again only by Share. Nothing to undo (already undone, a removed skill's earlier change, a
    /// removal already undone) is not found. Undoing the restore that brought a removed skill back removes it again (a real change, a
    /// version). An undo that would leave the skill exactly as it is (live, and <see cref="SameContent"/> with the same note: undoing
    /// a change a later one already reverted) writes no version: it marks the change undone and stores the head unchanged, so its
    /// version check still runs. A refusal changes nothing; an act changes the loaded skill and change and returns them.
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) Undo(SkillActTarget t, SkillActReads r, Person by, DateTimeOffset now)
    {
        var skill = t.Skill!;
        var change = t.Change!;
        var removed = skill.DeletedAt is not null;
        var standingRemoval = removed && change.Kind == SkillChangeKind.Deleted && change.Id == skill.CurrentVersion;
        if (change.UndoneAt is not null || (removed ? !standingRemoval : change.Kind == SkillChangeKind.Deleted))
            return (SkillActAnswer.NotFound, null);

        if (standingRemoval)
        {
            if (IsAgentsOwn(skill)) return (SkillActAnswer.NotFound, null);
            if (r.Holder is not null) return (SkillActAnswer.Conflict(SkillCopy.NameTakenNow), null);
            if (r.Count >= SkillLimits.MaxSkills) return (SkillActAnswer.Conflict(SkillCopy.TooManyToBringBack), null);
            return Restored(skill, change, change, by, now);
        }

        if (change.Number == 1)
        {
            if (r.Current is not { } kept || kept.SkillId != skill.Id) return (SkillActAnswer.NotFound, null);
            var removal = Built(skill, SkillChangeKind.Deleted, kept, kept.Note, kept.Findings, by, now);
            Stamp(skill, removal, removed: true, now);
            change.UndoneAt = now;
            // No pruning: a removed skill is erased after thirty days, and the change marked undone may be the oldest.
            return (SkillActAnswer.Done, new SkillChange { Head = skill, Version = removal, Undone = change });
        }

        if (r.Previous is not { } before) return (SkillActAnswer.Conflict(SkillCopy.VersionNotKept), null);
        if (r.Holder is not null) return (SkillActAnswer.Conflict(SkillCopy.NameTakenNow), null);
        if (before.Kind == SkillChangeKind.Deleted)
        {
            // Just before this change the skill was removed (this change brought it back): as it was then is removed again.
            var again = Built(skill, SkillChangeKind.Deleted, before, before.Note, before.Findings, by, now);
            Stamp(skill, again, removed: true, now);
            change.UndoneAt = now;
            return (SkillActAnswer.Done, new SkillChange { Head = skill, Version = again, Undone = change, PruneThrough = Oldest(again) });
        }
        if (r.Current is { } current && current.SkillId == skill.Id && SameContent(before, current) && before.Note == current.Note)
        {
            change.UndoneAt = now;
            return (SkillActAnswer.Done, new SkillChange { Head = skill, Undone = change });
        }
        return Restored(skill, before, change, by, now);
    }

    // A new Restored version holding `content` on the head, with `undone` marked undone (the version is built before the mark: the
    // two are the same version when a removal is undone).
    private static (SkillActAnswer, SkillChange?) Restored(Skill head, SkillVersion content, SkillVersion undone, Person by, DateTimeOffset now)
    {
        var version = Built(head, SkillChangeKind.Restored, content, content.Note, content.Findings, by, now);
        Stamp(head, version, removed: false, now);
        undone.UndoneAt = now;
        return (SkillActAnswer.Done, new SkillChange { Head = head, Version = version, Undone = undone, PruneThrough = Oldest(version) });
    }

    /// <summary>
    /// Share: writes what the person was shown (the shown name, description, body and files, never the note) as a new version of kind
    /// <see cref="SkillChangeKind.Shared"/> on the agent's own skill of that name, making it when there is none (at most
    /// <see cref="SkillLimits.MaxSkills"/>), and marks the source with the version shared. The agent's own skill adds the source's tags
    /// to its own (tags only grow: content shared under a tag earlier is still in its history, and an Undo can bring it back), is not
    /// marked as written without a guest, and belongs to no thread or turn: the person did it. The shown version must still be the
    /// skill's, else it is a conflict and nothing is written. An agent's own skill of the name that the caller may not see is not
    /// theirs to write over: a conflict, as the tool path's own refusal of a name held by a skill its audience may not use. A share
    /// that would change nothing (<see cref="SameContent"/>, and no tag the agent's own skill lacks: a repeat, a double click) writes no
    /// version; it stores the agent's own skill unchanged (its version check still runs) and marks the source when its mark is not this
    /// version yet. This is the only code that makes a skill of the agent's
    /// own reach, or writes one from a room's. A refusal changes nothing; an act changes the loaded source (and the agent's own skill,
    /// when there is one) and returns them.
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) Share(SkillActTarget t, SkillActReads r, int shownVersion, Person by,
        DateTimeOffset now)
    {
        var source = t.Skill!;
        if (shownVersion != source.Version) return (SkillActAnswer.Conflict(SkillCopy.ChangedSinceShown), null);
        if (r.Current is not { } shown || shown.SkillId != source.Id) return (SkillActAnswer.NotFound, null);

        if (r.Holder is { } held)
        {
            if (!SkillReach.Visible(held, new PersonId(by.Id), t.Org!)) return (SkillActAnswer.Conflict(SkillCopy.SharedNameHidden), null);
            // (An agent's own version never has a note: only Share writes its content, and Share never copies one.)
            if (r.HolderCurrent is { } heldNow && heldNow.SkillId == held.Id && SameContent(shown, heldNow) && source.Tags.All(held.Tags.Contains))
            {
                // The head is stored unchanged, so its version check still runs: a change landing first makes this the loser.
                if (source.SharedVersion == source.Version) return (SkillActAnswer.Done, new SkillChange { Head = held });
                source.SharedVersion = source.Version;
                return (SkillActAnswer.Done, new SkillChange { Head = held, Source = source });
            }
        }

        var isNew = r.Holder is null;
        if (isNew && r.Count >= SkillLimits.MaxSkills) return (SkillActAnswer.Conflict(SkillCopy.TooManyShared), null);
        // Only Share and Undo write the agent's own skills, so one never holds a private, imported, dropped or written-without-a-guest
        // mark to clear (Undo copies none of them).
        var head = r.Holder ?? new Skill { Id = Guid.NewGuid(), OrgId = source.OrgId, Agent = source.Agent, Reach = SkillReach.Agent.ToString(), CreatedAt = now };

        // What was shown, minus the note: a finding in the note is a finding of the note.
        var findings = shown.Findings.Where(f => f.Place != "note").ToList();
        var version = Built(head, SkillChangeKind.Shared, shown, "", findings, by, now);
        Stamp(head, version, removed: false, now);
        head.Tags = [.. head.Tags.Concat(source.Tags).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

        source.SharedVersion = source.Version;
        return (SkillActAnswer.Done, new SkillChange { Head = head, IsNew = isNew, Source = source, Version = version, PruneThrough = Oldest(version) });
    }

    /// <summary>
    /// Delete, by a person: erases the skill and every version of it, for good. (Whether the caller may is the gate's: it never refuses.)
    /// </summary>
    public static SkillChange Erase(SkillActTarget t) => new() { Erased = t.Skill!.Id };

    // A version of `head`'s skill, the next number, by a person, holding `content` (with the given note and findings).
    private static SkillVersion Built(Skill head, SkillChangeKind kind, SkillVersion content, string note, IEnumerable<SpecificFinding> findings,
        Person by, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        SkillId = head.Id,
        OrgId = head.OrgId,
        Agent = head.Agent,
        Reach = head.Reach,
        Number = head.Version + 1,
        Kind = kind,
        By = SkillAuthor.Person,
        Person = by.Id,
        At = now,
        Name = content.Name,
        Description = content.Description,
        Body = content.Body,
        Note = note,
        Files = [.. content.Files],
        Findings = [.. findings],
    };

    /// <summary>
    /// Whether two versions hold the same skill as a person reads it: the same name, description and body, and the same files (each
    /// path and text, in order). The note is compared by the caller where it counts (a share never carries one).
    /// </summary>
    private static bool SameContent(SkillVersion a, SkillVersion b) =>
        a.Name == b.Name && a.Description == b.Description && a.Body == b.Body && a.Files.SequenceEqual(b.Files);

    // The head after `v` is its current version: removed or live, with the content, the marks and the live key that go with it.
    private static void Stamp(Skill head, SkillVersion v, bool removed, DateTimeOffset now)
    {
        head.Name = v.Name;
        head.Description = v.Description;
        head.DeletedAt = removed ? now : null;
        head.LiveKey = removed ? $"{head.Reach}|{head.Name}|{head.Id:N}" : $"{head.Reach}|{head.Name}";
        head.BodyBytes = Encoding.UTF8.GetByteCount(v.Body);
        head.FilesBytes = FilesBytes(v.Files);
        head.FindingKinds = [.. v.Findings.Select(f => f.Kind).Distinct().Order()];
        head.Version = v.Number;
        head.CurrentVersion = v.Id;
        head.UpdatedAt = now;
    }

    // The versions beyond the newest fifty go (never the one just written).
    private static int? Oldest(SkillVersion added) => added.Number > SkillLimits.MaxVersions ? added.Number - SkillLimits.MaxVersions : null;

    private static bool IsAgentsOwn(Skill skill) => SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Agent;

    private static async Task<Room?> RoomOfAsync(IQuerySession q, Skill skill, CancellationToken ct) =>
        SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Room ? await q.LoadAsync<Room>(reach.Room, ct) : null;

    // The skill's current version, or null when it is gone or another skill's (the skill then reads as nothing).
    private static async Task<SkillVersion?> CurrentOfAsync(IQuerySession q, Skill skill, CancellationToken ct)
    {
        var version = await q.LoadAsync<SkillVersion>(skill.CurrentVersion, ct);
        return version is not null && version.SkillId == skill.Id ? version : null;
    }

    // How many live skills of `reach` the agent of `skill` has (the 200 limit).
    private static Task<int> LiveCountInAsync(IQuerySession q, Skill skill, string reach, CancellationToken ct)
    {
        var orgId = skill.OrgId;
        var agent = skill.Agent;
        return q.Query<Skill>().CountAsync(s => s.OrgId == orgId && s.Agent == agent && s.Reach == reach && s.DeletedAt == null, ct);
    }

    // The live skill of this agent holding `name` in `reach` (the unique index's own key), other than `skill` itself.
    private static Task<Skill?> LiveHolderAsync(IQuerySession q, Skill skill, string reach, string name, CancellationToken ct)
    {
        var orgId = skill.OrgId;
        var agent = skill.Agent;
        var key = $"{reach}|{name}";
        var self = skill.Id;
        return q.Query<Skill>().FirstOrDefaultAsync(s => s.OrgId == orgId && s.Agent == agent && s.LiveKey == key && s.Id != self, ct);
    }

    // A skill's content while a change is made to it.
    private sealed class Draft(string name, string description, string body, string note, List<SkillFile> files,
        List<SpecificFinding>? findings = null)
    {
        /// <summary>What the specifics check found in the version this content came from (copied onto a delete's version).</summary>
        public List<SpecificFinding> Findings { get; } = findings ?? [];
        public string Name { get; set; } = name;
        public string Description { get; set; } = description;
        public string Body { get; set; } = body;
        public string Note { get; set; } = note;
        public List<SkillFile> Files { get; } = files;
    }

    /// <summary>
    /// The rules every write follows, in order: the room (1), what the turn read (2, 2b), the arguments (3), the name here (4),
    /// in place or forked (5), the change (6), the limits (7), then the marks, the check, the version and the clean-up (8, 9).
    /// <paramref name="invalid"/> is the argument check's sentence, or null. <paramref name="apply"/> makes the change on the
    /// content and answers a refusal, or null.
    /// </summary>
    private Task<SkillOutcome> ChangeAsync(SkillWrite w, string name, string? invalid, SkillChangeKind kind, Func<Draft, string?>? apply,
        CancellationToken ct) =>
        WriteAsync(w, async () =>
        {
            var org = await snapshots.GetAsync(w.Use.Org, ct);
            if (Gate(w, org, name) is { } closed) return closed;
            if (invalid is not null) return Refused(invalid);

            var reach = SkillReach.InRoom(w.Use.Room!.Value);
            var now = _clock.GetUtcNow();
            var hit = await ResolveInAsync(w.Use, org, name, ct, bundledToo: false);

            Skill head;
            Draft draft;
            var made = kind;
            if (kind == SkillChangeKind.Created)
            {
                if (hit is not null) return Refused(SkillCopy.Exists(name));
                head = NewHead(w, reach, now);
                draft = new Draft(name, "", "", "", []);
            }
            else
            {
                if (hit?.Stored is null || await ContentAsync(hit.Stored, ct) is not { } content) return NotFound(name);
                if (hit.Stored is { } stored && stored.Reach == reach.ToString())
                {
                    head = stored;
                    draft = content;
                }
                else if (kind == SkillChangeKind.Deleted)
                {
                    return Refused(SkillCopy.SharedElsewhere(name));
                }
                else
                {
                    // The agent's own skill is never changed from here: this room gets its
                    // own version, with what the source was built from, and never its note.
                    head = NewHead(w, reach, now);
                    head.ForkedFrom = hit.Stored!.Id;
                    head.Tags = [.. hit.Stored.Tags];
                    draft = new Draft(content.Name, content.Description, content.Body, "", [.. content.Files]);
                    made = SkillChangeKind.Forked;
                }
            }

            if (apply?.Invoke(draft) is { } refused) return Refused(refused);
            if (draft.Name != name && await ResolveInAsync(w.Use, org, draft.Name, ct, bundledToo: false) is not null)
                return Refused(SkillCopy.Exists(draft.Name));
            var isNew = head.Version == 0;
            // A name taken in this room by a skill this audience may not use: answered at once, never by losing to the unique index.
            if ((isNew || draft.Name != name) && await LiveKeyTakenAsync(w.Use, reach, draft.Name, ct))
                return Refused(SkillCopy.NameUnusable(draft.Name));
            // A delete leaves the content as it was, so it is never refused for it (a limit may have been lowered since).
            if (kind != SkillChangeKind.Deleted && Totals(draft) is { } over) return Refused(over);
            if (isNew && await LiveCountAsync(w.Use, reach, ct) >= SkillLimits.MaxSkills) return Refused(SkillCopy.TooManySkills);

            IReadOnlyCollection<string> people = [];
            if (kind != SkillChangeKind.Deleted)
            {
                var orgId = w.Use.Org.Value;
                people = await session.Query<Person>().Where(p => p.OrgId == orgId).Select(p => p.DisplayName).ToListAsync(ct);
            }
            await PurgeRemovedAsync(session, w.Use.Agent, reach, now, ct);
            var noGuest = !w.Use.Audience.Any(p => org.People.TryGetValue(p, out var role) && role == OrgRole.Guest);
            return Stage(w, head, isNew, made, draft, people, noGuest, now);
        }, ct);

    // Rules 1, 2 and 2b: a room that is here with everyone in it, and a turn that read nothing it may not keep here.
    private static SkillOutcome? Gate(SkillWrite w, OrgSnapshot org, string name)
    {
        var use = w.Use;
        if (use.Room is not { } room || use.Audience.Count == 0
            || !org.RoomMembers.TryGetValue(room, out var members) || !use.Audience.All(members.Contains))
            return NotFound(name);
        // Ruling 1: in the person's own private room, what the turn read is theirs, and only they can use the skill.
        if (w.ReadPrivate && PrivateRoomPerson(use) is null) return Refused(SkillCopy.ReadPrivate);
        if (w.ReadOutside) return Refused(SkillCopy.ReadOutside);
        return null;
    }

    // The one person whose private room with the agent this is, when the audience is exactly them.
    private static PersonId? PrivateRoomPerson(SkillUse use) =>
        use.Audience.Count == 1 && use.Room is { } room && Room.PrivateRoomId(use.Audience.Single(), use.Agent) == room.Value
            ? use.Audience.Single()
            : null;

    private static Skill NewHead(SkillWrite w, SkillReach reach, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = w.Use.Org.Value,
        Agent = w.Use.Agent.Value,
        Reach = reach.ToString(),
        PrivateTo = PrivateRoomPerson(w.Use)?.Value,
        CreatedAt = now,
    };

    // What a stored skill holds now, or null when its current version is gone (it reads as no skill).
    private async Task<Draft?> ContentAsync(Skill head, CancellationToken ct)
    {
        var version = await session.LoadAsync<SkillVersion>(head.CurrentVersion, ct);
        if (version is null || version.SkillId != head.Id) return null;
        return new Draft(head.Name, head.Description, version.Body, version.Note, [.. version.Files], [.. version.Findings]);
    }

    // Whether any live skill of this agent holds the name in this reach, whoever may use it (the unique index's own key).
    private async Task<bool> LiveKeyTakenAsync(SkillUse use, SkillReach reach, string name, CancellationToken ct)
    {
        var orgId = use.Org.Value;
        var agent = use.Agent.Value;
        var key = $"{reach}|{name}";
        return await session.Query<Skill>().AnyAsync(s => s.OrgId == orgId && s.Agent == agent && s.LiveKey == key, ct);
    }

    // Rule 7: this agent's live skills of this one reach.
    private async Task<int> LiveCountAsync(SkillUse use, SkillReach reach, CancellationToken ct)
    {
        var orgId = use.Org.Value;
        var agent = use.Agent.Value;
        var reachText = reach.ToString();
        return await session.Query<Skill>().CountAsync(s => s.OrgId == orgId && s.Agent == agent && s.Reach == reachText && s.DeletedAt == null, ct);
    }

    // Rule 8 (and 9 for a delete): the marks, the check, the new version, and the oldest versions beyond the newest fifty.
    // The guest mark comes from who is listening, as the org snapshot has them, not from a flag the caller sets.
    private SkillOutcome Stage(SkillWrite w, Skill head, bool isNew, SkillChangeKind kind, Draft d, IReadOnlyCollection<string> people,
        bool noGuest, DateTimeOffset now)
    {
        // A delete keeps the content, so it keeps the findings of the version before it.
        var findings = kind == SkillChangeKind.Deleted ? d.Findings : SkillSpecifics.Check(d.Description, d.Body, d.Note, d.Files, people, name: d.Name);
        var change = Guid.NewGuid();

        head.Name = d.Name;
        head.Description = d.Description;
        if (kind == SkillChangeKind.Deleted) head.DeletedAt = now;
        head.LiveKey = head.DeletedAt is null ? $"{head.Reach}|{head.Name}" : $"{head.Reach}|{head.Name}|{head.Id:N}";
        head.BodyBytes = Encoding.UTF8.GetByteCount(d.Body);
        head.FilesBytes = FilesBytes(d.Files);
        head.Tags = [.. head.Tags.Concat(w.SourceTags).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        head.WrittenWithoutGuest |= noGuest;
        head.FindingKinds = [.. findings.Select(f => f.Kind).Distinct().Order()];
        head.Version++;
        head.CurrentVersion = change;
        head.UpdatedAt = now;

        var version = new SkillVersion
        {
            Id = change,
            SkillId = head.Id,
            OrgId = head.OrgId,
            Agent = head.Agent,
            Reach = head.Reach,
            Number = head.Version,
            Kind = kind,
            By = w.By,
            Person = w.Person?.Value,
            ThreadId = w.Thread?.Value,
            TurnId = w.Turn?.Value,
            CallId = w.CallId,
            At = now,
            Name = d.Name,
            Description = d.Description,
            Body = d.Body,
            Note = d.Note,
            Files = d.Files,
            Findings = [.. findings],
            Evidence = w.Evidence,
            EvidenceMessages = [.. w.EvidenceMessages ?? []],
        };

        if (isNew) session.Insert(head);
        else session.Update(head);
        session.Insert(version);

        if (head.Version > SkillLimits.MaxVersions)
        {
            // The current version is the newest, so it is never among these; it is excluded all the same, because a head whose
            // current version is gone reads as no skill.
            var skillId = head.Id;
            var oldest = head.Version - SkillLimits.MaxVersions;
            session.DeleteWhere<SkillVersion>(v => v.SkillId == skillId && v.Number <= oldest && v.Id != change);
        }

        return new SkillOutcome(SkillResult.Done, SkillCopy.Notice(kind, d.Name), head, change, kind);
    }

    /// <summary>
    /// Runs one read-and-write and saves what it staged. When another write got there first (the head's version moved on, or the
    /// unique index refused a second live skill of the name) it reads again from the start and tries again, up to
    /// <see cref="WriteAttempts"/> times; then it is refused with <see cref="SkillCopy.ChangedWhileSaving"/>, never thrown. Any other
    /// failure is logged (its type and SQL state, and ids: never its message, which can hold the skill's name), what it staged is
    /// dropped, and it is thrown.
    /// </summary>
    private async Task<SkillOutcome> WriteAsync(SkillWrite w, Func<Task<SkillOutcome>> attempt, CancellationToken ct)
    {
        try
        {
            return await TryWriteAsync(attempt, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            session.EjectAllPendingChanges();
            logger.LogWarning("A skill write failed: {ExceptionType}, SQL state {SqlState}, org {OrgId}, agent {AgentId}, room {RoomId}, turn {TurnId}",
                e.GetType().Name, SqlState(e), w.Use.Org.Value, w.Use.Agent.Value, w.Use.Room?.Value, w.Turn?.Value);
            throw;
        }
    }

    private static string? SqlState(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is DbException { SqlState: { } state }) return state;
        return null;
    }

    private async Task<SkillOutcome> TryWriteAsync(Func<Task<SkillOutcome>> attempt, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            session.EjectAllPendingChanges();
            var outcome = await attempt();
            if (outcome.Result != SkillResult.Done)
            {
                session.EjectAllPendingChanges();
                return outcome;
            }
            try
            {
                await session.SaveChangesAsync(ct);
                return outcome;
            }
            catch (Exception e) when (StoreRaces.IsLostRace(e))
            {
                if (n == WriteAttempts)
                {
                    session.EjectAllPendingChanges();
                    return Refused(SkillCopy.ChangedWhileSaving);
                }
            }
        }
    }

    private static SkillOutcome Refused(string why) => new(SkillResult.Refused, why);

    private static SkillOutcome NotFound(string name) => new(SkillResult.NotFound, SkillCopy.NotFound(name));

    private static string? NameRefusal(string name) => LegalName(name) ? null : SkillCopy.NameRule;

    // One line (no control character, nor a line or paragraph separator), 1 to 200 characters once trimmed.
    private static string? DescriptionRefusal(string description)
    {
        var d = description.Trim();
        var oneLine = d.Length is >= 1 and <= SkillLimits.MaxDescriptionChars && !d.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
        return oneLine ? null : SkillCopy.DescriptionRule;
    }

    // Rule 6, the parts that need no skill: what a patch was given.
    private static string? PatchRefusal(string? find, string? replace, string? body, string? description, string? newName)
    {
        if (body is not null && find is not null) return SkillCopy.NotBoth;
        if (replace is not null && find is null) return SkillCopy.ReplaceNeedsFind;
        if (find is not null && replace is null) return SkillCopy.Needs("patch", ["replace"]);
        if (find is null && body is null && description is null && newName is null) return SkillCopy.PatchNeeds;
        if (description is not null && DescriptionRefusal(description) is { } d) return d;
        if (newName is not null && NameRefusal(newName) is { } n) return n;
        return null;
    }

    private static readonly string[] FolderPrefixes = ["references/", "scripts/", "templates/"];

    /// <summary>A file's path: under references/, scripts/ or templates/, at most 200 characters, no backslash, no control character, no empty, '.' or '..' segment.</summary>
    private static string? PathRefusal(string path)
    {
        var legal = path.Length <= SkillLimits.MaxPathChars
            && !path.Contains('\\')
            && !path.Any(char.IsControl)
            && FolderPrefixes.Any(p => path.StartsWith(p, StringComparison.Ordinal))
            && path.Split('/').All(s => s is not ("" or "." or ".."));
        return legal ? null : SkillCopy.PathRule;
    }

    // The limits on what the change leaves: text only, the body's size, the files' number and size.
    private static string? Totals(Draft d)
    {
        if (d.Body.Contains('\0') || d.Note.Contains('\0') || d.Files.Any(f => f.Text.Contains('\0'))) return SkillCopy.FileIsText;
        if (Encoding.UTF8.GetByteCount(d.Body) > SkillLimits.MaxBodyBytes) return SkillCopy.BodyTooLong;
        if (Encoding.UTF8.GetByteCount(d.Note) > SkillLimits.MaxNoteBytes) return SkillCopy.NoteTooLong;
        if (d.Files.Count > SkillLimits.MaxFiles) return SkillCopy.TooManyFiles;
        if (FilesBytes(d.Files) > SkillLimits.MaxFilesBytes) return SkillCopy.FilesTooLarge;
        return null;
    }

    private static long FilesBytes(IEnumerable<SkillFile> files) => files.Sum(f => (long)Encoding.UTF8.GetByteCount(f.Text));

    // How many places find occurs at, overlapping ones included (an empty find is at none).
    private static int Places(string text, string find)
    {
        if (find.Length == 0) return 0;
        var count = 0;
        for (var at = text.IndexOf(find, StringComparison.Ordinal); at >= 0; at = text.IndexOf(find, at + 1, StringComparison.Ordinal))
            count++;
        return count;
    }

    // The live heads of this agent (one name, or all) that SkillReach.Usable allows. The query narrows; Usable decides.
    private static async Task<IReadOnlyList<Skill>> UsableAsync(IQuerySession query, SkillUse use, OrgSnapshot org, string? name,
        CancellationToken ct)
    {
        var orgId = use.Org.Value;
        var agent = use.Agent.Value;
        var heads = query.Query<Skill>().Where(s => s.OrgId == orgId && s.Agent == agent && s.DeletedAt == null);
        if (name is not null) heads = heads.Where(s => s.Name == name);
        return [.. (await heads.ToListAsync(ct)).Where(s => SkillReach.Usable(s, use, org))];
    }

    // One skill per name: the lowest rank (live names are unique within a reach, so there is never a tie).
    private static Dictionary<string, Skill> Winners(IEnumerable<Skill> usable, SkillUse use) =>
        usable
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(s => Rank(s, use)).First(),
                StringComparer.Ordinal);

    // 0: the conversation's own room. 1: the agent's own. (No other reach is usable, so none is ranked.)
    private static int Rank(Skill skill, SkillUse use) =>
        SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Agent ? 1 : 0;

    /// <summary>
    /// The shape of every stored name: 2 to 64 characters, a lower-case letter, then lower-case letters, digits or dashes
    /// (<c>^[a-z][a-z0-9-]{1,63}\z</c>). A write refuses any other name; a read answers it as no skill.
    /// </summary>
    public static bool LegalName(string? name)
    {
        if (name is null || name.Length < SkillLimits.MinNameChars || name.Length > SkillLimits.MaxNameChars) return false;
        if (name[0] is < 'a' or > 'z') return false;
        return name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }
}
