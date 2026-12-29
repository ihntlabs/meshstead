using System.Data.Common;
using System.Text;
using Marten;
using Marten.Patching;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Skills;

/// <summary>One line of the skills block in the head: a skill's name and description, and nothing else.</summary>
public sealed record SkillIndexLine(string Name, string Description);

/// <summary>
/// The skills block of the head: its <paramref name="Lines"/>.
/// </summary>
public sealed record SkillIndex(IReadOnlyList<SkillIndexLine> Lines);

/// <summary>The skill a name resolves to in one conversation. Exactly one of the two is set.</summary>
public sealed record ResolvedSkill(Skill? Stored, BundledSkill? Bundled);

/// <summary>
/// A skill as <c>skill_view</c> shows it. <paramref name="Version"/> is the stored version shown (null for a bundled skill).
/// </summary>
public sealed record SkillText(string Name, string Description, string Body, IReadOnlyList<SkillFile> Files,
    Guid? Version = null);

/// <summary>Quiet-thread usage and friction counts attributed to a skill since the last review.</summary>
public sealed record SkillUsageDelta(int Uses, int FrictionUses, DateTimeOffset LastUsedAt);

/// <summary>One skill as a review is shown it.</summary>
public sealed record SkillReviewLine(
    string Name,
    string Description,
    long BodyBytes = 0,
    int UseCount = 0,
    int FrictionUseCount = 0,
    DateTimeOffset? LastUsedAt = null,
    DateTimeOffset? CreatedAt = null,
    bool HumanBacked = false);

/// <summary>The skills a review may use.</summary>
public sealed record SkillReviewIndex(IReadOnlyList<SkillReviewLine> Lines);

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
    public static async Task<SkillIndex> IndexAsync(IQuerySession query, IBundledSkills bundled, SkillUse use,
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
        return new SkillIndex([.. lines.OrderBy(l => l.Name, StringComparer.Ordinal)]);
    }

    /// <summary>The stored skills a review of <paramref name="use"/> may read (<see cref="IndexAsync"/>'s).</summary>
    public static async Task<SkillReviewIndex> ReviewIndexAsync(IQuerySession query, SkillUse use, OrgSnapshot org, CancellationToken ct)
    {
        var skills = Winners(await UsableAsync(query, use, org, name: null, ct), use).Values.ToList();
        HashSet<Guid> humanBackedIds = [];
        if (skills.Count > 0)
        {
            var ids = skills.Select(s => s.Id).ToArray();
            humanBackedIds = (await query.Query<SkillVersion>()
                .Where(v => v.SkillId.IsOneOf(ids) && v.UndoneAt == null
                    && (v.By == SkillAuthor.Person || v.By == SkillAuthor.Import || v.Evidence == SkillEvidence.PersonCorrection))
                .Select(v => v.SkillId)
                .Distinct()
                .ToListAsync(ct))
                .ToHashSet();
        }
        return new SkillReviewIndex(
            [.. skills.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => new SkillReviewLine(
                s.Name,
                s.Description,
                s.BodyBytes,
                s.UseCount,
                s.FrictionUseCount,
                s.LastUsedAt,
                s.CreatedAt,
                s.Imported || humanBackedIds.Contains(s.Id)))]);
    }

    /// <summary>
    /// Records quiet-thread skill usage and friction counts onto usable stored skills; the caller saves.
    /// Skips deltas older than <see cref="Skill.TelemetryResetAt"/> so a freshly edited skill starts clean.
    /// </summary>
    public static async Task RecordTelemetryAsync(IDocumentSession session, SkillUse use, OrgSnapshot org,
        IReadOnlyDictionary<string, SkillUsageDelta> deltas, CancellationToken ct)
    {
        if (deltas.Count == 0) return;
        var winners = Winners(await UsableAsync(session, use, org, name: null, ct), use);
        foreach (var (name, delta) in deltas)
        {
            if (delta.Uses <= 0 && delta.FrictionUses <= 0) continue;
            if (!winners.TryGetValue(name, out var skill) || skill.DeletedAt is not null) continue;
            if (skill.TelemetryResetAt is { } resetAt && delta.LastUsedAt < resetAt) continue;
            skill.UseCount += delta.Uses;
            skill.FrictionUseCount += delta.FrictionUses;
            skill.LastUsedAt = skill.LastUsedAt is { } prev && prev > delta.LastUsedAt ? prev : delta.LastUsedAt;
            session.Update(skill);
        }
    }

    /// <summary>
    /// Marks as reviewed each room's skill that is still at one of <paramref name="versions"/> (what a review read or wrote); the caller
    /// saves. A skill that has moved on is left for the next review.
    /// </summary>
    public static async Task MarkReviewedAsync(IDocumentSession session, SkillReach reach, IReadOnlyCollection<Guid> versions, DateTimeOffset at, CancellationToken ct)
    {
        var ids = versions.ToArray();
        var reachText = reach.ToString();
        foreach (var skill in await session.Query<Skill>().Where(s => s.Reach == reachText && s.DeletedAt == null && s.CurrentVersion.IsOneOf(ids)).ToListAsync(ct))
        {
            skill.ReviewedAt = at;
            session.Update(skill);
        }
    }

    /// <summary>The skill <paramref name="name"/> is in this conversation, or null when it is none that is usable.</summary>
    public async Task<ResolvedSkill?> ResolveAsync(SkillUse use, string name, CancellationToken ct) =>
        (await ResolveWithOrgAsync(use, name, ct)).Resolved;

    /// <summary>The skill <paramref name="name"/> in full (its current version), or null when it does not resolve.</summary>
    public async Task<SkillText?> ViewAsync(SkillUse use, string name, CancellationToken ct)
    {
        var (resolved, _) = await ResolveWithOrgAsync(use, name, ct);
        if (resolved is null) return null;

        if (resolved.Bundled is { } b)
            return new SkillText(b.Name, b.Description, b.Body, b.Files);

        var head = resolved.Stored!;
        var version = await session.LoadAsync<SkillVersion>(head.CurrentVersion, ct);
        // A head whose current version is gone, or is another skill's, shows nothing.
        if (version is null || version.SkillId != head.Id) return null;

        return new SkillText(head.Name, head.Description, version.Body, version.Files, version.Id);
    }

    /// <summary>Read-only lookup of a skill in full for turn-time <c>/skill</c> slash command expansion.</summary>
    public static async Task<SkillText?> ViewAsync(
        IQuerySession query,
        IBundledSkills bundled,
        SkillUse use,
        OrgSnapshot org,
        string name,
        CancellationToken ct)
    {
        if (!LegalName(name)) return null;
        var winners = Winners(await UsableAsync(query, use, org, name, ct), use);
        if (winners.TryGetValue(name, out var head))
        {
            var version = await query.LoadAsync<SkillVersion>(head.CurrentVersion, ct);
            if (version is null || version.SkillId != head.Id) return null;
            return new SkillText(head.Name, head.Description, version.Body, version.Files, version.Id);
        }

        if (SkillReach.BundledUsable(use, org)
            && bundled.All.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal)) is { } b)
        {
            return new SkillText(b.Name, b.Description, b.Body, b.Files);
        }
        return null;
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
            if (at >= 0 && d.Files[at].Text == content) return SkillCopy.ChangesNothing;
            if (at >= 0) d.Files[at] = new SkillFile(path, content);
            else d.Files.Add(new SkillFile(path, content));
            return null;
        }, ct);

    /// <summary>Removes a skill's file at <paramref name="path"/>.</summary>
    public Task<SkillOutcome> RemoveFileAsync(SkillWrite w, string name, string path, CancellationToken ct) =>
        ChangeAsync(w, name, NameRefusal(name) ?? PathRefusal(path), SkillChangeKind.FileRemoved, d =>
            d.Files.RemoveAll(f => string.Equals(f.Path, path, StringComparison.Ordinal)) == 0 ? SkillCopy.NoSuchFile(name, path) : null, ct);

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

    /// <summary>Stages the erasure of a room's skills, all their versions, and the reviews of its chats. Reach <c>agent</c> is never touched; the caller saves.</summary>
    public static void EraseRoom(IDocumentSession session, Guid roomId)
    {
        var reach = SkillReach.InRoom(new RoomId(roomId)).ToString();
        session.DeleteWhere<SkillVersion>(v => v.Reach == reach);
        session.DeleteWhere<Skill>(s => s.Reach == reach);
        session.DeleteWhere<SkillReview>(r => r.RoomId == roomId);
    }

    /// <summary>Lists all private skills written for <paramref name="personId"/> (<see cref="Skill.PrivateTo"/>) and all of their versions, for personal data export.</summary>
    public static async Task<(IReadOnlyList<Skill> Skills, IReadOnlyList<SkillVersion> Versions)> ListPrivateForExportAsync(
        IQuerySession q,
        Guid orgId,
        Guid personId,
        CancellationToken ct)
    {
        var skills = await q.Query<Skill>()
            .Where(s => s.OrgId == orgId && s.PrivateTo == personId)
            .OrderBy(s => s.Name)
            .ThenBy(s => s.Id)
            .ToListAsync(ct);
        if (skills.Count == 0)
            return ([], []);

        var skillIds = skills.Select(s => s.Id).ToArray();
        var versions = await q.Query<SkillVersion>()
            .Where(v => v.SkillId.IsOneOf(skillIds))
            .OrderBy(v => v.SkillId)
            .ThenBy(v => v.Number)
            .ToListAsync(ct);
        return (skills, versions);
    }

    /// <summary>Stages the erasure of all private skills written for <paramref name="personId"/> (<see cref="Skill.PrivateTo"/>) and all of their versions.</summary>
    public static async Task ErasePersonPrivateAsync(IDocumentSession session, Guid orgId, Guid personId, CancellationToken ct)
    {
        var privateSkillIds = (await session.Query<Skill>()
            .Where(s => s.OrgId == orgId && s.PrivateTo == personId)
            .Select(s => s.Id)
            .ToListAsync(ct))
            .ToArray();
        if (privateSkillIds.Length > 0)
            session.DeleteWhere<SkillVersion>(v => privateSkillIds.Contains(v.SkillId));
        session.DeleteWhere<Skill>(s => s.OrgId == orgId && s.PrivateTo == personId);
    }

    /// <summary>
    /// Stages what an erased chat leaves in no skill: its versions' ids of it and of its messages, and its reviews. What was learned there
    /// stays. Field by field, so a mark made on a version meanwhile (an undo's) is kept; the caller saves.
    /// </summary>
    public static void ForgetThread(IDocumentSession session, Guid threadId)
    {
        session.Patch<SkillVersion>(v => v.ThreadId == threadId)
            .Set(v => v.EvidenceMessages, new List<Guid>())
            .Delete(v => v.TurnId!)
            .Delete(v => v.CallId!)
            .Delete(v => v.ThreadId!);
        session.DeleteWhere<SkillReview>(r => r.ThreadId == threadId);
    }

    // ---- what a person does from the Skills page: Undo, Share, Delete ----
    //
    // The gates and reads are static (an endpoint's loader calls them with its session); the decisions are pure but for the documents
    // they were handed. An endpoint decides once (in its Validate): a refusal changes nothing, and an act changes the loaded documents
    // and returns them to be written as a SkillChange. Share (below) is the only code that makes a skill of the agent's own reach, or
    // writes one from a room's; Undo writes versions of the agent's own too (a restore, a removal), but only ever the reach the skill
    // already has, and refuses to bring a removed shared skill back.

    /// <summary>
    /// The gate of Share, Edit and Delete: reads the skill, the org as it is now and, for a room's skill, the room, and nothing else. A skill
    /// the caller may not see (<see cref="SkillReach.Visible"/>: not in its room, off a tag rule, deleted, another org's) is
    /// <see cref="SkillGate.NotFound"/>; one they may see and may not <paramref name="act"/> on is <see cref="SkillGate.Forbidden"/>.
    /// A person's Delete is for good, so it also erases a skill the agent already removed: for Delete, a removed skill is judged as if
    /// it were live (<see cref="SkillReach.VisibleIfLive"/>: its room and tags still decide who may), and one the caller may
    /// not erase is not found rather than forbidden. Anything but Allowed returns <see cref="SkillActTarget.None"/>.
    /// </summary>
    public static async Task<(SkillGate Gate, SkillActTarget Target)> ActTargetAsync(IQuerySession q, Guid skillId, Person caller, SkillAct act,
        CancellationToken ct)
    {
        var skill = await q.LoadAsync<Skill>(skillId, ct);
        if (skill is null || skill.OrgId != caller.OrgId) return (SkillGate.NotFound, SkillActTarget.None);

        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(caller.OrgId), ct);
        var agents = IsLibrarySkill(skill) ? await AgentsOfAsync(q, caller.OrgId, ct) : null;
        var seen = act == SkillAct.Erase
            ? SkillReach.VisibleIfLive(skill, new PersonId(caller.Id), org, agents)
            : SkillReach.Visible(skill, new PersonId(caller.Id), org, agents);
        if (!seen) return (SkillGate.NotFound, SkillActTarget.None);

        var room = await RoomOfAsync(q, skill, ct);
        var may = act switch
        {
            SkillAct.Share => SkillAuthority.MayShare(skill, room, caller),
            SkillAct.ManageSharing => SkillAuthority.MayManageSharing(skill, caller),
            SkillAct.Edit => SkillAuthority.MayEdit(skill, room, caller),
            _ => SkillAuthority.MayErase(skill, room, caller),
        };
        // A removed skill is never "forbidden", only not there (as Undo's gate answers).
        if (may) return (SkillGate.Allowed, new SkillActTarget(skill, null, room, org, agents));
        return (skill.DeletedAt is null ? SkillGate.Forbidden : SkillGate.NotFound, SkillActTarget.None);
    }

    /// <summary>
    /// The gate of Undo: reads the change, its skill, the org and the room. A skill the caller may not see is
    /// <see cref="SkillGate.NotFound"/>, and one they may see and not undo is <see cref="SkillGate.Forbidden"/>. A removed skill is
    /// not <see cref="SkillReach.Visible"/> to anyone, so it is judged as if it were live (<see cref="SkillReach.VisibleIfLive"/>: its
    /// tags still hide it), and then by <see cref="SkillAuthority.MayUndo"/> (the room's people, or an admin for library skills):
    /// anyone else reads it as not there, never as forbidden. <c>MayUndo</c> is handed the loaded change, which must be a version of the skill.
    /// </summary>
    public static async Task<(SkillGate Gate, SkillActTarget Target)> ChangeTargetAsync(IQuerySession q, Guid changeId, Person caller,
        CancellationToken ct)
    {
        var change = await q.LoadAsync<SkillVersion>(changeId, ct);
        if (change is null) return (SkillGate.NotFound, SkillActTarget.None);
        var skill = await q.LoadAsync<Skill>(change.SkillId, ct);
        if (skill is null || skill.OrgId != caller.OrgId) return (SkillGate.NotFound, SkillActTarget.None);

        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(caller.OrgId), ct);
        var agents = IsLibrarySkill(skill) ? await AgentsOfAsync(q, caller.OrgId, ct) : null;
        if (!SkillReach.VisibleIfLive(skill, new PersonId(caller.Id), org, agents)) return (SkillGate.NotFound, SkillActTarget.None);

        var room = await RoomOfAsync(q, skill, ct);
        if (SkillAuthority.MayUndo(skill, change, room, caller)) return (SkillGate.Allowed, new SkillActTarget(skill, change, room, org, agents));
        return (skill.DeletedAt is null ? SkillGate.Forbidden : SkillGate.NotFound, SkillActTarget.None);
    }

    /// <summary>
    /// What an allowed Share needs: the skill's current version (what the person was shown), the library skill already holding the
    /// name and its current version (to tell a share that would change nothing), and, only when there is none, how many live library
    /// skills the org has. The holder's version is read even when <see cref="Share"/> then refuses it as hidden from the caller
    /// (deciding that here would repeat the decision's rule).
    /// </summary>
    public static async Task<SkillActReads> ShareReadsAsync(IQuerySession q, SkillActTarget t, CancellationToken ct)
    {
        var skill = t.Skill!;
        var current = await CurrentOfAsync(q, skill, ct);
        var reachText = SkillReach.Library.ToString();
        var holder = await LiveHolderAsync(q, skill.OrgId, "", reachText, skill.Name, skill.Id, ct);
        if (holder is not null) return new SkillActReads(current, null, holder, await CurrentOfAsync(q, holder, ct), 0);
        return new SkillActReads(current, null, null, null, await LiveCountInAsync(q, skill.OrgId, "", reachText, ct));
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
        var holder = name is not null && (removal || name != skill.Name)
            ? await LiveHolderAsync(q, skill.OrgId, skill.Agent, skill.Reach, name, skill.Id, ct)
            : null;
        var count = removal && skill.DeletedAt is not null && !IsLibrarySkill(skill)
            ? await LiveCountInAsync(q, skill.OrgId, skill.Agent, skill.Reach, ct)
            : 0;
        return new SkillActReads(current, previous, holder, null, count);
    }

    /// <summary>
    /// Undo: puts the skill back as it was just before <see cref="SkillActTarget.Change"/>, as a new version of kind
    /// <see cref="SkillChangeKind.Restored"/> by the person; later changes stay in the history and tags never shrink. The first
    /// version (a create, a fork, an import, the first share) removes the skill, as the agent's delete does. A removal is brought
    /// back as it was, unless a live skill took the name meanwhile or the room has its 200 skills again (a conflict each), and unless the
    /// skill is in the shared library: that is shared again only by Share. Nothing to undo (already undone, a removed skill's earlier change, a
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
            if (IsLibrarySkill(skill)) return (SkillActAnswer.NotFound, null);
            if (r.Holder is not null) return (SkillActAnswer.Conflict(SkillCopy.NameTakenNow), null);
            if (r.Count >= SkillLimits.MaxSkills) return (SkillActAnswer.Conflict(SkillCopy.TooManyToBringBack), null);
            return Restored(skill, change, change, by, now);
        }

        if (change.Number == 1)
        {
            if (r.Current is not { } kept || kept.SkillId != skill.Id) return (SkillActAnswer.NotFound, null);
            var removal = Built(skill, SkillChangeKind.Deleted, kept, by, now);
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
            var again = Built(skill, SkillChangeKind.Deleted, before, by, now);
            Stamp(skill, again, removed: true, now);
            change.UndoneAt = now;
            return (SkillActAnswer.Done, new SkillChange { Head = skill, Version = again, Undone = change, PruneThrough = Oldest(again) });
        }
        if (r.Current is { } current && current.SkillId == skill.Id && SameContent(before, current))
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
        var version = Built(head, SkillChangeKind.Restored, content, by, now);
        Stamp(head, version, removed: false, now);
        undone.UndoneAt = now;
        return (SkillActAnswer.Done, new SkillChange { Head = head, Version = version, Undone = undone, PruneThrough = Oldest(version) });
    }

    /// <summary>
    /// Share: writes what the person was shown (the shown name, description, body and files) as a new version of kind
    /// <see cref="SkillChangeKind.Shared"/> on the shared library skill of that name, making it when there is none (at most
    /// <see cref="SkillLimits.MaxSkills"/>), and marks the source with the version shared. It
    /// belongs to no thread or turn: the person did it. The shown version must still be the
    /// skill's, else it is a conflict and nothing is written. A library skill of the name that the caller may not see is not
    /// theirs to write over: a conflict, as the tool path's own refusal of a name held by a skill its audience may not use. A share
    /// that would change nothing (<see cref="SameContent"/>: a repeat, a double click) writes no
    /// version; it stores the library skill unchanged (its version check still runs) and marks the source when its mark is not this
    /// version yet. Non-admins may only share for the source skill's own agent; admins may set <paramref name="allAgents"/> or
    /// <paramref name="sharedAgents"/> in one step.
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) Share(SkillActTarget t, SkillActReads r, int shownVersion, Person by,
        DateTimeOffset now, int? expectedTargetVersion = null, bool? allAgents = null, IReadOnlyList<string>? sharedAgents = null)
    {
        var source = t.Skill!;
        if (shownVersion != source.Version) return (SkillActAnswer.Conflict(SkillCopy.ChangedSinceShown), null);
        if (r.Current is not { } shown || shown.SkillId != source.Id) return (SkillActAnswer.NotFound, null);

        if (by.Role != OrgRole.Admin)
        {
            if (allAgents == true) return (SkillActAnswer.Forbidden, null);
            if (sharedAgents is not null && NormalizeAgents(sharedAgents).Any(id => !string.Equals(id, source.Agent, StringComparison.Ordinal)))
                return (SkillActAnswer.Forbidden, null);
        }

        if (allAgents != true && sharedAgents is not null && t.Agents is { } orgAgents)
        {
            var valid = orgAgents.Where(a => a.OrgId == source.OrgId).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (NormalizeAgents(sharedAgents).Any(id => !valid.Contains(id)))
                return (SkillActAnswer.Invalid("One or more selected agents do not belong to this organization."), null);
        }

        if (r.Holder is { } held)
        {
            if (!SkillReach.Visible(held, new PersonId(by.Id), t.Org!, t.Agents)) return (SkillActAnswer.Conflict(SkillCopy.SharedNameHidden), null);

            if (by.Role != OrgRole.Admin
                && (held.AllAgents || held.SharedAgents.Any(a => !string.Equals(a, source.Agent, StringComparison.Ordinal))))
                return (SkillActAnswer.Forbidden, null);

            if (expectedTargetVersion != held.Version)
                return (SkillActAnswer.Conflict(SkillCopy.ChangedSinceShown), null);

            var assignmentChanged = false;
            if (by.Role == OrgRole.Admin && (allAgents is not null || sharedAgents is not null))
            {
                var nextAll = allAgents ?? held.AllAgents;
                var nextShared = nextAll ? [] : (sharedAgents is not null ? NormalizeAgents(sharedAgents) : held.SharedAgents);
                if (nextAll != held.AllAgents || !nextShared.SequenceEqual(held.SharedAgents, StringComparer.Ordinal))
                {
                    held.AllAgents = nextAll;
                    held.SharedAgents = nextShared;
                    held.SharingRevision++;
                    assignmentChanged = true;
                }
            }
            else if (!IsAssignedTo(held, source.Agent))
            {
                held.SharedAgents = [.. held.SharedAgents, source.Agent];
                held.SharingRevision++;
                assignmentChanged = true;
            }

            if (r.HolderCurrent is { } heldNow && heldNow.SkillId == held.Id && SameContent(shown, heldNow))
            {
                if (assignmentChanged) held.UpdatedAt = now;
                // The head is stored unchanged, so its version check still runs: a change landing first makes this the loser.
                if (source.SharedVersion == source.Version) return (SkillActAnswer.Done, new SkillChange { Head = held });
                source.SharedVersion = source.Version;
                return (SkillActAnswer.Done, new SkillChange { Head = held, Source = source });
            }
        }
        else if (expectedTargetVersion is not null)
        {
            return (SkillActAnswer.Conflict(SkillCopy.ChangedSinceShown), null);
        }

        var isNew = r.Holder is null;
        if (isNew && r.Count >= SkillLimits.MaxSkills) return (SkillActAnswer.Conflict(SkillCopy.TooManyShared), null);

        Skill head;
        if (r.Holder is not null)
        {
            head = r.Holder;
        }
        else
        {
            var nextAll = by.Role == OrgRole.Admin && (allAgents ?? false);
            var nextShared = nextAll
                ? []
                : (by.Role == OrgRole.Admin && sharedAgents is not null ? NormalizeAgents(sharedAgents) : [source.Agent]);
            head = new Skill
            {
                Id = Guid.NewGuid(),
                OrgId = source.OrgId,
                Agent = "",
                Reach = SkillReach.Library.ToString(),
                AllAgents = nextAll,
                SharedAgents = nextShared,
                CreatedAt = now,
            };
        }

        var version = Built(head, SkillChangeKind.Shared, shown, by, now);
        Stamp(head, version, removed: false, now);

        source.SharedVersion = source.Version;
        return (SkillActAnswer.Done, new SkillChange { Head = head, IsNew = isNew, Source = source, Version = version, PruneThrough = Oldest(version) });
    }

    /// <summary>
    /// Updates which agents may use a <c>library</c> skill, with optimistic concurrency on <see cref="Skill.SharingRevision"/>.
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) UpdateSharing(
        SkillActTarget t,
        int expectedSharingRevision,
        bool allAgents,
        IReadOnlyList<string> sharedAgents,
        DateTimeOffset now)
    {
        var skill = t.Skill!;
        if (skill.DeletedAt is not null || !IsLibrarySkill(skill)) return (SkillActAnswer.NotFound, null);
        if (expectedSharingRevision != skill.SharingRevision) return (SkillActAnswer.Conflict(SkillCopy.ChangedSinceOpened), null);

        var nextShared = allAgents ? [] : NormalizeAgents(sharedAgents);
        if (!allAgents && t.Agents is { } orgAgents)
        {
            var valid = orgAgents.Where(a => a.OrgId == skill.OrgId).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (nextShared.Any(id => !valid.Contains(id)))
                return (SkillActAnswer.Invalid("One or more selected agents do not belong to this organization."), null);
        }

        if (skill.AllAgents != allAgents || !skill.SharedAgents.SequenceEqual(nextShared, StringComparer.Ordinal))
        {
            skill.AllAgents = allAgents;
            skill.SharedAgents = nextShared;
            skill.SharingRevision++;
            skill.UpdatedAt = now;
        }

        return (SkillActAnswer.Done, new SkillChange { Head = skill });
    }

    /// <summary>What an allowed Edit needs: the skill's current version.</summary>
    public static async Task<SkillActReads> EditReadsAsync(IQuerySession q, SkillActTarget t, CancellationToken ct) =>
        SkillActReads.None with { Current = await CurrentOfAsync(q, t.Skill!, ct) };

    /// <summary>
    /// Edit: the skill with the person's words, as a new version of kind <see cref="SkillChangeKind.Patched"/> by them.
    /// The version they opened must still be the skill's. The name and the files' paths stay, and
    /// an edit that changes nothing writes no version (the head is stored unchanged, so its version check still runs). This is, with
    /// Share and Undo, the only code that writes the agent's own skills.
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) Edit(SkillActTarget t, SkillActReads r, SkillEdit edit, int shownVersion,
        Person by, DateTimeOffset now)
    {
        var skill = t.Skill!;
        if (shownVersion != skill.Version) return (SkillActAnswer.Conflict(SkillCopy.ChangedSinceOpened), null);
        if (r.Current is not { } current || current.SkillId != skill.Id) return (SkillActAnswer.NotFound, null);
        if (EditRefusal(current, edit) is { } why) return (SkillActAnswer.Invalid(why), null);

        var version = Built(skill, SkillChangeKind.Patched, current, by, now);
        version.Description = edit.Description?.Trim() ?? current.Description;
        version.Body = edit.Body ?? current.Body;
        version.Files = [.. current.Files.Select(f => edit.Files?.FirstOrDefault(e => e.Path == f.Path) ?? f)];
        if (SameContent(version, current)) return (SkillActAnswer.Done, new SkillChange { Head = skill });

        Stamp(skill, version, removed: false, now);
        skill.UseCount = 0;
        skill.FrictionUseCount = 0;
        skill.TelemetryResetAt = now;
        return (SkillActAnswer.Done, new SkillChange { Head = skill, Version = version, PruneThrough = Oldest(version) });
    }

    // Only what the edit says is asked of: a limit lowered since does not keep the rest from being changed.
    private static string? EditRefusal(SkillVersion current, SkillEdit e)
    {
        static bool TooLong(string text, int bytes) => text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > bytes;
        if (e.Description is { } description && DescriptionRefusal(description) is not null) return SkillCopy.EditDescription;
        if (e.Body is { } body && (string.IsNullOrWhiteSpace(body) || TooLong(body, SkillLimits.MaxBodyBytes))) return SkillCopy.EditBody;
        if (e.Files is not { } files) return null;
        if (files.Any(f => f?.Text is null || f.Text.Contains('\0') || current.Files.All(c => c.Path != f.Path))) return SkillCopy.EditFiles;
        return FilesBytes(current.Files.Select(c => files.FirstOrDefault(f => f.Path == c.Path) ?? c)) > SkillLimits.MaxFilesBytes ? SkillCopy.EditFiles : null;
    }

    /// <summary>
    /// Delete, by a person: erases the skill and every version of it, for good. (Whether the caller may is the gate's: it never refuses.)
    /// </summary>
    public static SkillChange Erase(SkillActTarget t) => new() { Erased = t.Skill!.Id };

    // ---- what a person reads: the list, a skill, a version, recent changes, a chat's notices ----
    //
    // Static, as the acts' gates are: an endpoint's loader calls them with its session. Each reads the skill (or the agent's heads)
    // and the org first and decides by SkillReach before it reads anything more; what a person may not see reads as nothing at all,
    // exactly as what does not exist. Content (a body, a note, a file) leaves only on a skill's own page and a version, and a note only
    // for someone in the skill's own room.

    /// <summary>How many days of changes Recent changes and the unread counts look back over. A request may show fewer.</summary>
    public const int DigestDays = 30;

    /// <summary>The most changes Recent changes lists: the newest.</summary>
    public const int DigestChanges = 200;

    /// <summary>The longest a cited message's line is shown, in characters (code points).</summary>
    public const int CitedLineChars = 120;

    /// <summary>
    /// The live skills of <paramref name="agent"/> that <paramref name="viewer"/> may see (<see cref="SkillReach.Visible"/>), by name (a
    /// room's before the agent's own of the same name). For an admin, also how many live skills of the agent sit in rooms of the org that
    /// they may not see: how many, never where or whose. A skill whose room is gone, or is being deleted, is listed and counted nowhere
    /// (the org's snapshot leaves such a room out). And the bundled skills, which everyone in the org may use.
    /// </summary>
    public static async Task<SkillListing> ListForViewerAsync(IQuerySession q, IBundledSkills bundled, AgentId agent, Person viewer, CancellationToken ct)
    {
        var org = await OrgOfAsync(q, viewer, ct);
        var me = new PersonId(viewer.Id);
        var orgId = viewer.OrgId;
        var agentId = agent.Value;
        var live = await q.Query<Skill>()
            .Where(s => s.OrgId == orgId && (s.Agent == agentId || s.Agent == "") && s.DeletedAt == null)
            .ToListAsync(ct);

        var relevant = live.Where(s => !IsLibrarySkill(s) || IsAssignedTo(s, agentId)).ToList();
        var agents = relevant.Any(IsLibrarySkill) ? await AgentsOfAsync(q, orgId, ct) : null;
        var seen = relevant.Where(s => SkillReach.Visible(s, me, org, agents)).ToList();
        var seenIds = seen.Select(s => s.Id).ToHashSet();
        var hidden = viewer.Role == OrgRole.Admin
            ? relevant.Where(s => !seenIds.Contains(s.Id) && !IsLibrarySkill(s) && RoomReach(s) is { } room && org.RoomMembers.ContainsKey(new RoomId(room))).ToList()
            : [];
        var rooms = await RoomsAsync(q, seen, ct);

        var libraryHolders = seen.Where(IsLibrarySkill).ToDictionary(s => s.Name, StringComparer.Ordinal);
        var shared = libraryHolders.Keys.ToHashSet(StringComparer.Ordinal);

        // Compute MatchesWiderCopy by comparing actual CurrentVersion snapshots against the library skill.
        var roomToWider = new Dictionary<Guid, Skill>();
        foreach (var s in seen.Where(s => !IsLibrarySkill(s)))
        {
            if (libraryHolders.TryGetValue(s.Name, out var libraryWider)) roomToWider[s.Id] = libraryWider;
        }
        var versionIds = roomToWider.Keys.Select(id => seen.First(s => s.Id == id).CurrentVersion)
            .Concat(roomToWider.Values.Select(w => w.CurrentVersion))
            .Distinct()
            .ToArray();
        var versions = versionIds.Length == 0
            ? new Dictionary<Guid, SkillVersion>()
            : (await q.LoadManyAsync<SkillVersion>(ct, versionIds)).ToDictionary(v => v.Id);

        bool MatchesWider(Skill s)
        {
            if (!roomToWider.TryGetValue(s.Id, out var wider)) return false;
            return versions.TryGetValue(s.CurrentVersion, out var roomCur) && roomCur.SkillId == s.Id
                && versions.TryGetValue(wider.CurrentVersion, out var widerCur) && widerCur.SkillId == wider.Id
                && SameContent(roomCur, widerCur);
        }

        return new SkillListing(
            [.. seen.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(ReachOrder).Select(s => Listed(s, RoomOf(rooms, s), shared, MatchesWider(s), VisibleSharedAgents(s, viewer, org, agents)))],
            hidden.Count,
            SkillReach.BundledUsable(new SkillUse(org.Id, agent, null, new HashSet<PersonId> { me }), org) ? bundled.All : []);
    }

    /// <summary>
    /// All live <c>library</c>-scoped shared skills in the viewer's org that <paramref name="viewer"/> may see (<see cref="SkillReach.Visible"/>),
    /// plus the bundled skills.
    /// </summary>
    public static async Task<SkillListing> ListLibraryForViewerAsync(IQuerySession q, IBundledSkills bundled, Person viewer, CancellationToken ct)
    {
        var org = await OrgOfAsync(q, viewer, ct);
        var me = new PersonId(viewer.Id);
        var orgId = viewer.OrgId;
        var libraryReach = SkillReach.Library.ToString();
        var liveLibrary = await q.Query<Skill>()
            .Where(s => s.OrgId == orgId && s.Agent == "" && s.Reach == libraryReach && s.DeletedAt == null)
            .ToListAsync(ct);
        var agents = liveLibrary.Count > 0 ? await AgentsOfAsync(q, orgId, ct) : null;
        var seen = liveLibrary.Where(s => SkillReach.Visible(s, me, org, agents))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new ListedSkill(s, null, null, false, VisibleSharedAgents(s, viewer, org, agents)))
            .ToList();

        return new SkillListing(seen, 0, org.People.ContainsKey(me) ? bundled.All : []);
    }

    /// <summary>
    /// One live skill <paramref name="viewer"/> may see, for its page: the skill, its current version, and its history, newest first, with no
    /// content. Null for a skill they may not see, a removed one, or none: nothing is read past the skill and the org then.
    /// </summary>
    public static async Task<ShownSkill?> ForViewerAsync(IQuerySession q, IConversationReader reader, Guid skillId, Person viewer, CancellationToken ct)
    {
        var skill = await q.LoadAsync<Skill>(skillId, ct);
        if (skill is null || skill.OrgId != viewer.OrgId) return null;
        var org = await OrgOfAsync(q, viewer, ct);
        var me = new PersonId(viewer.Id);
        var agents = IsLibrarySkill(skill) ? await AgentsOfAsync(q, viewer.OrgId, ct) : null;
        if (!SkillReach.Visible(skill, me, org, agents)) return null;

        var id = skill.Id;
        var history = await q.Query<SkillVersion>().Where(v => v.SkillId == id).OrderByDescending(v => v.Number).ToListAsync(ct);
        // A head whose current version is gone shows nothing (as skill_view answers).
        if (history.FirstOrDefault(v => v.Id == skill.CurrentVersion) is not { } current) return null;

        var room = await RoomOfAsync(q, skill, ct);
        var isRoomSkill = !IsLibrarySkill(skill);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        var matchesWider = false;
        if (isRoomSkill)
        {
            var libraryHolder = await LiveHolderAsync(q, skill.OrgId, "", SkillReach.Library.ToString(), skill.Name, skill.Id, ct);
            if (libraryHolder is not null && IsAssignedTo(libraryHolder, skill.Agent))
            {
                agents ??= await AgentsOfAsync(q, viewer.OrgId, ct);
                if (SkillReach.Visible(libraryHolder, me, org, agents))
                {
                    shared.Add(libraryHolder.Name);
                    if (await CurrentOfAsync(q, libraryHolder, ct) is { } widerCurrent)
                        matchesWider = SameContent(current, widerCurrent);
                }
            }
        }

        var rooms = room is null ? new Dictionary<Guid, Room>() : new Dictionary<Guid, Room> { [room.Id] = room };
        var changes = await SeenAsync(q, reader, history, new Dictionary<Guid, Skill> { [skill.Id] = skill }, rooms, me, org, ct);
        return new ShownSkill(Listed(skill, room, shared, matchesWider, VisibleSharedAgents(skill, viewer, org, agents)), current, changes);
    }

    /// <summary>
    /// Version <paramref name="number"/> of a live skill <paramref name="viewer"/> may see, in full, or null: for a skill they may not see no
    /// version is read at all.
    /// </summary>
    public static async Task<SkillVersion?> VersionForViewerAsync(IQuerySession q, Guid skillId, int number, Person viewer, CancellationToken ct)
    {
        var skill = await q.LoadAsync<Skill>(skillId, ct);
        if (skill is null || skill.OrgId != viewer.OrgId) return null;
        var org = await OrgOfAsync(q, viewer, ct);
        var me = new PersonId(viewer.Id);
        var agents = IsLibrarySkill(skill) ? await AgentsOfAsync(q, viewer.OrgId, ct) : null;
        if (!SkillReach.Visible(skill, me, org, agents)) return null;

        var id = skill.Id;
        return await q.Query<SkillVersion>().FirstOrDefaultAsync(v => v.SkillId == id && v.Number == number, ct);
    }

    /// <summary>
    /// Current content of a live skill <paramref name="viewer"/> may see, for export as an <c>agentskills.io</c> pack,
    /// or null when it is not visible or its current version is missing.
    /// </summary>
    public static async Task<SkillPack?> ExportForViewerAsync(IQuerySession q, Guid skillId, Person viewer, CancellationToken ct)
    {
        var skill = await q.LoadAsync<Skill>(skillId, ct);
        if (skill is null || skill.OrgId != viewer.OrgId) return null;
        var org = await OrgOfAsync(q, viewer, ct);
        var agents = IsLibrarySkill(skill) ? await AgentsOfAsync(q, viewer.OrgId, ct) : null;
        if (!SkillReach.Visible(skill, new PersonId(viewer.Id), org, agents)) return null;

        if (await CurrentOfAsync(q, skill, ct) is not { } current) return null;
        return new SkillPack(skill.Name, skill.Description, current.Body, current.Files, skill.Dropped);
    }

    /// <summary>
    /// The gate for importing a skill pack to <paramref name="agent"/>:
    /// for <c>scope == "room"</c> (or when <paramref name="roomId"/> is given), the room must belong to the org, not be gone,
    /// include <paramref name="agent"/>, and contain <paramref name="caller"/> (else 404).
    /// For <c>scope == "library"</c> (default), <paramref name="caller"/> must be an org admin (else 403).
    /// </summary>
    public static async Task<(SkillGate Gate, SkillActTarget Target)> ImportTargetAsync(
        IQuerySession q,
        AgentId agent,
        string? scope,
        Guid? roomId,
        Person caller,
        CancellationToken ct)
    {
        var isRoomScope = string.Equals(scope, "room", StringComparison.OrdinalIgnoreCase) || (scope is null && roomId is not null);
        if (isRoomScope)
        {
            if (roomId is not { } rid) return (SkillGate.NotFound, SkillActTarget.None);
            var room = await q.LoadAsync<Room>(rid, ct);
            if (room is null || room.Gone || room.OrgId != caller.OrgId || !room.Agents.Contains(agent.Value) || !room.People.Contains(caller.Id))
                return (SkillGate.NotFound, SkillActTarget.None);

            var org = await OrgOfAsync(q, caller, ct);
            return (SkillGate.Allowed, new SkillActTarget(null, null, room, org));
        }

        if (caller.Role != OrgRole.Admin)
            return (SkillGate.Forbidden, SkillActTarget.None);

        var callerOrg = await OrgOfAsync(q, caller, ct);
        var agents = await AgentsOfAsync(q, caller.OrgId, ct);
        return (SkillGate.Allowed, new SkillActTarget(null, null, null, callerOrg, agents));
    }

    /// <summary>
    /// Reads what an allowed Import needs: any existing live skill holding <paramref name="name"/> in <paramref name="reach"/>
    /// (and its current version), or the count of live skills in that reach.
    /// </summary>
    public static async Task<SkillActReads> ImportReadsAsync(
        IQuerySession q,
        Guid orgId,
        AgentId agent,
        SkillReach reach,
        string name,
        CancellationToken ct)
    {
        var ownerAgent = reach.Kind == SkillReachKind.Library ? "" : agent.Value;
        var reachText = reach.ToString();
        var holder = await LiveHolderAsync(q, orgId, ownerAgent, reachText, name, excludeId: null, ct);
        if (holder is not null)
            return new SkillActReads(null, null, holder, await CurrentOfAsync(q, holder, ct), 0);

        var count = await LiveCountInAsync(q, orgId, ownerAgent, reachText, ct);
        return new SkillActReads(null, null, null, null, count);
    }

    /// <summary>Returns the set of live <c>library</c> skill names in <paramref name="orgId"/>.</summary>
    public static async Task<HashSet<string>> ListLibraryNamesAsync(IQuerySession q, Guid orgId, CancellationToken ct)
    {
        var reachText = SkillReach.Library.ToString();
        var names = await q.Query<Skill>()
            .Where(s => s.OrgId == orgId && s.Agent == "" && s.Reach == reachText && s.DeletedAt == null)
            .Select(s => s.Name)
            .ToListAsync(ct);
        return new HashSet<string>(names, StringComparer.Ordinal);
    }

    /// <summary>
    /// Pure decision for importing <paramref name="pack"/> into <paramref name="target"/>:
    /// creates a new skill (<see cref="SkillChangeKind.Imported"/>, <see cref="SkillAuthor.Import"/>) or adds a new version
    /// to an existing live skill of the same name in that reach (preserving history and Undo).
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) Import(
        AgentId agent,
        SkillActTarget target,
        SkillActReads reads,
        SkillPack pack,
        Person by,
        DateTimeOffset now,
        bool explicitAssignment = false,
        bool allAgents = false,
        IReadOnlyList<string>? sharedAgents = null)
    {
        var reach = target.Room is { } room ? SkillReach.InRoom(new RoomId(room.Id)) : SkillReach.Library;
        var reachText = reach.ToString();
        var ownerAgent = reach.Kind == SkillReachKind.Library ? "" : agent.Value;

        if (reach.Kind == SkillReachKind.Library && explicitAssignment && !allAgents && sharedAgents is not null && target.Agents is { } orgAgents)
        {
            var valid = orgAgents.Where(a => a.OrgId == by.OrgId).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (NormalizeAgents(sharedAgents).Any(id => !valid.Contains(id)))
                return (SkillActAnswer.Invalid("One or more selected agents do not belong to this organization."), null);
        }

        if (reads.Holder is { } held)
        {
            if (!SkillReach.Visible(held, new PersonId(by.Id), target.Org!, target.Agents))
                return (SkillActAnswer.Conflict(reach.Kind == SkillReachKind.Library ? SkillCopy.SharedNameHidden : SkillCopy.NameUnusable(pack.Name)), null);

            var assignmentChanged = false;
            if (reach.Kind == SkillReachKind.Library)
            {
                if (explicitAssignment)
                {
                    var nextShared = allAgents ? [] : NormalizeAgents(sharedAgents);
                    if (held.AllAgents != allAgents || !held.SharedAgents.SequenceEqual(nextShared, StringComparer.Ordinal))
                    {
                        held.AllAgents = allAgents;
                        held.SharedAgents = nextShared;
                        held.SharingRevision++;
                        assignmentChanged = true;
                    }
                }
                else if (!string.IsNullOrEmpty(agent.Value) && !IsAssignedTo(held, agent.Value))
                {
                    held.SharedAgents = [.. held.SharedAgents, agent.Value];
                    held.SharingRevision++;
                    assignmentChanged = true;
                }
            }

            if (reads.HolderCurrent is { } heldNow && heldNow.SkillId == held.Id
                && heldNow.Name == pack.Name
                && heldNow.Description == pack.Description
                && heldNow.Body == pack.Body
                && heldNow.Files.SequenceEqual(pack.Files))
            {
                if (assignmentChanged) held.UpdatedAt = now;
                return (SkillActAnswer.Done, new SkillChange { Head = held });
            }

            var updated = new SkillVersion
            {
                Id = Guid.NewGuid(),
                SkillId = held.Id,
                OrgId = held.OrgId,
                Agent = held.Agent,
                Reach = held.Reach,
                Number = held.Version + 1,
                Kind = SkillChangeKind.Imported,
                By = SkillAuthor.Import,
                Person = by.Id,
                At = now,
                Name = pack.Name,
                Description = pack.Description,
                Body = pack.Body,
                Files = [.. pack.Files],
            };
            held.Imported = true;
            held.Dropped = [.. pack.Dropped];
            Stamp(held, updated, removed: false, now);
            return (SkillActAnswer.Done, new SkillChange { Head = held, Version = updated, PruneThrough = Oldest(updated) });
        }

        if (reads.Count >= SkillLimits.MaxSkills)
            return (SkillActAnswer.Conflict(reach.Kind == SkillReachKind.Library ? SkillCopy.TooManyShared : SkillCopy.TooManySkills), null);

        var initialAllAgents = reach.Kind == SkillReachKind.Library && explicitAssignment && allAgents;
        List<string> initialSharedAgents = reach.Kind == SkillReachKind.Library
            ? (explicitAssignment
                ? (allAgents ? [] : NormalizeAgents(sharedAgents))
                : (string.IsNullOrEmpty(agent.Value) ? [] : [agent.Value]))
            : [];

        var head = new Skill
        {
            Id = Guid.NewGuid(),
            OrgId = by.OrgId,
            Agent = ownerAgent,
            Reach = reachText,
            PrivateTo = target.Room?.Kind == RoomKind.Private ? target.Room.People.FirstOrDefault() : null,
            AllAgents = initialAllAgents,
            SharedAgents = initialSharedAgents,
            Imported = true,
            Dropped = [.. pack.Dropped],
            CreatedAt = now,
        };
        var version = new SkillVersion
        {
            Id = Guid.NewGuid(),
            SkillId = head.Id,
            OrgId = head.OrgId,
            Agent = head.Agent,
            Reach = head.Reach,
            Number = 1,
            Kind = SkillChangeKind.Imported,
            By = SkillAuthor.Import,
            Person = by.Id,
            At = now,
            Name = pack.Name,
            Description = pack.Description,
            Body = pack.Body,
            Files = [.. pack.Files],
        };
        Stamp(head, version, removed: false, now);
        return (SkillActAnswer.Done, new SkillChange { Head = head, IsNew = true, Version = version });
    }

    /// <summary>
    /// Pure decision for creating a brand-new skill from structured input: creates a live skill
    /// (<see cref="SkillChangeKind.Created"/>, <see cref="SkillAuthor.Person"/>) when no live skill holds the name,
    /// and returns <see cref="SkillActAnswer.Conflict"/> (HTTP 409) if a live skill already exists in that reach.
    /// </summary>
    public static (SkillActAnswer Answer, SkillChange? Write) Create(
        AgentId agent,
        SkillActTarget target,
        SkillActReads reads,
        SkillPack pack,
        Person by,
        DateTimeOffset now,
        bool explicitAssignment = false,
        bool allAgents = false,
        IReadOnlyList<string>? sharedAgents = null)
    {
        var reach = target.Room is { } room ? SkillReach.InRoom(new RoomId(room.Id)) : SkillReach.Library;
        var reachText = reach.ToString();
        var ownerAgent = reach.Kind == SkillReachKind.Library ? "" : agent.Value;

        if (reach.Kind == SkillReachKind.Library && explicitAssignment && !allAgents && sharedAgents is not null && target.Agents is { } orgAgents)
        {
            var valid = orgAgents.Where(a => a.OrgId == by.OrgId).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            if (NormalizeAgents(sharedAgents).Any(id => !valid.Contains(id)))
                return (SkillActAnswer.Invalid("One or more selected agents do not belong to this organization."), null);
        }

        if (reads.Holder is { } held)
        {
            if (!SkillReach.Visible(held, new PersonId(by.Id), target.Org!, target.Agents))
                return (SkillActAnswer.Conflict(reach.Kind == SkillReachKind.Library ? SkillCopy.SharedNameHidden : SkillCopy.NameUnusable(pack.Name)), null);

            return (SkillActAnswer.Conflict(reach.Kind == SkillReachKind.Library
                ? $"A shared skill named '{pack.Name}' already exists."
                : $"A skill named '{pack.Name}' already exists in this conversation."), null);
        }

        if (reads.Count >= SkillLimits.MaxSkills)
            return (SkillActAnswer.Conflict(reach.Kind == SkillReachKind.Library ? SkillCopy.TooManyShared : SkillCopy.TooManySkills), null);

        var initialAllAgents = reach.Kind == SkillReachKind.Library && explicitAssignment && allAgents;
        List<string> initialSharedAgents = reach.Kind == SkillReachKind.Library
            ? (explicitAssignment
                ? (allAgents ? [] : NormalizeAgents(sharedAgents))
                : (string.IsNullOrEmpty(agent.Value) ? [] : [agent.Value]))
            : [];

        var head = new Skill
        {
            Id = Guid.NewGuid(),
            OrgId = by.OrgId,
            Agent = ownerAgent,
            Reach = reachText,
            PrivateTo = target.Room?.Kind == RoomKind.Private ? target.Room.People.FirstOrDefault() : null,
            AllAgents = initialAllAgents,
            SharedAgents = initialSharedAgents,
            Imported = false,
            Dropped = [],
            CreatedAt = now,
        };
        var version = new SkillVersion
        {
            Id = Guid.NewGuid(),
            SkillId = head.Id,
            OrgId = head.OrgId,
            Agent = head.Agent,
            Reach = head.Reach,
            Number = 1,
            Kind = SkillChangeKind.Created,
            By = SkillAuthor.Person,
            Person = by.Id,
            At = now,
            Name = pack.Name,
            Description = pack.Description,
            Body = pack.Body,
            Files = [.. pack.Files],
        };
        Stamp(head, version, removed: false, now);
        return (SkillActAnswer.Done, new SkillChange { Head = head, IsNew = true, Version = version });
    }

    /// <summary>
    /// What <paramref name="viewer"/> may read of <paramref name="agent"/>'s recent skill changes as of <paramref name="now"/>: every change
    /// of the last <see cref="DigestDays"/> days to a skill they would see (<see cref="SkillReach.VisibleIfLive"/>, so a removal stays listed,
    /// with its Undo, to whoever may undo it), newest first, at most <see cref="DigestChanges"/>; and the reviewed live skills of a room
    /// that they may share and a Share would change (<see cref="SkillDigest.Ready"/>).
    /// </summary>
    public static async Task<SkillDigest> DigestForViewerAsync(IQuerySession q, IConversationReader reader, AgentId agent, Person viewer,
        DateTimeOffset now, CancellationToken ct) =>
        await DigestForViewerAsync(q, reader, agent, viewer, await OrgOfAsync(q, viewer, ct), now, ct);

    /// <summary>
    /// <see cref="DigestForViewerAsync(IQuerySession, IConversationReader, AgentId, Person, DateTimeOffset, CancellationToken)"/> against
    /// the viewer's org as already read, for a caller that asks for several agents at once. (Another org's snapshot fails closed: every skill
    /// read is of the viewer's org, and <see cref="SkillReach"/> holds none of them usable against another's.)
    /// </summary>
    public static async Task<SkillDigest> DigestForViewerAsync(IQuerySession q, IConversationReader reader, AgentId agent, Person viewer,
        OrgSnapshot org, DateTimeOffset now, CancellationToken ct)
    {
        var me = new PersonId(viewer.Id);
        var seen = (await HeadsAsync(q, viewer.OrgId, agent, ct)).Where(s => SkillReach.VisibleIfLive(s, me, org)).ToDictionary(s => s.Id);
        if (seen.Count == 0) return new SkillDigest([], []);

        var ids = seen.Keys.ToArray();
        var orgId = viewer.OrgId;
        var agentId = agent.Value;
        var since = now - TimeSpan.FromDays(DigestDays);
        var versions = await q.Query<SkillVersion>()
            .Where(v => v.OrgId == orgId && v.Agent == agentId && v.SkillId.IsOneOf(ids) && v.At >= since)
            .OrderByDescending(v => v.At).ThenByDescending(v => v.Number)
            .Take(DigestChanges)
            .ToListAsync(ct);
        var rooms = await RoomsAsync(q, seen.Values, ct);
        var changes = await SeenAsync(q, reader, versions, seen, rooms, me, org, ct);

        // What the reviewer has looked at: live skills of a room the viewer may see now. (`seen` already holds only what they would see
        // live, so Visible adds nothing today; it is kept so that Ready, which shows a name to share, never rests on that filter staying as
        // it is.)
        var reviewed = seen.Values
            .Where(s => s.DeletedAt is null && s.ReviewedAt is not null && RoomReach(s) is not null && SkillReach.Visible(s, me, org))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        var mayShare = reviewed.Where(s => SkillAuthority.MayShare(s, RoomOf(rooms, s), viewer)).ToList();
        return new SkillDigest(changes, await ReadyAsync(q, mayShare, me, org, ct));
    }

    /// <summary>
    /// The changes the agent made in turns of <paramref name="threadId"/> (a chat's in-turn notices, oldest first), of skills
    /// <paramref name="viewer"/> would see (<see cref="SkillReach.VisibleIfLive"/>: a save that was undone, and the skill removed, keeps its
    /// notice). Whether the viewer may read the chat at all is the endpoint's gate, asked before this.
    /// </summary>
    public static async Task<IReadOnlyList<SeenChange>> ThreadChangesForViewerAsync(IQuerySession q, Guid threadId, Person viewer, CancellationToken ct)
    {
        var orgId = viewer.OrgId;
        var versions = await q.Query<SkillVersion>()
            // Only a turn's write carries a turn id (the reviewer's, Share's and Undo's never do), so this is "the agent, in a turn".
            .Where(v => v.ThreadId == threadId && v.OrgId == orgId && v.TurnId != null)
            .OrderBy(v => v.At).ThenBy(v => v.Number)
            .ToListAsync(ct);
        if (versions.Count == 0) return [];

        var org = await OrgOfAsync(q, viewer, ct);
        var me = new PersonId(viewer.Id);
        var skills = (await q.LoadManyAsync<Skill>(ct, versions.Select(v => v.SkillId).Distinct()))
            .Where(s => s.OrgId == orgId && SkillReach.VisibleIfLive(s, me, org))
            .ToDictionary(s => s.Id);
        var rooms = await RoomsAsync(q, skills.Values, ct);
        return [.. versions.Where(v => skills.ContainsKey(v.SkillId))
            .Select(v => new SeenChange(skills[v.SkillId], Metadata(v), RoomOf(rooms, skills[v.SkillId]), CitedLine: null, ReplacedCorrection: false))];
    }

    // The kinds stored on each skill, less a person's name the rule no longer finds (a flag from before it asked for a capital). A skill
    // Of the reviewed skills a person may share, the ones a Share would change something with: not shared as it is (Ruling 33: decided
    // by the shared library skill of the name, never by the source's SharedVersion, which an undone share leaves).
    private static async Task<IReadOnlyList<Skill>> ReadyAsync(IQuerySession q, IReadOnlyList<Skill> mayShare, PersonId me, OrgSnapshot org,
        CancellationToken ct)
    {
        if (mayShare.Count == 0) return [];
        var current = (await q.LoadManyAsync<SkillVersion>(ct, mayShare.Select(s => s.CurrentVersion))).ToDictionary(v => v.Id);
        var orgId = mayShare[0].OrgId;
        var keys = mayShare.Select(s => $"{SkillReach.Library}|{s.Name}").Distinct().ToArray();
        var holders = await q.Query<Skill>().Where(s => s.OrgId == orgId && s.Agent == "" && s.LiveKey.IsOneOf(keys)).ToListAsync(ct);
        var agents = holders.Count > 0 ? await AgentsOfAsync(q, orgId, ct) : null;
        var libraryHolders = holders.Where(IsLibrarySkill).ToDictionary(s => s.Name, StringComparer.Ordinal);
        var held = libraryHolders.Count == 0
            ? new Dictionary<Guid, SkillVersion>()
            : (await q.LoadManyAsync<SkillVersion>(ct, libraryHolders.Values.Select(h => h.CurrentVersion))).ToDictionary(v => v.Id);

        return [.. mayShare.Where(s => current.TryGetValue(s.CurrentVersion, out var shown) && shown.SkillId == s.Id
            && !SharedAsItIs(s, shown, libraryHolders.GetValueOrDefault(s.Name), held, me, org, agents))];
    }

    // Shared as it is: the library skill of the name is live, assigned to this agent, the person may see it, and it holds this skill's content:
    // exactly what Share would leave as it is (its "changes nothing" test).
    private static bool SharedAsItIs(Skill source, SkillVersion shown, Skill? holder, IReadOnlyDictionary<Guid, SkillVersion> held, PersonId me,
        OrgSnapshot org, IReadOnlyList<AgentDefinition>? agents) =>
        holder is not null
        && IsAssignedTo(holder, source.Agent)
        && SkillReach.Visible(holder, me, org, agents)
        && held.TryGetValue(holder.CurrentVersion, out var now)
        && now.SkillId == holder.Id
        && SameContent(shown, now);

    // The changes as a person reads them: no content; the cited line only for a reviewer's change backed by a person's message, of a skill
    // whose own room the viewer is in (as its note is judged), when they may read that message and it is of the change's own chat; and
    // Ruling 27's mark.
    private static async Task<List<SeenChange>> SeenAsync(IQuerySession q, IConversationReader reader, IReadOnlyList<SkillVersion> versions,
        IReadOnlyDictionary<Guid, Skill> skills, IReadOnlyDictionary<Guid, Room> rooms, PersonId me, OrgSnapshot org, CancellationToken ct)
    {
        var citing = versions
            .Where(v => v.By == SkillAuthor.Reviewer && v.Evidence == SkillEvidence.PersonCorrection && v.ThreadId is not null
                && v.EvidenceMessages.Count > 0 && InItsOwnRoom(skills[v.SkillId], me, org))
            .Select(v => v.Id)
            .ToHashSet();
        var messages = citing.Count == 0
            ? new Dictionary<Guid, MessageRecord>()
            : (await reader.ReadByIdsAsync([.. versions.Where(v => citing.Contains(v.Id)).Select(v => v.EvidenceMessages[0])],
                new HashSet<PersonId> { me }, org, ct)).ToDictionary(m => m.Id);
        var corrections = await CorrectionsAsync(q, versions, ct);

        return [.. versions.Select(v =>
        {
            var skill = skills[v.SkillId];
            var line = citing.Contains(v.Id) && messages.TryGetValue(v.EvidenceMessages[0], out var cited) && cited.ThreadId == v.ThreadId
                ? FirstLine(cited.Text)
                : null;
            var replaced = v.By == SkillAuthor.Reviewer && v.Evidence != SkillEvidence.PersonCorrection && corrections.Contains((v.SkillId, v.Number - 1));
            return new SeenChange(skill, Metadata(v), RoomOf(rooms, skill), line, replaced);
        })];
    }

    // The (skill, number) of every version that is a person's correction (one the reviewer cited, or a person's own edit) among these and the versions just before the reviewer's
    // others (Ruling 27 asks of the version before), read only for those not already here.
    private static async Task<HashSet<(Guid, int)>> CorrectionsAsync(IQuerySession q, IReadOnlyList<SkillVersion> versions, CancellationToken ct)
    {
        var corrections = versions.Where(v => v.Evidence == SkillEvidence.PersonCorrection || (v.By == SkillAuthor.Person && v.Kind == SkillChangeKind.Patched)).Select(v => (v.SkillId, v.Number)).ToHashSet();
        var here = versions.Select(v => (v.SkillId, v.Number)).ToHashSet();
        var missing = versions
            .Where(v => v.By == SkillAuthor.Reviewer && v.Evidence != SkillEvidence.PersonCorrection && v.Number > 1 && !here.Contains((v.SkillId, v.Number - 1)))
            .Select(v => v.SkillId)
            .Distinct()
            .ToArray();
        if (missing.Length > 0)
        {
            var found = await q.Query<SkillVersion>()
                .Where(v => v.SkillId.IsOneOf(missing)
                    && (v.Evidence == SkillEvidence.PersonCorrection || (v.By == SkillAuthor.Person && v.Kind == SkillChangeKind.Patched)))
                .ToListAsync(ct);
            corrections.UnionWith(found.Select(v => (v.SkillId, v.Number)));
        }
        return corrections;
    }

    /// <summary>
    /// The first line of a cited message (up to the first CR, LF, NEL, line or paragraph separator), cut to <see cref="CitedLineChars"/>
    /// characters, never inside one (a character is a code point).
    /// </summary>
    internal static string FirstLine(string text)
    {
        var end = text.AsSpan().IndexOfAny(['\r', '\n', '\u0085', '\u2028', '\u2029']);
        var line = end < 0 ? text : text[..end];
        var cut = new StringBuilder();
        var count = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (count++ == CitedLineChars) break;
            cut.Append(rune.ToString());
        }
        return cut.ToString();
    }

    // A change with its content left out (description, body, note, files, findings and the cited ids): what a history row or a
    // notice shows.
    private static SkillVersion Metadata(SkillVersion v) => new()
    {
        Id = v.Id, SkillId = v.SkillId, OrgId = v.OrgId, Agent = v.Agent, Reach = v.Reach, Number = v.Number, Kind = v.Kind, By = v.By,
        Person = v.Person, ThreadId = v.ThreadId, TurnId = v.TurnId, CallId = v.CallId, At = v.At, Name = v.Name, UndoneAt = v.UndoneAt,
        Evidence = v.Evidence,
    };

    // A skill a person may see, with the version last shared while the library skill of its name is one they may see live.
    private static ListedSkill Listed(Skill skill, Room? room, IReadOnlySet<string> sharedNames, bool matchesWiderCopy = false,
        IReadOnlyList<string>? visibleSharedAgents = null) =>
        new(skill, room, !IsLibrarySkill(skill) && sharedNames.Contains(skill.Name) ? skill.SharedVersion : null, matchesWiderCopy, visibleSharedAgents);

    private static IReadOnlyList<string> VisibleSharedAgents(Skill skill, Person viewer, OrgSnapshot org, IReadOnlyList<AgentDefinition>? agents)
    {
        if (!IsLibrarySkill(skill) || skill.AllAgents) return [];
        if (viewer.Role == OrgRole.Admin) return skill.SharedAgents;
        if (agents is null || agents.Count == 0) return [];
        var me = new PersonId(viewer.Id);
        var accessible = agents
            .Where(a => a.OrgId == org.Id.Value && a.ArchivedAt is null && GroupAccess.CanAccessAgent(a, me, org))
            .Select(a => a.Id)
            .ToHashSet(StringComparer.Ordinal);
        return [.. skill.SharedAgents.Where(accessible.Contains)];
    }

    // Whether the person is in the skill's own room: the one rule for a cited message's line. Never for the agent's own.
    private static bool InItsOwnRoom(Skill skill, PersonId viewer, OrgSnapshot org) =>
        RoomReach(skill) is { } room && org.RoomMembers.TryGetValue(new RoomId(room), out var members) && members.Contains(viewer);

    private static Task<OrgSnapshot> OrgOfAsync(IQuerySession q, Person viewer, CancellationToken ct) =>
        new MartenOrgSnapshotSource(q).GetAsync(new OrgId(viewer.OrgId), ct);

    // Every head of the agent's skills in the org, removed ones included: the query narrows, SkillReach decides.
    private static async Task<IReadOnlyList<Skill>> HeadsAsync(IQuerySession q, Guid orgId, AgentId agent, CancellationToken ct)
    {
        var agentId = agent.Value;
        return await q.Query<Skill>().Where(s => s.OrgId == orgId && s.Agent == agentId).ToListAsync(ct);
    }

    private static Guid? RoomReach(Skill skill) =>
        SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Room ? reach.Room : null;

    private static async Task<IReadOnlyDictionary<Guid, Room>> RoomsAsync(IQuerySession q, IEnumerable<Skill> skills, CancellationToken ct)
    {
        var ids = skills.Select(RoomReach).OfType<Guid>().Distinct().ToArray();
        return ids.Length == 0 ? new Dictionary<Guid, Room>() : (await q.LoadManyAsync<Room>(ct, ids)).ToDictionary(r => r.Id);
    }

    private static Room? RoomOf(IReadOnlyDictionary<Guid, Room> rooms, Skill skill) =>
        RoomReach(skill) is { } id && rooms.TryGetValue(id, out var room) ? room : null;

    // A version of `head`'s skill, the next number, by a person, holding `content`.
    private static SkillVersion Built(Skill head, SkillChangeKind kind, SkillVersion content,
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
        Files = [.. content.Files],
    };

    /// <summary>
    /// Whether two versions hold the same skill as a person reads it: the same name, description and body, and the same files (each
    /// path and text, in order).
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
        head.Version = v.Number;
        head.CurrentVersion = v.Id;
        head.ReviewedAt = null; // a review looked at the version before
        head.UpdatedAt = now;
    }

    // The versions beyond the newest fifty go (never the one just written).
    private static int? Oldest(SkillVersion added) => added.Number > SkillLimits.MaxVersions ? added.Number - SkillLimits.MaxVersions : null;

    private static bool IsLibrarySkill(Skill skill) => SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Library;

    private static bool IsAssignedTo(Skill librarySkill, string agentId) =>
        librarySkill.AllAgents || librarySkill.SharedAgents.Contains(agentId, StringComparer.Ordinal);

    private static int ReachOrder(Skill skill) =>
        SkillReach.TryParse(skill.Reach, out var reach) ? reach.Kind switch
        {
            SkillReachKind.Room => 0,
            SkillReachKind.Library => 1,
            _ => 2,
        } : 2;

    private static List<string> NormalizeAgents(IReadOnlyList<string>? agentIds) =>
        agentIds is null ? [] : [.. agentIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)];

    /// <summary>Live (unarchived) agents of an organization, loaded only after authority gates pass.</summary>
    public static Task<IReadOnlyList<AgentDefinition>> LiveAgentsAsync(IQuerySession q, Guid orgId, CancellationToken ct) =>
        AgentsOfAsync(q, orgId, ct);

    private static async Task<IReadOnlyList<AgentDefinition>> AgentsOfAsync(IQuerySession q, Guid orgId, CancellationToken ct) =>
        await q.Query<AgentDefinition>().Where(a => a.OrgId == orgId && a.ArchivedAt == null).ToListAsync(ct);

    private static async Task<Room?> RoomOfAsync(IQuerySession q, Skill skill, CancellationToken ct) =>
        SkillReach.TryParse(skill.Reach, out var reach) && reach.Kind == SkillReachKind.Room ? await q.LoadAsync<Room>(reach.Room, ct) : null;

    // The skill's current version, or null when it is gone or another skill's (the skill then reads as nothing).
    private static async Task<SkillVersion?> CurrentOfAsync(IQuerySession q, Skill skill, CancellationToken ct)
    {
        var version = await q.LoadAsync<SkillVersion>(skill.CurrentVersion, ct);
        return version is not null && version.SkillId == skill.Id ? version : null;
    }

    // How many live skills of `reach` `ownerAgent` has (the 200 limit).
    private static Task<int> LiveCountInAsync(IQuerySession q, Guid orgId, string ownerAgent, string reach, CancellationToken ct) =>
        q.Query<Skill>().CountAsync(s => s.OrgId == orgId && s.Agent == ownerAgent && s.Reach == reach && s.DeletedAt == null, ct);

    // The live skill of `ownerAgent` holding `name` in `reach` (the unique index's own key), optionally excluding `excludeId`.
    private static Task<Skill?> LiveHolderAsync(IQuerySession q, Guid orgId, string ownerAgent, string reach, string name,
        Guid? excludeId, CancellationToken ct)
    {
        var key = $"{reach}|{name}";
        return excludeId is { } self
            ? q.Query<Skill>().FirstOrDefaultAsync(s => s.OrgId == orgId && s.Agent == ownerAgent && s.LiveKey == key && s.Id != self, ct)
            : q.Query<Skill>().FirstOrDefaultAsync(s => s.OrgId == orgId && s.Agent == ownerAgent && s.LiveKey == key, ct);
    }

    // A skill's content while a change is made to it.
    private sealed class Draft(string name, string description, string body, List<SkillFile> files)
    {
        public string Name { get; set; } = name;
        public string Description { get; set; } = description;
        public string Body { get; set; } = body;
        public List<SkillFile> Files { get; } = files;
    }

    /// <summary>
    /// The rules every write follows, in order: the room (1), what the turn read privately (2), the arguments (3), what it read from
    /// outside without a person's approval (2b, after the arguments so that a call refused for them hears why: Ruling 32), the name here (4),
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
                draft = new Draft(name, "", "", []);
            }
            else
            {
                if (hit?.Stored is null || await ContentAsync(hit.Stored, ct) is not { } content) return NotFound(name);
                // What a review read is what it may change: anyone's save since then stands (asked again at every attempt).
                if (w.Expected is { } expected && hit.Stored.CurrentVersion != expected) return Refused(SkillCopy.ChangedWhileSaving);
                if (hit.Stored is { } stored && stored.Reach == reach.ToString())
                {
                    head = stored;
                    draft = content;
                    if (kind == SkillChangeKind.Deleted
                        && w.By == SkillAuthor.Reviewer
                        && w.Evidence != SkillEvidence.PersonCorrection
                        && (head.Imported || await IsHumanBackedAsync(session, head.Id, ct)))
                    {
                        return Refused(SkillCopy.ProtectedFromAutoPrune(name));
                    }
                }
                else if (kind == SkillChangeKind.Deleted)
                {
                    return Refused(SkillCopy.SharedElsewhere(name));
                }
                else
                {
                    // The agent's own skill is never changed from here: this room gets its own version, with what the source was built from.
                    head = NewHead(w, reach, now);
                    head.ForkedFrom = hit.Stored!.Id;
                    draft = new Draft(content.Name, content.Description, content.Body, [.. content.Files]);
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

            await PurgeRemovedAsync(session, w.Use.Agent, reach, now, ct);
            return Stage(w, head, isNew, made, draft, now);
        }, ct);

    private static SkillOutcome? Gate(SkillWrite w, OrgSnapshot org, string name)
    {
        var use = w.Use;
        if (use.Room is not { } room || use.Audience.Count == 0
            || !org.RoomMembers.TryGetValue(room, out var members) || !use.Audience.All(members.Contains))
            return NotFound(name);
        return null;
    }


    private static Skill NewHead(SkillWrite w, SkillReach reach, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = w.Use.Org.Value,
        Agent = w.Use.Agent.Value,
        Reach = reach.ToString(),
        PrivateTo = w.Use.PrivatePerson?.Value,
        CreatedAt = now,
    };

    // What a stored skill holds now, or null when its current version is gone (it reads as no skill).
    private async Task<Draft?> ContentAsync(Skill head, CancellationToken ct)
    {
        var version = await session.LoadAsync<SkillVersion>(head.CurrentVersion, ct);
        if (version is null || version.SkillId != head.Id) return null;
        return new Draft(head.Name, head.Description, version.Body, [.. version.Files]);
    }

    // Whether any live skill of this agent holds the name in this reach, whoever may use it (the unique index's own key).
    private async Task<bool> LiveKeyTakenAsync(SkillUse use, SkillReach reach, string name, CancellationToken ct)
    {
        var orgId = use.Org.Value;
        var agent = use.Agent.Value;
        var key = $"{reach}|{name}";
        return await session.Query<Skill>().AnyAsync(s => s.OrgId == orgId && s.Agent == agent && s.LiveKey == key, ct);
    }

    // Whether any active (non-undone) version of this skill was authored by a person, imported, or backed by a person's correction.
    private Task<bool> IsHumanBackedAsync(IQuerySession query, Guid skillId, CancellationToken ct) =>
        query.Query<SkillVersion>().AnyAsync(
            v => v.SkillId == skillId && v.UndoneAt == null
                && (v.By == SkillAuthor.Person || v.By == SkillAuthor.Import || v.Evidence == SkillEvidence.PersonCorrection),
            ct);

    // Rule 7: this agent's live skills of this one reach.
    private async Task<int> LiveCountAsync(SkillUse use, SkillReach reach, CancellationToken ct)
    {
        var orgId = use.Org.Value;
        var agent = use.Agent.Value;
        var reachText = reach.ToString();
        return await session.Query<Skill>().CountAsync(s => s.OrgId == orgId && s.Agent == agent && s.Reach == reachText && s.DeletedAt == null, ct);
    }

    // Rule 8 (and 9 for a delete): the marks, the new version, and the oldest versions beyond the newest fifty.
    private SkillOutcome Stage(SkillWrite w, Skill head, bool isNew, SkillChangeKind kind, Draft d, DateTimeOffset now)
    {
        var change = Guid.NewGuid();

        head.Name = d.Name;
        head.Description = d.Description;
        if (kind == SkillChangeKind.Deleted) head.DeletedAt = now;
        head.LiveKey = head.DeletedAt is null ? $"{head.Reach}|{head.Name}" : $"{head.Reach}|{head.Name}|{head.Id:N}";
        head.BodyBytes = Encoding.UTF8.GetByteCount(d.Body);
        head.FilesBytes = FilesBytes(d.Files);
        head.Version++;
        head.CurrentVersion = change;
        head.ReviewedAt = null; // a review looked at the version before; one that wrote this marks it as it ends
        head.UpdatedAt = now;
        if (!isNew && kind is SkillChangeKind.Patched or SkillChangeKind.FileWritten or SkillChangeKind.FileRemoved)
        {
            head.UseCount = 0;
            head.FrictionUseCount = 0;
            head.TelemetryResetAt = now;
        }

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
            Files = d.Files,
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

    internal static string? NameRefusal(string name) => LegalName(name) ? null : SkillCopy.NameRule;

    // One line (no control character, nor a line or paragraph separator), 1 to 200 characters once trimmed.
    internal static string? DescriptionRefusal(string description)
    {
        var d = description.Trim();
        var oneLine = d.Length is >= 1 and <= SkillLimits.MaxDescriptionChars && !d.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
        return oneLine ? null : SkillCopy.DescriptionRule;
    }

    // Rule 6, the parts that need no skill: what a patch was given.
    internal static string? PatchRefusal(string? find, string? replace, string? body, string? description, string? newName)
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
    internal static string? PathRefusal(string path)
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
        if (d.Body.Contains('\0') || d.Files.Any(f => f.Text.Contains('\0'))) return SkillCopy.FileIsText;
        if (Encoding.UTF8.GetByteCount(d.Body) > SkillLimits.MaxBodyBytes) return SkillCopy.BodyTooLong;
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

    // The live heads of this agent (and org-shared skills) that SkillReach.Usable allows. The query narrows; Usable decides.
    private static async Task<IReadOnlyList<Skill>> UsableAsync(IQuerySession query, SkillUse use, OrgSnapshot org, string? name,
        CancellationToken ct)
    {
        var orgId = use.Org.Value;
        var agent = use.Agent.Value;
        var heads = query.Query<Skill>().Where(s => s.OrgId == orgId && (s.Agent == agent || s.Agent == "") && s.DeletedAt == null);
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

    // 0: the conversation's own room. 1: shared library. (Bundled is 2, handled after Winners.)
    private static int Rank(Skill skill, SkillUse use) =>
        SkillReach.TryParse(skill.Reach, out var reach) ? reach.Kind switch
        {
            SkillReachKind.Room => 0,
            SkillReachKind.Library => 1,
            _ => 2,
        } : 2;

    /// <summary>
    /// One-time idempotent startup migration converting legacy <c>agent</c> and <c>org</c> reach documents into unified
    /// <c>library</c> skills. Handles deleted records, identical-content cross-agent merges, and different-content name collisions.
    /// </summary>
    public static async Task<int> MigrateLegacyReachesAsync(
        IDocumentSession session,
        DateTimeOffset now,
        CancellationToken ct,
        ILogger? log = null)
    {
        var legacy = await session.Query<Skill>()
            .Where(s => s.Reach == "agent" || s.Reach == "org")
            .ToListAsync(ct);
        if (legacy.Count == 0) return 0;

        var libraryReach = SkillReach.Library.ToString();
        var migrated = 0;

        foreach (var group in legacy.GroupBy(s => s.OrgId))
        {
            var orgId = group.Key;
            var existingLive = (await session.Query<Skill>()
                .Where(s => s.OrgId == orgId && s.Agent == "" && s.Reach == libraryReach && s.DeletedAt == null)
                .ToListAsync(ct))
                .ToDictionary(s => s.Name, StringComparer.Ordinal);

            var legacyIds = group.Select(s => s.Id).ToArray();
            var legacyVersions = (await session.Query<SkillVersion>()
                .Where(v => v.SkillId.IsOneOf(legacyIds))
                .ToListAsync(ct))
                .GroupBy(v => v.SkillId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var liveVersionIds = existingLive.Values.Select(s => s.CurrentVersion).Distinct().ToArray();
            var liveVersions = liveVersionIds.Length == 0
                ? new Dictionary<Guid, SkillVersion>()
                : (await session.LoadManyAsync<SkillVersion>(ct, liveVersionIds)).ToDictionary(v => v.Id);

            // 1. Deleted legacy skills: never collide on LiveKey because Id:N is included.
            foreach (var skill in group.Where(s => s.DeletedAt is not null))
            {
                var oldReach = skill.Reach;
                var oldAgent = skill.Agent;
                skill.Reach = libraryReach;
                skill.Agent = "";
                skill.LiveKey = $"{libraryReach}|{skill.Name}|{skill.Id:N}";
                if (oldReach == "agent")
                {
                    skill.AllAgents = false;
                    skill.SharedAgents = string.IsNullOrWhiteSpace(oldAgent) ? [] : [oldAgent];
                }
                session.Store(skill);
                UpdateLegacyVersions(session, legacyVersions.GetValueOrDefault(skill.Id), libraryReach);
                migrated++;
            }

            // 2. Live legacy "org" skills first, then live legacy "agent" skills.
            var liveLegacy = group.Where(s => s.DeletedAt is null)
                .OrderBy(s => s.Reach == "org" ? 0 : 1)
                .ThenByDescending(s => s.UpdatedAt)
                .ThenBy(s => s.Id)
                .ToList();
            var reservedNames = existingLive.Keys.Concat(liveLegacy.Select(s => s.Name)).ToHashSet(StringComparer.Ordinal);

            foreach (var skill in liveLegacy)
            {
                var oldReach = skill.Reach;
                var oldAgent = skill.Agent;
                var versions = legacyVersions.GetValueOrDefault(skill.Id);
                var current = versions?.FirstOrDefault(v => v.Id == skill.CurrentVersion);

                if (!existingLive.TryGetValue(skill.Name, out var holder))
                {
                    skill.Reach = libraryReach;
                    skill.Agent = "";
                    skill.LiveKey = $"{libraryReach}|{skill.Name}";
                    if (oldReach == "agent")
                    {
                        skill.AllAgents = false;
                        skill.SharedAgents = string.IsNullOrWhiteSpace(oldAgent) ? [] : [oldAgent];
                    }
                    session.Store(skill);
                    UpdateLegacyVersions(session, versions, libraryReach);
                    existingLive[skill.Name] = skill;
                    if (current is not null) liveVersions[current.Id] = current;
                    migrated++;
                    continue;
                }

                // Collision with an already-live library skill of the same name.
                if (oldReach == "agent"
                    && current is not null
                    && liveVersions.TryGetValue(holder.CurrentVersion, out var holderCurrent)
                    && SameContent(current, holderCurrent))
                {
                    if (!holder.AllAgents && !string.IsNullOrWhiteSpace(oldAgent)
                        && !holder.SharedAgents.Contains(oldAgent, StringComparer.Ordinal))
                    {
                        holder.SharedAgents = [.. holder.SharedAgents, oldAgent];
                        holder.SharingRevision++;
                        holder.UpdatedAt = now;
                        session.Store(holder);
                    }

                    session.Delete<Skill>(skill.Id);
                    session.DeleteWhere<SkillVersion>(v => v.SkillId == skill.Id);
                    migrated++;
                    continue;
                }

                // Different content: preserve both by disambiguating the migrated skill's name.
                var suffix = string.IsNullOrWhiteSpace(oldAgent) ? "legacy" : oldAgent;
                var newName = DisambiguateName(skill.Name, suffix, reservedNames);
                skill.Name = newName;
                skill.Reach = libraryReach;
                skill.Agent = "";
                skill.LiveKey = $"{libraryReach}|{newName}";
                if (oldReach == "agent")
                {
                    skill.AllAgents = false;
                    skill.SharedAgents = string.IsNullOrWhiteSpace(oldAgent) ? [] : [oldAgent];
                }
                session.Store(skill);
                UpdateLegacyVersions(session, versions, libraryReach, renameCurrent: (skill.CurrentVersion, newName));
                existingLive[newName] = skill;
                reservedNames.Add(newName);
                if (current is not null) liveVersions[current.Id] = current;
                log?.LogWarning("Migrated legacy skill {SkillId} in org {OrgId} with a disambiguated name due to collision.", skill.Id, orgId);
                migrated++;
            }
        }

        await session.SaveChangesAsync(ct);
        return migrated;
    }

    private static void UpdateLegacyVersions(
        IDocumentSession session,
        List<SkillVersion>? versions,
        string libraryReach,
        (Guid VersionId, string NewName)? renameCurrent = null)
    {
        if (versions is null) return;
        foreach (var v in versions)
        {
            v.Reach = libraryReach;
            v.Agent = "";
            if (renameCurrent is { } rc && v.Id == rc.VersionId)
                v.Name = rc.NewName;
            session.Store(v);
        }
    }

    private static string DisambiguateName(string baseName, string suffix, IEnumerable<string> taken)
    {
        var takenSet = taken.ToHashSet(StringComparer.Ordinal);
        var cleanSuffix = new string(suffix.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' ? c : '-').ToArray()).Trim('-');
        if (cleanSuffix.Length > 16) cleanSuffix = cleanSuffix[..16].TrimEnd('-');
        if (string.IsNullOrEmpty(cleanSuffix)) cleanSuffix = "shared";

        var candidate = TrimSkillName(baseName, $"-{cleanSuffix}");
        if (!takenSet.Contains(candidate)) return candidate;

        for (var i = 2; ; i++)
        {
            var numbered = TrimSkillName(baseName, $"-{cleanSuffix}-{i}");
            if (!takenSet.Contains(numbered)) return numbered;
        }
    }

    private static string TrimSkillName(string baseName, string suffix)
    {
        var maxBase = Math.Max(1, SkillLimits.MaxNameChars - suffix.Length);
        var trimmed = (baseName.Length > maxBase ? baseName[..maxBase] : baseName).TrimEnd('-');
        if (trimmed.Length == 0 || trimmed[0] is < 'a' or > 'z') trimmed = "s";
        return trimmed + suffix;
    }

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
