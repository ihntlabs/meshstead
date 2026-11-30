using System.Globalization;
using Marten;
using Marten.Patching;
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

    /// <summary>Homes searched for <paramref name="ctx"/>: the speaker's private home plus their current shared rooms in a private chat; the room's home only in a shared room.</summary>
    public static IReadOnlyList<string> HomesFor(TurnContext ctx, OrgSnapshot org) =>
        HomesFor(JobTools.InPrivateChat(ctx), ctx.Speaker, ctx.Room, org);

    private static IReadOnlyList<string> HomesFor(bool inPrivateChat, PersonId speaker, RoomId room, OrgSnapshot org)
    {
        if (org.MemoryReachEveryone) return AllHomes(org);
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

    /// <summary>Every home of the org: each person's own and each room's (memory reach "Everyone here").</summary>
    public static IReadOnlyList<string> AllHomes(OrgSnapshot org) =>
        [.. org.People.Keys.Select(p => Scope.Person(p).ToString()).Concat(org.RoomMembers.Keys.Select(r => Scope.Room(r).ToString()))
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// Whether using a memory from <paramref name="home"/> narrows what the turn makes (never under "Everyone here"): in a private chat, as before (anything not
    /// its own); in a shared room, only a person's own (another room whose people include all of these does not).
    /// </summary>
    /// <summary>
    /// The same for a learned memory: a deleted chat's keeps its audience under either reach, so one from a person's own narrows. A basic
    /// one of a person present does not: it is theirs to have said anywhere they are.
    /// </summary>
    public static bool Narrows(LearnedMemory m, TurnContext ctx, OrgSnapshot org) =>
        !IsBasicFor(m, ctx, org) && Narrows(m.Home, ctx, org.MemoryReachEveryone && m.KnownTo is null);

    public static bool Narrows(string home, TurnContext ctx, bool everyone = false) =>
        everyone ? false
        : JobTools.InPrivateChat(ctx)
            ? TurnOutputs.IsPrivate(home, ctx)
            : Scope.TryParse(home, out var s) ? s.Kind == ScopeKind.Person : true;

    /// <summary>
    /// The people whose basic memories a turn may use: under "Where it was said", in a shared room, those it speaks to who are in the room
    /// as this step's snapshot has it. Nobody in a private chat, so a person's basic memory never reaches someone else's.
    /// </summary>
    public static IReadOnlySet<PersonId> BasicPeople(TurnContext ctx, OrgSnapshot org) =>
        org.MemoryReachEveryone || JobTools.InPrivateChat(ctx) || org.PrivateRooms?.Contains(ctx.Room) == true
            || !org.RoomMembers.TryGetValue(ctx.Room, out var here)
            ? new HashSet<PersonId>()
            : ctx.Audience.Where(here.Contains).ToHashSet();

    /// <summary>Whether <paramref name="m"/> is a basic memory of someone this turn may use one of (<see cref="BasicPeople"/>).</summary>
    public static bool IsBasicFor(LearnedMemory m, TurnContext ctx, OrgSnapshot org) =>
        m.Basic && m.KnownTo is null && m.ReplacedBy is null && m.Agent == ctx.Agent.Value
        && BasicPeople(ctx, org).Any(p => m.Home == Scope.Person(p).ToString());

    /// <summary>The homes of <see cref="BasicPeople"/>, for the candidate queries' basic clause.</summary>
    private static string[] BasicHomes(TurnContext ctx, OrgSnapshot org) =>
        [.. BasicPeople(ctx, org).Select(p => Scope.Person(p).ToString()).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Which rows a turn's queries consider: its homes, a deleted chat's kept for all of its audience, and the basic ones of the people
    /// present (never a kept one, nor one replaced: a newer fact, even a private one, ends its following them). Parameters: homes, <see cref="FrozenFor"/>, <see cref="BasicHomes"/>. Each is still admitted by <see cref="AdmitAsync"/>.
    /// </summary>
    private const string Candidates =
        "(data->>'Home' = any(?) or data->'KnownTo' @> ?::jsonb or (data->>'Basic' = 'true' and data->>'KnownTo' is null and data->>'ReplacedBy' is null and data->>'Home' = any(?)))";

    /// <summary>
    /// What of <paramref name="rows"/> a turn may use, in their order: first what everyone it speaks to may read (<see cref="UsableAsync"/>);
    /// then, of the rest, each basic memory of a person present whose every source that person may read now.
    /// </summary>
    private async Task<IReadOnlyList<LearnedMemory>> AdmitAsync(TurnContext ctx, OrgSnapshot org, IReadOnlyList<LearnedMemory> rows, CancellationToken ct)
    {
        var usable = await UsableAsync(ctx.Audience, org, rows, ct);
        var people = BasicPeople(ctx, org);
        if (people.Count == 0) return usable;
        var admitted = usable.Select(m => m.Id).ToHashSet();
        var added = false;
        foreach (var person in people.OrderBy(p => p.Value))
        {
            var home = Scope.Person(person).ToString();
            var theirs = rows.Where(m => !admitted.Contains(m.Id) && m.Basic && m.KnownTo is null && m.ReplacedBy is null && m.Home == home
                && m.Agent == ctx.Agent.Value && m.Sources.Count > 0).ToList();
            if (theirs.Count == 0) continue;
            var visible = (await reader.ReadByIdsAsync([.. theirs.SelectMany(m => m.Sources).Distinct()], new HashSet<PersonId> { person }, org, ct))
                .Select(m => m.Id).ToHashSet();
            foreach (var m in theirs.Where(m => m.Sources.All(visible.Contains)))
                added |= admitted.Add(m.Id);
        }
        return added ? [.. rows.Where(m => admitted.Contains(m.Id))] : usable;
    }

    private static IReadOnlyList<string> PersonHomes(PersonId person, OrgSnapshot org) =>
        HomesFor(inPrivateChat: true, person, default, org);

    /// <summary>
    /// Filters <paramref name="memories"/> down to those with at least one source whose entire <see cref="LearnedMemory.Sources"/>
    /// list is currently readable by every person in <paramref name="audience"/>. Preserves input order.
    /// </summary>
    public async Task<IReadOnlyList<LearnedMemory>> UsableAsync(IReadOnlySet<PersonId> audience, OrgSnapshot org,
        IReadOnlyList<LearnedMemory> memories, CancellationToken ct)
    {
        if (audience.Count == 0 || memories.Count == 0) return [];
        // A deleted chat's memories have no sources to read: they are the people's who could read them then, under either reach.
        var frozen = memories.Where(m => m.KnownTo is { } known && audience.All(p => known.Contains(p.Value))).ToList();
        if (frozen.Count > 0)
        {
            var live = await UsableAsync(audience, org, [.. memories.Where(m => m.KnownTo is null)], ct);
            var admitted = frozen.Concat(live).Select(m => m.Id).ToHashSet();
            return [.. memories.Where(m => admitted.Contains(m.Id))];
        }
        memories = [.. memories.Where(m => m.KnownTo is null)];
        if (memories.Count == 0) return [];
        var withSources = memories.Where(m => m.Sources.Count > 0).ToList();
        if (withSources.Count == 0) return [];
        if (org.MemoryReachEveryone) return await WithSourcesThatExistAsync(withSources, org, ct);

        var allIds = withSources.SelectMany(m => m.Sources).Distinct().ToArray();
        var visible = (await reader.ReadByIdsAsync(allIds, audience, org, ct)).Select(m => m.Id).ToHashSet();
        return [.. withSources.Where(m => m.Sources.All(visible.Contains))];
    }

    /// <summary>
    /// Searches and recalls usable, non-superseded learned memories for <paramref name="ctx"/> (plus optional per-person
    /// cards when <paramref name="includeCards"/> is true). Never uses a full-text index; gates non-empty queries on
    /// English <c>ts_rank_cd &gt; 0</c> OR matching <paramref name="embeddingKey"/> cosine <c>&gt;= 0.25</c>.
    /// Set <paramref name="matchAnyTerm"/> for conversational triggers so non-stopword terms match via <c>OR</c> instead of requiring every word.
    /// </summary>
    public async Task<Recalled> RecallAsync(TurnContext ctx, OrgSnapshot org, string query, float[]? vector,
        string? embeddingKey, CancellationToken ct, bool includeCards = true, bool matchAnyTerm = false)
    {
        var homes = HomesFor(ctx, org).ToArray();
        var emptyCards = new Dictionary<PersonId, IReadOnlyList<LearnedMemory>>();
        if (homes.Length == 0 || ctx.Audience.Count == 0) return new Recalled([], emptyCards);

        var ftsQuery = matchAnyTerm ? BuildOrQuery(query ?? "") : (query ?? "");
        var hasVector = vector is { Length: > 0 } && !string.IsNullOrWhiteSpace(embeddingKey);
        // When an ambient trigger has only @mentions/punctuation (empty FTS query) and no vector, skip FTS rather than falling back to unfiltered recency.
        if (matchAnyTerm && !string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(ftsQuery) && !hasVector)
        {
            var onlyCards = includeCards ? await RecallCardsAsync(ctx, org, homes, ct) : emptyCards;
            return new Recalled([], onlyCards);
        }

        var recalled = await SearchCandidatesAsync(ctx, org, homes, ftsQuery, vector, embeddingKey, ct);
        if (!includeCards) return new Recalled(recalled, emptyCards);

        var cards = await RecallCardsAsync(ctx, org, homes, ct);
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

    /// <summary>The turn's audience as a JSON array, for <c>KnownTo @&gt;</c>: a deleted chat's memory is a candidate wherever all of them knew it.</summary>
    private static string FrozenFor(TurnContext ctx) => System.Text.Json.JsonSerializer.Serialize(ctx.Audience.Select(p => p.Value).Order());

    private string Table => $"{q.DocumentStore.Options.DatabaseSchemaName}.mt_doc_learnedmemory";

    private async Task<IReadOnlyList<LearnedMemory>> SearchCandidatesAsync(TurnContext ctx, OrgSnapshot org, string[] homes,
        string query, float[]? vector, string? embeddingKey, CancellationToken ct)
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
                      and {Candidates}
                    order by (data->>'At')::timestamptz desc, id
                    limit ? offset ?
                    """;
                page = await q.QueryAsync<LearnedMemory>(sql, ct, ctx.Org.Value, ctx.Agent.Value, homes, FrozenFor(ctx), BasicHomes(ctx, org), PageSize, offset);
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
                        and {Candidates}
                    ) s
                    where (s.fts_rank > 0 or s.cosine >= ?)
                    order by (s.cosine + 0.6 * least(1.0, 10.0 * s.fts_rank) + 0.2 * exp(-s.age_days / 180.0)) desc,
                             (s.data->>'At')::timestamptz desc, s.id
                    limit ? offset ?
                    """;
                page = await q.QueryAsync<LearnedMemory>(sql, ct,
                    query, embeddingKey!, vectorLiteral!, clock.GetUtcNow(), ctx.Org.Value, ctx.Agent.Value, homes, FrozenFor(ctx), BasicHomes(ctx, org), MinVectorCosine, PageSize, offset);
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
                        and {Candidates}
                    ) s
                    where s.fts_rank > 0
                    order by (0.6 * least(1.0, 10.0 * s.fts_rank) + 0.2 * exp(-s.age_days / 180.0)) desc,
                             (s.data->>'At')::timestamptz desc, s.id
                    limit ? offset ?
                    """;
                page = await q.QueryAsync<LearnedMemory>(sql, ct,
                    query, clock.GetUtcNow(), ctx.Org.Value, ctx.Agent.Value, homes, FrozenFor(ctx), BasicHomes(ctx, org), PageSize, offset);
            }

            if (page.Count == 0) break;

            var usable = await AdmitAsync(ctx, org, page, ct);
            var active = await SuppressReplacedAsync(q, usable, rows => AdmitAsync(ctx, org, rows, ct), ct);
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
        TurnContext ctx, OrgSnapshot org, string[] homes, CancellationToken ct)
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
                      and {Candidates}
                      and data->>'About' is not null
                      and CAST(data->>'About' as uuid) = any(?)
                      and ((data->>'At')::timestamptz < ?::timestamptz or ((data->>'At')::timestamptz = ?::timestamptz and id > ?))
                    order by (data->>'At')::timestamptz desc, id asc
                    limit ?
                    """, ct, ctx.Org.Value, ctx.Agent.Value, homes, FrozenFor(ctx), BasicHomes(ctx, org), pendingGuids, cursor, cursor, id, PageSize);
            }
            else
            {
                page = await q.QueryAsync<LearnedMemory>($"""
                    select data - 'Embedding' from {table}
                    where CAST(data->>'OrgId' as uuid) = ?
                      and data->>'Agent' = ?
                      and {Candidates}
                      and data->>'About' is not null
                      and CAST(data->>'About' as uuid) = any(?)
                    order by (data->>'At')::timestamptz desc, id asc
                    limit ?
                    """, ct, ctx.Org.Value, ctx.Agent.Value, homes, FrozenFor(ctx), BasicHomes(ctx, org), pendingGuids, PageSize);
            }

            if (page.Count == 0) break;

            var remaining = page.Where(m => m.About is { } a && buckets.TryGetValue(new PersonId(a), out var list) && list.Count < MaxCardsPerPerson).ToList();
            if (remaining.Count > 0)
            {
                var usable = await AdmitAsync(ctx, org, remaining, ct);
                var active = await SuppressReplacedAsync(q, usable, rows => AdmitAsync(ctx, org, rows, ct), ct);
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
            .Where(m => m.OrgId == org.Value && (m.Home.IsOneOf(homes) || (m.KnownTo != null && m.KnownTo.Contains(person.Value))))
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
        var everywhere = string.IsNullOrWhiteSpace(known.From);
        string[] homes = everywhere ? [.. PersonHomes(person, snapshot)]
            : known.From == "private" ? [Scope.Person(person).ToString()] : [known.From!];
        IReadOnlySet<PersonId> viewer = new HashSet<PersonId> { person };
        var found = new List<LearnedMemory>(known.Take);
        // Batch after batch by position (the last row's time and id), so a row deleted meanwhile shifts nothing.
        for (var batch = known; found.Count < known.Take;)
        {
            var (filters, args) = batch.Filters();
            // A deleted chat's memory (KnownTo) is listed for those it was kept for, when no place is asked for.
            var sql = "select data from " + Table + " where CAST(data->>'OrgId' as uuid) = ? and (data->>'Home' = any(?)"
                + (everywhere ? " or data->'KnownTo' @> ?::jsonb" : "") + ")" + filters
                + " order by (data->>'At')::timestamptz desc, id desc limit ?";
            List<object> values = [org.Value, homes];
            if (everywhere) values.Add(System.Text.Json.JsonSerializer.Serialize(new[] { person.Value }));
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
        if (!homes.Contains(memory.Home, StringComparer.Ordinal) && memory.KnownTo?.Contains(person.Value) != true) return null;
        return (await UsableAsync(new HashSet<PersonId> { person }, snapshot, [memory], ct)).FirstOrDefault();
    }

    /// <summary>Finds one learned memory by id in <paramref name="session"/> if this turn's agent and audience may currently use it.</summary>
    public async Task<LearnedMemory?> FindUsableForTurnAsync(IQuerySession session, TurnContext ctx, OrgSnapshot org, Guid id, CancellationToken ct)
    {
        var memory = await session.LoadAsync<LearnedMemory>(id, ct);
        if (memory is null || memory.OrgId != ctx.Org.Value || memory.Agent != ctx.Agent.Value) return null;
        if (memory.KnownTo is null && !HomesFor(ctx, org).Contains(memory.Home, StringComparer.Ordinal)) return null;
        return (await UsableAsync(ctx.Audience, org, [memory], ct)).FirstOrDefault();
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

    /// <summary>
    /// Whether <paramref name="person"/> may mark <paramref name="m"/> basic or private: a fact about them, from their own private chat,
    /// whose chat still exists. Memory reach is the caller's to check (only "Where it was said" has basic memories).
    /// </summary>
    public static bool IsMarkableBy(LearnedMemory m, PersonId person) =>
        m.Home == Scope.Person(person).ToString() && m.About == person.Value && m.KnownTo is null;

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

        // A deleted chat's memory has no chat left to learn from again: nothing to remember not to.
        foreach (var source in memory.KnownTo is null ? memory.Sources.Distinct() : [])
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
    /// A chat's erase: what agents learned from it is deleted, or, with <paramref name="keepFor"/>, kept for those people alone
    /// (<see cref="LearnedMemory.KnownTo"/>, set once). Its forgotten sources and learning claims go either way.
    /// </summary>
    public static void EraseThread(IDocumentSession s, Guid thread, IReadOnlyList<Guid>? keepFor = null)
    {
        if (keepFor is null) s.DeleteWhere<LearnedMemory>(m => m.ThreadId == thread);
        else s.Patch<LearnedMemory>(m => m.ThreadId == thread && m.KnownTo == null).Set(m => m.KnownTo, [.. keepFor]);
        s.DeleteWhere<ForgottenSource>(f => f.ThreadId == thread);
        s.DeleteWhere<MemoryLearning>(l => l.ThreadId == thread);
    }

    public static void EraseHome(IDocumentSession s, Guid org, string home, IReadOnlyList<Guid>? keepFor = null)
    {
        if (keepFor is null) s.DeleteWhere<LearnedMemory>(m => m.OrgId == org && m.Home == home);
        else s.Patch<LearnedMemory>(m => m.OrgId == org && m.Home == home && m.KnownTo == null).Set(m => m.KnownTo, [.. keepFor]);
    }

    /// <summary>
    /// Under memory reach "Everyone here": the memories every source of which still exists in an open chat and is plain (read through
    /// the one read path, <see cref="IConversationReader.ReadPlainByIdsAsync"/>).
    /// </summary>
    private async Task<IReadOnlyList<LearnedMemory>> WithSourcesThatExistAsync(IReadOnlyList<LearnedMemory> memories, OrgSnapshot org, CancellationToken ct)
    {
        var existing = (await reader.ReadPlainByIdsAsync([.. memories.SelectMany(m => m.Sources)], org, ct)).Select(m => m.Id).ToHashSet();
        return [.. memories.Where(m => m.Sources.All(existing.Contains))];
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
