using System.Text.RegularExpressions;
using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Memories;

/// <summary>What a save did.</summary>
public enum MemorySave
{
    Saved,

    /// <summary>The same words are already there.</summary>
    Same,

    /// <summary>There are <see cref="MemoryStore.MaxPerScope"/> already.</summary>
    Full,

    /// <summary>Not everyone the turn speaks to belongs to its scope any more.</summary>
    NotHere,

    /// <summary>The chat is currently off the record, so nothing is remembered.</summary>
    OffRecord,
}

/// <summary>
/// The one place memories are read and written. A turn saves, searches and recalls in one scope (<see cref="ScopeOf"/>), and uses only
/// the memories there that everyone in its audience may see (<see cref="VisibilityPolicy.UsableFor"/>), and, of a
/// person's own, those that are its agent's or that the person gave to all their agents.
/// </summary>
public sealed partial class MemoryStore(IDocumentSession session, IOrgSnapshotSource snapshots)
{
    public const int MaxChars = 500;
    public const int MaxPerScope = 1000;
    public const int MaxFound = 20;
    public const int MaxInPrompt = 30;
    public const int MaxPromptChars = 4000;
    public const string OffRecordRefusal = "This chat is off the record, so nothing is remembered.";

    /// <summary>
    /// A turn's one scope: its speaker's own in their private chat with the agent, else the room's. Never by how many people are
    /// listening: a shared room with one person in it is still a room.
    /// </summary>
    public static Scope ScopeOf(TurnContext ctx) => JobTools.InPrivateChat(ctx) ? Scope.Person(ctx.Speaker) : Scope.Room(ctx.Room);

    /// <summary>Who may see <paramref name="memory"/>: its scope. A scope that can't be read is nobody's.</summary>
    public static Visibility VisibilityOf(Memory memory) => Visibility.Of(
        Scope.TryParse(memory.Scope, out var scope) ? scope : Scope.Person(new PersonId(Guid.Empty)));

    /// <summary><paramref name="text"/> as it is kept: one line, trimmed.</summary>
    public static string Line(string text) => Spaces().Replace(text, " ").Trim();

    /// <summary>Saves <paramref name="text"/> in the turn's scope (or the agent's shared scope when enabled).</summary>
    public async Task<MemorySave> SaveAsync(TurnContext ctx, string text, DateTimeOffset now, CancellationToken ct, AgentDefinition? agent = null, bool saveChanges = true, OrgSnapshot? orgSnapshot = null) =>
        (await SaveWithIdAsync(ctx, text, now, ct, agent, saveChanges, orgSnapshot)).Status;

    /// <summary>Saves <paramref name="text"/> in the turn's scope and returns the inserted <see cref="Memory.Id"/> when saved.</summary>
    public async Task<(MemorySave Status, Guid? MemoryId)> SaveWithIdAsync(TurnContext ctx, string text, DateTimeOffset now, CancellationToken ct, AgentDefinition? agent = null, bool saveChanges = true, OrgSnapshot? orgSnapshot = null)
    {
        var inPrivateChat = JobTools.InPrivateChat(ctx);
        var writeShared = AgentMemoryAccess.ShouldWriteShared(agent, inPrivateChat);
        var scope = writeShared ? Scope.Agent(ctx.Agent) : ScopeOf(ctx);
        var line = Line(text);
        var org = orgSnapshot ?? await snapshots.GetAsync(ctx.Org, ct);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, ct);
        if (stream.Aggregate is not { Closed: false } thread) return (MemorySave.NotHere, null);
        if (thread.OffRecord) return (MemorySave.OffRecord, null);

        var audienceIds = ctx.Audience.Select(p => p.Value).Distinct().ToArray();
        var batch = session.CreateBatchQuery();
        var turnRead = batch.Load<TurnRecord>(ctx.Turn.Value);
        var roomRead = batch.Load<Room>(ctx.Room.Value);
        var peopleRead = audienceIds.Length > 0 ? batch.LoadMany<Person>().ById<Guid>(audienceIds) : null;
        var groupsRead = writeShared && agent is { GroupIds.Count: > 0 }
            ? batch.LoadMany<OrgGroup>().ById<Guid>(agent.GroupIds.ToArray())
            : null;
        await batch.Execute(ct);

        // Also refuse when the message that triggered this turn was off the record, even if recording resumed mid-turn.
        var turn = await turnRead;
        if (turn is not null && await session.LoadAsync<MessageRecord>(turn.TriggerMessageId, ct) is { OffRecord: true })
            return (MemorySave.OffRecord, null);

        // Fail closed: a room that is gone, or that the speaker/audience left or was deactivated since the call was made, keeps nothing.
        var usable = writeShared
            ? AgentMemoryAccess.UsableForAudience(ctx.Audience, agent, org)
            : VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(scope), org);
        if (!usable) return (MemorySave.NotHere, null);

        var livePeople = peopleRead is not null ? await peopleRead : [];
        if (livePeople.Count != audienceIds.Length || livePeople.Any(p => p.DisabledAt is not null || !Enum.IsDefined(p.Role) || p.OrgId != ctx.Org.Value))
            return (MemorySave.NotHere, null);

        if (groupsRead is not null)
        {
            var liveGroups = (await groupsRead).Where(g => g.OrgId == ctx.Org.Value).ToList();
            foreach (var person in livePeople)
            {
                var personGroups = liveGroups.Where(g => g.Members.Contains(person.Id)).Select(g => g.Id).ToHashSet();
                if (!GroupAccess.CanAccessAgent(agent!, person.Id, person.Role, personGroups))
                    return (MemorySave.NotHere, null);
            }
        }

        var currentRoom = await roomRead;
        if (currentRoom is not null && (currentRoom.Gone || currentRoom.DeletingAt is not null || currentRoom.OrgId != ctx.Org.Value))
            return (MemorySave.NotHere, null);
        if (!writeShared && scope.Kind == ScopeKind.Room && (currentRoom is null || !ctx.Audience.All(p => currentRoom.People.Contains(p.Value))))
            return (MemorySave.NotHere, null);
        // Only this chat's own scope: a matching note from another room must not stand in for saving here.
        if ((await UsableAsync(session, ctx, org, ct, agent)).Any(m => m.Scope == scope.ToString() && string.Equals(m.Text, line, StringComparison.OrdinalIgnoreCase))) return (MemorySave.Same, null);
        var key = scope.ToString();
        if (await session.Query<Memory>().CountAsync(m => m.OrgId == ctx.Org.Value && m.Scope == key, ct) >= MaxPerScope) return (MemorySave.Full, null);
        var memoryId = Guid.NewGuid();
        session.Insert(new Memory
        {
            Id = memoryId, OrgId = ctx.Org.Value, Scope = key, Text = line, SavedBy = ctx.Speaker.Value, Agent = ctx.Agent.Value, At = KnownQuery.Micro(now),
            ThreadId = ctx.Thread.Value,
        });
        if (saveChanges)
            await session.SaveChangesAsync(ct);
        return (MemorySave.Saved, memoryId);
    }

    /// <summary>The turn's memories that hold every word of <paramref name="query"/> (any case), newest first; all of them for no words.</summary>
    public async Task<IReadOnlyList<Memory>> SearchAsync(TurnContext ctx, string query, CancellationToken ct, AgentDefinition? agent = null) =>
        await SearchAsync(ctx, query, await snapshots.GetAsync(ctx.Org, ct), ct, agent);

    /// <summary>The same, against <paramref name="org"/>, so a caller reading learned memories too uses one snapshot for both.</summary>
    public async Task<IReadOnlyList<Memory>> SearchAsync(TurnContext ctx, string query, OrgSnapshot org, CancellationToken ct, AgentDefinition? agent = null)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var usable = await UsableAsync(session, ctx, org, ct, agent);
        return [.. usable.Where(m => words.All(w => m.Text.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(MaxFound)];
    }

    /// <summary>Stages deleting one of the turn's memories without committing; returns null when none matched.</summary>
    public async Task<Memory?> StageForgetAsync(TurnContext ctx, Guid id, CancellationToken ct, AgentDefinition? agent = null)
    {
        var usable = await UsableAsync(session, ctx, await snapshots.GetAsync(ctx.Org, ct), ct, agent);
        if (usable.FirstOrDefault(m => m.Id == id) is not { } memory) return null;
        session.Delete(memory);
        return memory;
    }

    /// <summary>Deletes one of the turn's memories; false when it has none of that id.</summary>
    public async Task<bool> ForgetAsync(TurnContext ctx, Guid id, CancellationToken ct, AgentDefinition? agent = null)
    {
        if (await StageForgetAsync(ctx, id, ct, agent) is null) return false;
        await session.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Lists all memory ids in <paramref name="scope"/> for room erasure cascades.</summary>
    public static Task<IReadOnlyList<Guid>> IdsInScopeAsync(IQuerySession session, Guid orgId, string scope, CancellationToken ct) =>
        session.Query<Memory>()
            .Where(m => m.OrgId == orgId && m.Scope == scope)
            .Select(m => m.Id)
            .ToListAsync(ct);

    /// <summary>Counts memories in <paramref name="scope"/> inside a batch query.</summary>
    public static Task<long> CountInScope(Marten.Services.BatchQuerying.IBatchedQuery batch, Guid orgId, string scope) =>
        batch.Query<Memory>()
            .Where(m => m.OrgId == orgId && m.Scope == scope)
            .Count();

    /// <summary>What a turn's prompt shows: the newest, within <see cref="MaxInPrompt"/> and <see cref="MaxPromptChars"/>.</summary>
    public static async Task<IReadOnlyList<Memory>> ForPromptAsync(IQuerySession query, TurnContext ctx, OrgSnapshot org, CancellationToken ct, AgentDefinition? agent = null)
    {
        var shown = new List<Memory>();
        var chars = 0;
        foreach (var memory in (await UsableAsync(query, ctx, org, ct, agent)).Take(MaxInPrompt))
        {
            if ((chars += memory.Text.Length) > MaxPromptChars) break;
            shown.Add(memory);
        }
        return shown;
    }

    /// <summary>A person's own memories that they may see, newest first.</summary>
    public async Task<IReadOnlyList<Memory>> ListForAsync(OrgId org, PersonId person, CancellationToken ct) =>
        await ListForAsync(session, org, person, await snapshots.GetAsync(org, ct), ct);

    /// <summary>A person's own memories that they may see, newest first, using a read-only <see cref="IQuerySession"/> and preloaded <see cref="OrgSnapshot"/>.</summary>
    public static async Task<IReadOnlyList<Memory>> ListForAsync(IQuerySession query, OrgId org, PersonId person, OrgSnapshot snapshot, CancellationToken ct)
    {
        var key = Scope.Person(person).ToString();
        var all = await query.Query<Memory>().Where(m => m.OrgId == org.Value && m.Scope == key).OrderByDescending(m => m.At).ToListAsync(ct);
        return [.. all.Where(m => VisibilityPolicy.CanSee(person, VisibilityOf(m), snapshot))];
    }

    /// <summary>One of <paramref name="person"/>'s own notes by id, admitted as the list admits it; null otherwise.</summary>
    public async Task<Memory?> FindForAsync(OrgId org, PersonId person, Guid id, CancellationToken ct)
    {
        if (await session.LoadAsync<Memory>(id, ct) is not { } memory || memory.OrgId != org.Value || memory.Scope != Scope.Person(person).ToString())
            return null;
        return VisibilityPolicy.CanSee(person, VisibilityOf(memory), await snapshots.GetAsync(org, ct)) ? memory : null;
    }

    /// <summary>
    /// The notes saved in <paramref name="threadId"/> that <paramref name="person"/> may see, the newest <paramref name="max"/>, newest
    /// first: the chat's "remembered" lines.
    /// </summary>
    public async Task<IReadOnlyList<Memory>> AddedInThreadAsync(OrgId org, PersonId person, Guid threadId, int max, CancellationToken ct)
    {
        var snapshot = await snapshots.GetAsync(org, ct);
        var rows = await session.Query<Memory>().Where(m => m.OrgId == org.Value && m.ThreadId == threadId).OrderByDescending(m => m.At).Take(max).ToListAsync(ct);
        var agentIds = rows
            .Select(m => Scope.TryParse(m.Scope, out var s) && s.Kind == ScopeKind.Agent ? s.Id : null)
            .Where(id => id is not null)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Dictionary<string, AgentDefinition> sharedAgents = agentIds.Length == 0
            ? []
            : (await session.LoadManyAsync<AgentDefinition>(ct, agentIds)).Where(a => a.OrgId == org.Value).ToDictionary(a => a.Id, StringComparer.Ordinal);
        return [.. rows.Where(m =>
        {
            var vis = VisibilityOf(m);
            if (vis.Scope.Kind == ScopeKind.Agent)
                return sharedAgents.TryGetValue(vis.Scope.Id, out var a) && AgentMemoryAccess.CanAccess(person, a, snapshot);
            return VisibilityPolicy.CanSee(person, vis, snapshot);
        })];
    }

    /// <summary>One page of <paramref name="person"/>'s own notes, newest first, filtered and admitted as the list is.</summary>
    public async Task<IReadOnlyList<Memory>> ListForAsync(OrgId org, PersonId person, KnownQuery known, CancellationToken ct)
    {
        // Notes are a person's own (private chats): a room filter has none.
        if (!string.IsNullOrWhiteSpace(known.From) && known.From != "private") return [];
        var snapshot = await snapshots.GetAsync(org, ct);
        var table = $"{session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_memory";
        var found = new List<Memory>(known.Take);
        // Batch after batch by position (the last row's time and id), so a row deleted meanwhile shifts nothing.
        for (var batch = known; found.Count < known.Take;)
        {
            var (filters, args) = batch.Filters();
            var sql = "select data from " + table + " where CAST(data->>'OrgId' as uuid) = ? and data->>'Scope' = ?" + filters
                + " order by (data->>'At')::timestamptz desc, id desc limit ?";
            object[] values = [org.Value, Scope.Person(person).ToString(), .. args, known.Take];
            var page = await session.QueryAsync<Memory>(sql, ct, values);
            found.AddRange(page.Where(m => VisibilityPolicy.CanSee(person, VisibilityOf(m), snapshot)).Take(known.Take - found.Count));
            if (page.Count < known.Take) break;
            batch = batch.After(page[^1].At, page[^1].Id);
        }
        return found;
    }

    /// <summary>The turn's notes, newest first.</summary>
    public static async Task<IReadOnlyList<Memory>> UsableAsync(IQuerySession query, TurnContext ctx, OrgSnapshot org, CancellationToken ct, AgentDefinition? agent = null)
    {
        var scope = ScopeOf(ctx);
        var key = scope.ToString();
        // A shared room also reads the rooms whose people include all of its own (LearnedStore.HomesFor); a private chat, its one scope.
        var homesList = JobTools.InPrivateChat(ctx) ? new List<string> { key } : [.. LearnedStore.HomesFor(ctx, org)];
        var sharedAgentKey = agent is not null && AgentMemoryAccess.UsableForAudience(ctx.Audience, agent, org)
            ? Scope.Agent(ctx.Agent).ToString()
            : null;
        if (sharedAgentKey is not null && !homesList.Contains(sharedAgentKey, StringComparer.Ordinal))
            homesList.Add(sharedAgentKey);
        string[] homes = [.. homesList];
        var all = await query.Query<Memory>().Where(m => m.OrgId == ctx.Org.Value && m.Scope.IsOneOf(homes)).OrderByDescending(m => m.At).ToListAsync(ct);
        return [.. all.Where(m =>
            (sharedAgentKey is not null && m.Scope == sharedAgentKey)
            || ((m.Scope == key ? IsAgents(m, scope, ctx.Agent) : m.Agent == ctx.Agent.Value)
                && VisibilityPolicy.UsableFor(ctx.Audience, VisibilityOf(m), org)))];
    }

    private static bool IsAgents(Memory memory, Scope scope, AgentId agent) =>
        scope.Kind != ScopeKind.Person || memory.AllAgents || memory.Agent == agent.Value;

    /// <summary>Loads all <see cref="Memory"/> notes for an organization (for nightly reconciliation).</summary>
    public static Task<IReadOnlyList<Memory>> AllForOrgAsync(IQuerySession session, Guid orgId, CancellationToken ct) =>
        session.Query<Memory>().Where(m => m.OrgId == orgId).ToListAsync(ct);

    /// <summary>Deletes exact-duplicate <see cref="Memory"/> notes identified by reconciliation.</summary>
    public static async Task<int> DeleteDuplicatesAsync(IDocumentSession session, IReadOnlyList<Memory> duplicates, CancellationToken ct)
    {
        if (duplicates.Count == 0) return 0;
        foreach (var duplicate in duplicates)
            session.Delete(duplicate);
        await session.SaveChangesAsync(ct);
        return duplicates.Count;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
