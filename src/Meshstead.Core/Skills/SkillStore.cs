using Marten;
using Meshstead.Orgs;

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
/// Precedence, for the index and for a name: the skill of the conversation's own room; then another member's private-room
/// skill (the household setting), the earliest created first and the lowest id on a tie; then the agent's own; then a
/// bundled one. One line, and one skill, per name.
/// </para>
/// </summary>
public sealed class SkillStore(IDocumentSession session, IOrgSnapshotSource snapshots, IBundledSkills bundled, TimeProvider clock)
{
    /// <summary>The name of the unique index on a skill's (org, agent, live key). A conflict handler tells this violation from any other by it.</summary>
    public const string LiveKeyIndex = "skill_live_key";

    // Held for the writes (a later task); the reads below take no time.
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

        var note = SkillReach.NoteUsable(head, use, org) ? version.Note : "";
        return new SkillText(head.Name, head.Description, version.Body, note, version.Files, head.Tags);
    }

    private async Task<(ResolvedSkill? Resolved, OrgSnapshot Org)> ResolveWithOrgAsync(SkillUse use, string name, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(use.Org, ct);
        // A name the write path could not have stored is no skill: answered before any query (a NUL cannot even be sent to the database).
        if (!LegalName(name)) return (null, org);
        var winners = Winners(await UsableAsync(session, use, org, name, ct), use);
        if (winners.TryGetValue(name, out var stored)) return (new ResolvedSkill(stored, null), org);

        if (SkillReach.BundledUsable(use, org) && bundled.All.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal)) is { } b)
            return (new ResolvedSkill(null, b), org);
        return (null, org);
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

    // One skill per name: the lowest rank, then the earliest created, then the lowest id.
    private static Dictionary<string, Skill> Winners(IEnumerable<Skill> usable, SkillUse use) =>
        usable
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(s => Rank(s, use)).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id).First(),
                StringComparer.Ordinal);

    // 0: the conversation's own room. 1: another room's, which is usable only through the household setting. 2: the agent's own.
    private static int Rank(Skill skill, SkillUse use)
    {
        if (!SkillReach.TryParse(skill.Reach, out var reach)) return int.MaxValue;
        if (reach.Kind == SkillReachKind.Agent) return 2;
        return use.Room is { } room && room.Value == reach.Room ? 0 : 1;
    }

    // The shape of every stored name: 2 to 64 characters, a lower-case letter, then lower-case letters, digits or dashes.
    private static bool LegalName(string? name)
    {
        if (name is null || name.Length < SkillLimits.MinNameChars || name.Length > SkillLimits.MaxNameChars) return false;
        if (name[0] is < 'a' or > 'z') return false;
        return name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }
}
