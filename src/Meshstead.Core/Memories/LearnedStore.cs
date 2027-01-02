using System.Globalization;
using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Memories;

/// <summary>What recall returns for a turn or search: relevant memories plus per-person cards.</summary>
public sealed record Recalled(
    IReadOnlyList<LearnedMemory> Memories,
    IReadOnlyDictionary<PersonId, IReadOnlyList<LearnedMemory>> Cards);

/// <summary>
/// Single read/forget path for <see cref="LearnedMemory"/>. Every memory returned must have at least one source message
/// and every source message must currently be readable by the entire <c>audience</c> in <see cref="IConversationReader.ReadByIdsAsync"/>;
/// any hidden or deleted replacer is ignored so a hidden replacer never suppresses a visible memory.
/// </summary>
public sealed class LearnedStore(IQuerySession q, IConversationReader reader, IOrgSnapshotSource snapshots, TimeProvider clock)
{
    public const int MaxRecall = 12;
    public const int PageSize = 50;
    public const int MaxCardsPerPerson = 5;
    public const int MaxLearnedChars = 2_000;
    public const int MaxCardChars = 1_200;
    public const double MinVectorCosine = 0.25;

    /// <summary>Homes searched for <paramref name="ctx"/>: the speaker's private home plus their current shared rooms in a private chat; the room's home only in a shared room; plus the agent's shared home when enabled.</summary>
    public static IReadOnlyList<string> HomesFor(TurnContext ctx, OrgSnapshot org, AgentDefinition? agent = null)
    {
        var homes = HomesFor(JobTools.InPrivateChat(ctx), ctx.Speaker, ctx.Room, org);
        if (agent is not null && AgentMemoryAccess.UsableForAudience(ctx.Audience, agent, org))
        {
            var sharedHome = Scope.Agent(ctx.Agent).ToString();
            if (!homes.Contains(sharedHome, StringComparer.Ordinal))
                return [.. homes, sharedHome];
        }
        return homes;
    }

    private static IReadOnlyList<string> HomesFor(bool inPrivateChat, PersonId speaker, RoomId room, OrgSnapshot org)
    {
        if (!inPrivateChat) return SharedRoomHomes(room, org);
        var homes = new List<string> { Scope.Person(speaker).ToString() };
        homes.AddRange(org.RoomMembers
            .Where(kv => kv.Value.Contains(speaker))
            .Select(kv => Scope.Room(kv.Key).ToString())
            .Order(StringComparer.Ordinal));
        return [.. homes.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// A shared room's homes: its own; every other shared room whose people include all of this room's people now; and, when
    /// this room's only person is P, P's own. Each memory is still admitted by its own sources (or a note by its visibility).
    /// </summary>
    private static IReadOnlyList<string> SharedRoomHomes(RoomId room, OrgSnapshot org)
    {
        var homes = new List<string> { Scope.Room(room).ToString() };
        if (!org.RoomMembers.TryGetValue(room, out var here) || here.Count == 0) return homes;
        homes.AddRange(org.RoomMembers
            .Where(kv => kv.Key != room && org.PrivateRooms?.Contains(kv.Key) != true && here.IsSubsetOf(kv.Value))
            .Select(kv => Scope.Room(kv.Key).ToString())
            .Order(StringComparer.Ordinal));
        if (here.Count == 1) homes.Add(Scope.Person(here.Single()).ToString());
        return homes;
    }

    private static IReadOnlyList<string> PersonHomes(PersonId person, OrgSnapshot org) =>
        HomesFor(inPrivateChat: true, person, default, org);

    /// <summary>
    /// Filters <paramref name="memories"/> down to those with at least one source whose entire <see cref="LearnedMemory.Sources"/>
    /// list is currently readable by every person in <paramref name="audience"/> (or still exists when in <paramref name="agent"/>'s shared home). Preserves input order.
    /// </summary>
    public async Task<IReadOnlyList<LearnedMemory>> UsableAsync(IReadOnlySet<PersonId> audience, OrgSnapshot org,
        IReadOnlyList<LearnedMemory> memories, CancellationToken ct, AgentDefinition? agent = null)
    {
        if (audience.Count == 0 || memories.Count == 0) return [];
        var withSources = memories.Where(m => m.Sources.Count > 0).ToList();
        if (withSources.Count == 0) return [];

        var sharedAgentHome = agent is not null && AgentMemoryAccess.UsableForAudience(audience, agent, org)
            ? Scope.Agent(new AgentId(agent.Id)).ToString()
            : null;

        var sharedRows = sharedAgentHome is null
            ? []
            : withSources.Where(m => m.Home == sharedAgentHome && m.Agent == agent!.Id).ToList();
        var scopedRows = withSources
            .Where(m => !m.Home.StartsWith("agent:", StringComparison.Ordinal))
            .ToList();

        HashSet<Guid> existingSharedIds = [];
        if (sharedRows.Count > 0)
        {
            var sharedSourceIds = sharedRows.SelectMany(m => m.Sources).Distinct().ToArray();
            existingSharedIds = [.. await reader.ExistingMessageIdsAsync(sharedSourceIds, org.Id, ct)];
        }

        HashSet<Guid> visibleScopedIds = [];
        if (scopedRows.Count > 0)
        {
            var scopedSourceIds = scopedRows.SelectMany(m => m.Sources).Distinct().ToArray();
            visibleScopedIds = (await reader.ReadByIdsAsync(scopedSourceIds, audience, org, ct)).Select(m => m.Id).ToHashSet();
        }

        return [.. withSources.Where(m =>
            sharedAgentHome is not null && m.Home == sharedAgentHome && m.Agent == agent!.Id
                ? m.Sources.All(existingSharedIds.Contains)
                : !m.Home.StartsWith("agent:", StringComparison.Ordinal) && m.Sources.All(visibleScopedIds.Contains))];
    }

    /// <summary>
    /// Searches and recalls usable, non-superseded learned memories for <paramref name="ctx"/> (plus optional per-person
    /// cards when <paramref name="includeCards"/> is true). Never uses a full-text index; gates non-empty queries on
    /// English <c>ts_rank_cd &gt; 0</c> OR matching <paramref name="embeddingKey"/> cosine <c>&gt;= 0.25</c>.
    /// Set <paramref name="matchAnyTerm"/> for conversational triggers so non-stopword terms match via <c>OR</c> instead of requiring every word.
    /// </summary>
    public async Task<Recalled> RecallAsync(TurnContext ctx, OrgSnapshot org, string query, float[]? vector,
        string? embeddingKey, CancellationToken ct, bool includeCards = true, bool matchAnyTerm = false, AgentDefinition? agent = null)
    {
        var homes = HomesFor(ctx, org, agent).ToArray();
        var emptyCards = new Dictionary<PersonId, IReadOnlyList<LearnedMemory>>();
        if (homes.Length == 0 || ctx.Audience.Count == 0) return new Recalled([], emptyCards);

        var ftsQuery = matchAnyTerm ? BuildOrQuery(query ?? "") : (query ?? "");
        var hasVector = vector is { Length: > 0 } && !string.IsNullOrWhiteSpace(embeddingKey);
        // When an ambient trigger has only @mentions/punctuation (empty FTS query) and no vector, skip FTS rather than falling back to unfiltered recency.
        if (matchAnyTerm && !string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(ftsQuery) && !hasVector)
        {
            var onlyCards = includeCards ? await RecallCardsAsync(ctx, org, homes, ct, agent) : emptyCards;
            return new Recalled([], onlyCards);
        }

        var recalled = await SearchCandidatesAsync(ctx, org, homes, ftsQuery, vector, embeddingKey, ct, agent);
        if (!includeCards) return new Recalled(recalled, emptyCards);

        var cards = await RecallCardsAsync(ctx, org, homes, ct, agent);
        return new Recalled(recalled, cards);
    }

    internal static string BuildOrQuery(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var terms = System.Text.RegularExpressions.Regex.Matches(text, @"@?[\p{L}\p{N}_]+")
            .Select(m => m.Value)
            .Where(t => !t.StartsWith('@') && !string.Equals(t, "OR", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(t, "AND", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(t, "NOT", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToArray();
        return terms.Length == 0 ? "" : string.Join(" OR ", terms);
    }

    private string Table => $"{q.DocumentStore.Options.DatabaseSchemaName}.mt_doc_learnedmemory";

    private async Task<IReadOnlyList<LearnedMemory>> SearchCandidatesAsync(TurnContext ctx, OrgSnapshot org, string[] homes,
        string query, float[]? vector, string? embeddingKey, CancellationToken ct, AgentDefinition? agent = null)
    {
        var table = Table;
        var hasVector = vector is { Length: > 0 } && !string.IsNullOrWhiteSpace(embeddingKey);
        var vectorLiteral = hasVector
            ? "[" + string.Join(",", vector!.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]"
            : null;
        var hasQuery = !string.IsNullOrWhiteSpace(query) || hasVector;

        var selected = new List<LearnedMemory>(MaxRecall);
        var offset = 0;
        while (selected.Count < MaxRecall)
        {
            IReadOnlyList<LearnedMemory> page;
            if (!hasQuery)
            {
                var sql = $"""
                    select data from {table}
                    where CAST(data->>'OrgId' as uuid) = ?
                      and data->>'Agent' = ?
                      and data->>'Home' = any(?)
                    order by (data->>'At')::timestamptz desc, id
                    limit ? offset ?
                    """;
                page = await q.QueryAsync<LearnedMemory>(sql, ct, ctx.Org.Value, ctx.Agent.Value, homes, PageSize, offset);
            }
            else if (hasVector)
            {
                // Compute vector cosine in a CTE guarded by EmbeddingKey so Postgres cannot evaluate <=> on a vector of another model's dimension.
                var sql = $"""
                    select data from (
                      select data, id,
                        ts_rank_cd(to_tsvector('english', data->>'Text'), websearch_to_tsquery('english', ?), 0) as fts_rank,
                        case
                          when data->>'EmbeddingKey' = ? and data->>'Embedding' is not null
                          then greatest(0.0, 1.0 - ((data->>'Embedding')::vector <=> ?::vector))
                          else 0.0
                        end as cosine,
                        greatest(0.0, extract(epoch from (?::timestamptz - (data->>'At')::timestamptz)) / 86400.0) as age_days
                      from {table}
                      where CAST(data->>'OrgId' as uuid) = ?
                        and data->>'Agent' = ?
                        and data->>'Home' = any(?)
                    ) s
                    where (s.fts_rank > 0 or s.cosine >= ?)
                    order by (s.cosine + 0.6 * least(1.0, 10.0 * s.fts_rank) + 0.2 * exp(-s.age_days / 180.0)) desc,
                             (s.data->>'At')::timestamptz desc, s.id
                    limit ? offset ?
                    """;
                page = await q.QueryAsync<LearnedMemory>(sql, ct,
                    query, embeddingKey!, vectorLiteral!, clock.GetUtcNow(), ctx.Org.Value, ctx.Agent.Value, homes, MinVectorCosine, PageSize, offset);
            }
            else
            {
                var sql = $"""
                    select data from (
                      select data, id,
                        ts_rank_cd(to_tsvector('english', data->>'Text'), websearch_to_tsquery('english', ?), 0) as fts_rank,
                        greatest(0.0, extract(epoch from (?::timestamptz - (data->>'At')::timestamptz)) / 86400.0) as age_days
                      from {table}
                      where CAST(data->>'OrgId' as uuid) = ?
                        and data->>'Agent' = ?
                        and data->>'Home' = any(?)
                    ) s
                    where s.fts_rank > 0
                    order by (0.6 * least(1.0, 10.0 * s.fts_rank) + 0.2 * exp(-s.age_days / 180.0)) desc,
                             (s.data->>'At')::timestamptz desc, s.id
                    limit ? offset ?
                    """;
                page = await q.QueryAsync<LearnedMemory>(sql, ct,
                    query, clock.GetUtcNow(), ctx.Org.Value, ctx.Agent.Value, homes, PageSize, offset);
            }

            if (page.Count == 0) break;

            var usable = await UsableAsync(ctx.Audience, org, page, ct, agent);
            var active = await SuppressReplacedAsync(q, usable, rows => UsableAsync(ctx.Audience, org, rows, ct, agent), ct);
            foreach (var item in active)
            {
                selected.Add(item);
                if (selected.Count >= MaxRecall) break;
            }

            if (page.Count < PageSize) break;
            offset += PageSize;
        }

        return selected;
    }

    private async Task<IReadOnlyDictionary<PersonId, IReadOnlyList<LearnedMemory>>> RecallCardsAsync(
        TurnContext ctx, OrgSnapshot org, string[] homes, CancellationToken ct, AgentDefinition? agent = null)
    {
        var distinctPeople = new List<PersonId>(ctx.Audience.Count) { ctx.Speaker };
        distinctPeople.AddRange(ctx.Audience.Where(p => p != ctx.Speaker).OrderBy(p => p.Value));
        distinctPeople = [.. distinctPeople.Distinct()];
        var buckets = distinctPeople.ToDictionary(p => p, _ => new List<LearnedMemory>(MaxCardsPerPerson));

        var table = Table;
        DateTimeOffset? cursorAt = null;
        Guid? cursorId = null;
        while (true)
        {
            var pendingGuids = distinctPeople.Where(p => buckets[p].Count < MaxCardsPerPerson).Select(p => p.Value).ToArray();
            if (pendingGuids.Length == 0) break;

            IReadOnlyList<LearnedMemory> page;
            if (cursorAt is { } at && cursorId is { } id)
            {
                var cursor = at.ToString("O", CultureInfo.InvariantCulture);
                page = await q.QueryAsync<LearnedMemory>($"""
                    select data - 'Embedding' from {table}
                    where CAST(data->>'OrgId' as uuid) = ?
                      and data->>'Agent' = ?
                      and data->>'Home' = any(?)
                      and data->>'About' is not null
                      and CAST(data->>'About' as uuid) = any(?)
                      and ((data->>'At')::timestamptz < ?::timestamptz or ((data->>'At')::timestamptz = ?::timestamptz and id > ?))
                    order by (data->>'At')::timestamptz desc, id asc
                    limit ?
                    """, ct, ctx.Org.Value, ctx.Agent.Value, homes, pendingGuids, cursor, cursor, id, PageSize);
            }
            else
            {
                page = await q.QueryAsync<LearnedMemory>($"""
                    select data - 'Embedding' from {table}
                    where CAST(data->>'OrgId' as uuid) = ?
                      and data->>'Agent' = ?
                      and data->>'Home' = any(?)
                      and data->>'About' is not null
                      and CAST(data->>'About' as uuid) = any(?)
                    order by (data->>'At')::timestamptz desc, id asc
                    limit ?
                    """, ct, ctx.Org.Value, ctx.Agent.Value, homes, pendingGuids, PageSize);
            }

            if (page.Count == 0) break;

            var remaining = page.Where(m => m.About is { } a && buckets.TryGetValue(new PersonId(a), out var list) && list.Count < MaxCardsPerPerson).ToList();
            if (remaining.Count > 0)
            {
                var usable = await UsableAsync(ctx.Audience, org, remaining, ct, agent);
                var active = await SuppressReplacedAsync(q, usable, rows => UsableAsync(ctx.Audience, org, rows, ct, agent), ct);
                foreach (var m in active)
                {
                    if (m.About is { } a && buckets.TryGetValue(new PersonId(a), out var list) && list.Count < MaxCardsPerPerson)
                        list.Add(m);
                }
            }

            if (page.Count < PageSize) break;
            cursorAt = page[^1].At;
            cursorId = page[^1].Id;
        }

        var cards = new Dictionary<PersonId, IReadOnlyList<LearnedMemory>>();
        foreach (var person in distinctPeople)
        {
            var items = buckets[person];
            if (items.Count > 0) cards[person] = items;
        }
        return cards;
    }

    /// <summary>
    /// Excludes memories whose <see cref="LearnedMemory.ReplacedBy"/> points to a replacer that is itself admitted by
    /// <paramref name="admit"/> (the same admission as the memories'). If a replacer is missing or hidden here, the original memory stays visible.
    /// </summary>
    private static async Task<IReadOnlyList<LearnedMemory>> SuppressReplacedAsync(IQuerySession session, IReadOnlyList<LearnedMemory> admitted,
        Func<IReadOnlyList<LearnedMemory>, Task<IReadOnlyList<LearnedMemory>>> admit, CancellationToken ct)
    {
        if (admitted.Count == 0) return admitted;
        var replacerIds = admitted.Select(m => m.ReplacedBy).OfType<Guid>().Distinct().ToArray();
        if (replacerIds.Length == 0) return admitted;

        var replacers = await session.LoadManyAsync<LearnedMemory>(ct, replacerIds);
        var usableReplacers = (await admit(replacers)).Select(m => m.Id).ToHashSet();
        if (usableReplacers.Count == 0) return admitted;

        return [.. admitted.Where(m => m.ReplacedBy is not { } r || !usableReplacers.Contains(r))];
    }

    /// <summary>
    /// Lists every usable, non-superseded learned memory a person may see (from their private chats or any shared room they
    /// belong to), across all agents, newest first (for Settings, Memory).
    /// </summary>
    public async Task<IReadOnlyList<LearnedMemory>> ListForAsync(OrgId org, PersonId person, CancellationToken ct)
    {
        var snapshot = await snapshots.GetAsync(org, ct);
        var homes = PersonHomes(person, snapshot).ToArray();
        var candidates = await q.Query<LearnedMemory>()
            .Where(m => m.OrgId == org.Value && m.Home.IsOneOf(homes))
            .OrderByDescending(m => m.At)
            .ToListAsync(ct);

        IReadOnlySet<PersonId> viewer = new HashSet<PersonId> { person };
        var usable = await UsableAsync(viewer, snapshot, candidates, ct);
        return await SuppressReplacedAsync(q, usable, rows => UsableAsync(viewer, snapshot, rows, ct), ct);
    }

    /// <summary>
    /// One page of what <paramref name="person"/> may see that agents learned (as the full list admits it), newest first, filtered.
    /// Rows the person may not read are skipped, not counted, batch by batch, so a page never loads every row of the org.
    /// </summary>
    public async Task<IReadOnlyList<LearnedMemory>> ListForAsync(OrgId org, PersonId person, KnownQuery known, CancellationToken ct)
    {
        var snapshot = await snapshots.GetAsync(org, ct);
        string[] homes = string.IsNullOrWhiteSpace(known.From) ? [.. PersonHomes(person, snapshot)]
            : known.From == "private" ? [Scope.Person(person).ToString()] : [known.From!];
        IReadOnlySet<PersonId> viewer = new HashSet<PersonId> { person };
        var found = new List<LearnedMemory>(known.Take);
        // Batch after batch by position (the last row's time and id), so a row deleted meanwhile shifts nothing.
        for (var batch = known; found.Count < known.Take;)
        {
            var (filters, args) = batch.Filters();
            var sql = "select data from " + Table + " where CAST(data->>'OrgId' as uuid) = ? and data->>'Home' = any(?)" + filters
                + " order by (data->>'At')::timestamptz desc, id desc limit ?";
            List<object> values = [org.Value, homes];
            values.AddRange(args);
            values.Add(known.Take);
            var page = await q.QueryAsync<LearnedMemory>(sql, ct, [.. values]);
            var usable = await UsableAsync(viewer, snapshot, page, ct);
            found.AddRange((await SuppressReplacedAsync(q, usable, rows => UsableAsync(viewer, snapshot, rows, ct), ct)).Take(known.Take - found.Count));
            if (page.Count < known.Take) break;
            batch = batch.After(page[^1].At, page[^1].Id);
        }
        return found;
    }

    /// <summary>Finds one learned memory by id if the caller may currently read all of its sources.</summary>
    public Task<LearnedMemory?> FindUsableForPersonAsync(OrgId org, PersonId person, Guid id, CancellationToken ct) =>
        FindUsableForPersonAsync(q, org, person, id, ct);

    /// <summary>Finds one learned memory by id in <paramref name="session"/> if <paramref name="person"/> may read it (for under-lock checks).</summary>
    public async Task<LearnedMemory?> FindUsableForPersonAsync(IQuerySession session, OrgId org, PersonId person, Guid id, CancellationToken ct)
    {
        var memory = await session.LoadAsync<LearnedMemory>(id, ct);
        if (memory is null || memory.OrgId != org.Value) return null;
        var snapshot = await snapshots.GetAsync(org, ct);
        var homes = PersonHomes(person, snapshot);
        if (!homes.Contains(memory.Home, StringComparer.Ordinal)) return null;
        return (await UsableAsync(new HashSet<PersonId> { person }, snapshot, [memory], ct)).FirstOrDefault();
    }

    /// <summary>Finds one learned memory by id in <paramref name="session"/> if this turn's agent and audience may currently use it.</summary>
    public async Task<LearnedMemory?> FindUsableForTurnAsync(IQuerySession session, TurnContext ctx, OrgSnapshot org, Guid id, CancellationToken ct, AgentDefinition? agent = null)
    {
        var memory = await session.LoadAsync<LearnedMemory>(id, ct);
        if (memory is null || memory.OrgId != ctx.Org.Value || memory.Agent != ctx.Agent.Value) return null;
        if (!HomesFor(ctx, org, agent).Contains(memory.Home, StringComparer.Ordinal)) return null;
        return (await UsableAsync(ctx.Audience, org, [memory], ct, agent)).FirstOrDefault();
    }

    /// <summary>
    /// What agents learned in <paramref name="threadId"/> that <paramref name="person"/> may read (every source, as the Settings list
    /// admits it), the newest <paramref name="max"/>, newest first: the chat's "remembered" lines.
    /// </summary>
    public async Task<IReadOnlyList<LearnedMemory>> AddedInThreadAsync(OrgId org, PersonId person, Guid threadId, int max, CancellationToken ct)
    {
        var rows = await q.Query<LearnedMemory>()
            .Where(m => m.OrgId == org.Value && m.ThreadId == threadId)
            .OrderByDescending(m => m.At).Take(max)
            .ToListAsync(ct);
        return await UsableAsync(new HashSet<PersonId> { person }, await snapshots.GetAsync(org, ct), rows, ct);
    }

    /// <summary>This chat's active (unreplaced) learned memories for <paramref name="agent"/>, newest first.</summary>
    public Task<IReadOnlyList<LearnedMemory>> ForThreadAsync(IQuerySession session, Guid threadId, string agent, int max = 60, CancellationToken ct = default) =>
        session.Query<LearnedMemory>()
            .Where(m => m.ThreadId == threadId && m.Agent == agent && m.ReplacedBy == null)
            .OrderByDescending(m => m.At)
            .Take(max)
            .ToListAsync(ct);

    /// <summary>Loads the memories with <paramref name="ids"/> inside <paramref name="session"/> (for under-lock existence checks).</summary>
    public Task<IReadOnlyList<LearnedMemory>> LoadByIdsAsync(IQuerySession session, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0
            ? Task.FromResult<IReadOnlyList<LearnedMemory>>([])
            : session.LoadManyAsync<LearnedMemory>(ct, ids.Distinct().ToArray());

    /// <summary>
    /// Stages forgetting <paramref name="memory"/> (under the caller's thread stream lock): deletes the memory row, re-links
    /// any memory in the same thread pointing to it via <see cref="LearnedMemory.ReplacedBy"/> to <paramref name="memory"/>'s
    /// own <c>ReplacedBy</c> (<c>null</c> for head, successor for middle node), and upserts a <see cref="ForgottenSource"/>
    /// per cited message. Caller commits the session.
    /// </summary>
    public static async Task<bool> ForgetAsync(IDocumentSession session, LearnedMemory memory, DateTimeOffset now, CancellationToken ct)
    {
        var predecessors = await session.Query<LearnedMemory>()
            .Where(m => m.ThreadId == memory.ThreadId && m.ReplacedBy == memory.Id)
            .ToListAsync(ct);
        foreach (var predecessor in predecessors)
        {
            predecessor.ReplacedBy = memory.ReplacedBy;
            session.Update(predecessor);
        }

        session.Delete(memory);

        foreach (var source in memory.Sources.Distinct())
        {
            session.Store(new ForgottenSource
            {
                Id = ForgottenSource.IdFor(memory.Agent, source),
                OrgId = memory.OrgId,
                Agent = memory.Agent,
                MessageId = source,
                ThreadId = memory.ThreadId,
                At = now,
            });
        }

        return true;
    }

    /// <summary>
    /// A chat's erase: what agents learned from it, its forgotten sources and its learning claims are all deleted.
    /// </summary>
    public static void EraseThread(IDocumentSession s, Guid thread)
    {
        s.DeleteWhere<LearnedMemory>(m => m.ThreadId == thread);
        s.DeleteWhere<ForgottenSource>(f => f.ThreadId == thread);
        s.DeleteWhere<MemoryLearning>(l => l.ThreadId == thread);
    }

    public static void EraseHome(IDocumentSession s, Guid org, string home) =>
        s.DeleteWhere<LearnedMemory>(m => m.OrgId == org && m.Home == home);

    public static void EraseAboutPerson(IDocumentSession s, Guid org, Guid personId) =>
        s.DeleteWhere<LearnedMemory>(m => m.OrgId == org && m.About == personId);

    /// <summary>Counts learned memories belonging to <paramref name="personHome"/> or about <paramref name="personId"/> inside a batch query.</summary>
    public static Task<long> CountForPersonErase(
        Marten.Services.BatchQuerying.IBatchedQuery batch,
        Guid orgId,
        string personHome,
        Guid personId) =>
        batch.Query<LearnedMemory>()
            .Where(m => m.OrgId == orgId && (m.Home == personHome || m.About == personId))
            .Count();

    /// <summary>Lists all learned memories belonging to <paramref name="thread"/> for external deletion cascades before erasure.</summary>
    public static Task<IReadOnlyList<LearnedMemory>> ListForThreadEraseAsync(IQuerySession session, Guid thread, CancellationToken ct) =>
        session.Query<LearnedMemory>()
            .Where(m => m.ThreadId == thread)
            .ToListAsync(ct);

    /// <summary>Lists <see cref="LearnedMemory"/> rows in <paramref name="threadId"/> citing any message in <paramref name="messageIds"/> (for retention pruning).</summary>
    public static async Task<IReadOnlyList<LearnedMemory>> ListCitingMessagesForThreadAsync(
        IQuerySession session,
        Guid threadId,
        IReadOnlyCollection<Guid> messageIds,
        CancellationToken ct)
    {
        if (messageIds.Count == 0) return [];
        var ids = messageIds as IReadOnlySet<Guid> ?? messageIds.ToHashSet();
        var all = await session.Query<LearnedMemory>()
            .Where(m => m.ThreadId == threadId)
            .ToListAsync(ct);
        return [.. all.Where(m => m.Sources.Any(ids.Contains))];
    }

    /// <summary>Lists all learned memories in <paramref name="home"/> for external deletion cascades before room erasure.</summary>
    public static Task<IReadOnlyList<LearnedMemory>> ListForHomeEraseAsync(IQuerySession session, Guid org, string home, CancellationToken ct) =>
        session.Query<LearnedMemory>()
            .Where(m => m.OrgId == org && m.Home == home)
            .ToListAsync(ct);

    /// <summary>Lists all learned memories across any scope with <see cref="LearnedMemory.About"/> == <paramref name="personId"/> for person erasure cascades.</summary>
    public static Task<IReadOnlyList<LearnedMemory>> ListAboutPersonForEraseAsync(IQuerySession session, Guid org, Guid personId, CancellationToken ct) =>
        session.Query<LearnedMemory>()
            .Where(m => m.OrgId == org && m.About == personId)
            .ToListAsync(ct);

    /// <summary>Loads all active (non-superseded) <see cref="LearnedMemory"/> rows for an organization (for nightly reconciliation).</summary>
    public static Task<IReadOnlyList<LearnedMemory>> AllActiveForOrgAsync(IQuerySession session, Guid orgId, CancellationToken ct) =>
        session.Query<LearnedMemory>()
            .Where(m => m.OrgId == orgId && m.ReplacedBy == null)
            .OrderByDescending(m => m.At)
            .ToListAsync(ct);

    /// <summary>Marks <see cref="LearnedMemory.ReplacedBy"/> for each validated supersession pair.</summary>
    public static async Task<int> MarkReplacedAsync(
        IDocumentSession session,
        IReadOnlyList<MemorySupersession> supersessions,
        CancellationToken ct)
    {
        if (supersessions.Count == 0) return 0;
        var olderIds = supersessions.Select(s => s.OlderId).Distinct().ToArray();
        var rows = await session.LoadManyAsync<LearnedMemory>(ct, olderIds);
        var byId = rows.ToDictionary(r => r.Id);
        var updated = 0;

        foreach (var s in supersessions)
        {
            if (!byId.TryGetValue(s.OlderId, out var older) || older.ReplacedBy is not null) continue;
            older.ReplacedBy = s.NewerId;
            session.Update(older);
            updated++;
        }

        if (updated > 0)
            await session.SaveChangesAsync(ct);

        return updated;
    }

    /// <summary>Formats admitted learned memories into bullet lines within <see cref="MaxLearnedChars"/>.</summary>
    public static (IReadOnlyList<string> Lines, IReadOnlyList<LearnedMemory> Used) SelectLearnedForPrompt(
        IReadOnlyList<LearnedMemory> memories, Func<string?, string>? sanitize = null)
    {
        var clean = sanitize ?? (s => MemoryStore.Line(s ?? ""));
        var lines = new List<string>();
        var used = new List<LearnedMemory>();
        var chars = 0;
        foreach (var m in memories)
        {
            var body = clean(m.Text);
            if (body.Length == 0) continue;
            var line = $"- [{m.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}] {body}";
            var added = (lines.Count > 0 ? 1 : 0) + line.Length;
            if (chars + added > MaxLearnedChars) break;
            chars += added;
            lines.Add(line);
            used.Add(m);
        }
        return (lines, used);
    }

    /// <summary>
    /// Selects up to <see cref="MaxCardsPerPerson"/> card lines per person in deterministic order (speaker first, then
    /// audience ordered by <see cref="PersonId.Value"/>), taking 1 line per person per round within <see cref="MaxCardChars"/>.
    /// </summary>
    public static (IReadOnlyList<(string Name, IReadOnlyList<string> Lines)> Entries, IReadOnlyList<LearnedMemory> Used) SelectCardsForPrompt(
        IReadOnlyDictionary<PersonId, IReadOnlyList<LearnedMemory>> cards,
        TurnContext ctx,
        Func<PersonId, string> nameOf,
        Func<string?, string>? sanitize = null)
    {
        if (cards.Count == 0) return ([], []);
        var clean = sanitize ?? (s => MemoryStore.Line(s ?? ""));
        var ordered = new List<PersonId>(ctx.Audience.Count) { ctx.Speaker };
        ordered.AddRange(ctx.Audience.Where(p => p != ctx.Speaker).OrderBy(p => p.Value));

        var people = new List<(string Name, List<(LearnedMemory Memory, string Text)> Items)>();
        foreach (var person in ordered.Distinct())
        {
            if (!cards.TryGetValue(person, out var raw) || raw.Count == 0) continue;
            var items = new List<(LearnedMemory, string)>();
            foreach (var m in raw.Take(MaxCardsPerPerson))
            {
                var line = clean(m.Text);
                if (line.Length > 0) items.Add((m, line));
            }
            if (items.Count > 0) people.Add((clean(nameOf(person)), items));
        }
        if (people.Count == 0) return ([], []);

        var picked = new List<string>[people.Count];
        for (var i = 0; i < people.Count; i++) picked[i] = [];
        var used = new List<LearnedMemory>();
        var totalChars = 0;

        for (var round = 0; round < MaxCardsPerPerson; round++)
        {
            var addedInRound = false;
            for (var i = 0; i < people.Count; i++)
            {
                var items = people[i].Items;
                if (round >= items.Count) continue;

                var (mem, line) = items[round];
                var delta = picked[i].Count == 0
                    ? (picked.Any(p => p.Count > 0) ? 1 : 0) + people[i].Name.Length + 2 + line.Length
                    : 2 + line.Length;
                if (totalChars + delta > MaxCardChars) continue;

                totalChars += delta;
                picked[i].Add(line);
                used.Add(mem);
                addedInRound = true;
            }
            if (!addedInRound) break;
        }

        var entries = new List<(string Name, IReadOnlyList<string> Lines)>();
        for (var i = 0; i < people.Count; i++)
        {
            if (picked[i].Count > 0) entries.Add((people[i].Name, picked[i]));
        }
        return (entries, used);
    }
}
