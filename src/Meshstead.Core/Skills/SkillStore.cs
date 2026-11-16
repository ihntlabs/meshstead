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
            // Defence in depth (Ruling 32): skill_manage asks a person first, so no write of today's reaches this unapproved.
            if (w.ReadOutside) return Refused(SkillCopy.ReadOutside);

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

    // Rules 1 and 2: a room that is here with everyone in it, and a turn that read nothing private it may not keep here.
    private static SkillOutcome? Gate(SkillWrite w, OrgSnapshot org, string name)
    {
        var use = w.Use;
        if (use.Room is not { } room || use.Audience.Count == 0
            || !org.RoomMembers.TryGetValue(room, out var members) || !use.Audience.All(members.Contains))
            return NotFound(name);
        // Ruling 1: in the person's own private room, what the turn read is theirs, and only they can use the skill.
        if (w.ReadPrivate && PrivateRoomPerson(use) is null) return Refused(SkillCopy.ReadPrivate);
        return null;
    }

    // The one person whose private room with the agent this is, when the audience is exactly them.
    private static PersonId? PrivateRoomPerson(SkillUse use) => use.PrivatePerson;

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
