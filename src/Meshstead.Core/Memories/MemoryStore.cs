using System.Text.RegularExpressions;
using Marten;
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

    /// <summary>The turn read something narrower than the room, so it is not kept for the whole room.</summary>
    Private,

    /// <summary>Not everyone the turn speaks to belongs to its scope any more.</summary>
    NotHere,

    /// <summary>The chat is currently off the record, so nothing is remembered.</summary>
    OffRecord,
}

/// <summary>
/// The one place memories are read and written. A turn saves, searches and recalls in one scope (<see cref="ScopeOf"/>), and uses only
/// the memories there that everyone in its audience may see, tags included (<see cref="VisibilityPolicy.UsableFor"/>), and, of a
/// person's own, those that are its agent's or that the person gave to all their agents.
/// </summary>
public sealed partial class MemoryStore(IDocumentSession session, IOrgSnapshotSource snapshots)
{
    public const int MaxChars = 500;
    public const int MaxPerScope = 300;
    public const int MaxFound = 20;
    public const int MaxInPrompt = 30;
    public const int MaxPromptChars = 4000;
    public const string OffRecordRefusal = "This chat is off the record, so nothing is remembered.";

    /// <summary>
    /// When a fact is basic: what its person would tell anyone. Worded and checked against the live model in
    /// docs/research/2026-11-30-basic-sorting-spike.md; the learner's prompt and <c>memory_save</c>'s <c>basic</c> both say it.
    /// </summary>
    public const string BasicRule =
        "Set \"basic\" to true only when the fact is about the speaker, comes only from their own words, and is the kind of thing they would happily say to anyone: their family and the people in their life, their work, where they live, likes and dislikes, hobbies, plans they have stated. Never basic: anything about someone else, opinions of others, complaints, health, money, legal or intimate matters, anything said as a secret or that they asked to keep private, or anything they might not want their family or housemates to hear. If you are unsure, set \"basic\" to false.";

    /// <summary>
    /// A turn's one scope: its speaker's own in their private chat with the agent, else the room's. Never by how many people are
    /// listening: a shared room with one person in it is still a room.
    /// </summary>
    public static Scope ScopeOf(TurnContext ctx) => JobTools.InPrivateChat(ctx) ? Scope.Person(ctx.Speaker) : Scope.Room(ctx.Room);

    /// <summary>Who may see <paramref name="memory"/>: its scope and its tags. A scope that can't be read is nobody's.</summary>
    public static Visibility VisibilityOf(Memory memory) => new(
        Scope.TryParse(memory.Scope, out var scope) ? scope : Scope.Person(new PersonId(Guid.Empty)),
        memory.Tags.ToHashSet(StringComparer.Ordinal), new HashSet<PersonId>());

    /// <summary><paramref name="text"/> as it is kept: one line, trimmed.</summary>
    public static string Line(string text) => Spaces().Replace(text, " ").Trim();

    /// <summary>
    /// Saves <paramref name="text"/> in the turn's scope. <paramref name="basic"/> is the model's word; it holds only for a person's
    /// own untagged note (their private chat), since a room's note was said in front of others and a tag guards what the turn read.
    /// </summary>
    public async Task<MemorySave> SaveAsync(TurnContext ctx, string text, bool basic, IEnumerable<string> tags, bool readPrivate, DateTimeOffset now, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(ctx.Thread.Value, ct);
        if (stream.Aggregate is not { Closed: false } thread) return MemorySave.NotHere;
        if (thread.OffRecord) return MemorySave.OffRecord;
        // Also refuse when the message that triggered this turn was off the record, even if recording resumed mid-turn.
        if (await session.LoadAsync<TurnRecord>(ctx.Turn.Value, ct) is { } turn
            && await session.LoadAsync<MessageRecord>(turn.TriggerMessageId, ct) is { OffRecord: true })
            return MemorySave.OffRecord;
        var scope = ScopeOf(ctx);
        if (readPrivate && scope.Kind != ScopeKind.Person) return MemorySave.Private;
        var line = Line(text);
        var org = await snapshots.GetAsync(ctx.Org, ct);
        // Fail closed: a room that is gone, or that the speaker left since the call was made, keeps nothing.
        if (!VisibilityPolicy.UsableFor(ctx.Audience, Visibility.Of(scope), org)) return MemorySave.NotHere;
        // Only this chat's own scope: a matching note from another room must not stand in for saving here.
        if ((await UsableAsync(session, ctx, org, ct)).Any(m => m.Scope == scope.ToString() && string.Equals(m.Text, line, StringComparison.OrdinalIgnoreCase))) return MemorySave.Same;
        var key = scope.ToString();
        if (await session.Query<Memory>().CountAsync(m => m.OrgId == ctx.Org.Value && m.Scope == key, ct) >= MaxPerScope) return MemorySave.Full;
        List<string> kept = [.. tags.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        session.Insert(new Memory
        {
            Id = Guid.NewGuid(), OrgId = ctx.Org.Value, Scope = key, Text = line, SavedBy = ctx.Speaker.Value, Agent = ctx.Agent.Value, At = KnownQuery.Micro(now),
            Tags = kept,
            Basic = basic && scope.Kind == ScopeKind.Person && !kept.Any(), ThreadId = ctx.Thread.Value,
        });
        await session.SaveChangesAsync(ct);
        return MemorySave.Saved;
    }

    /// <summary>The turn's memories that hold every word of <paramref name="query"/> (any case), newest first; all of them for no words.</summary>
    public async Task<IReadOnlyList<Memory>> SearchAsync(TurnContext ctx, string query, CancellationToken ct) =>
        await SearchAsync(ctx, query, await snapshots.GetAsync(ctx.Org, ct), ct);

    /// <summary>The same, against <paramref name="org"/>, so a caller reading learned memories too uses one snapshot for both.</summary>
    public async Task<IReadOnlyList<Memory>> SearchAsync(TurnContext ctx, string query, OrgSnapshot org, CancellationToken ct)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var usable = await UsableAsync(session, ctx, org, ct, withBasic: true);
        return [.. usable.Where(m => words.All(w => m.Text.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(MaxFound)];
    }

    /// <summary>Deletes one of the turn's memories; false when it has none of that id.</summary>
    public async Task<bool> ForgetAsync(TurnContext ctx, Guid id, CancellationToken ct)
    {
        var usable = await UsableAsync(session, ctx, await snapshots.GetAsync(ctx.Org, ct), ct);
        if (usable.FirstOrDefault(m => m.Id == id) is not { } memory) return false;
        session.Delete(memory);
        await session.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>What a turn's prompt shows: the newest, within <see cref="MaxInPrompt"/> and <see cref="MaxPromptChars"/>.</summary>
    public static async Task<IReadOnlyList<Memory>> ForPromptAsync(IQuerySession query, TurnContext ctx, OrgSnapshot org, CancellationToken ct)
    {
        var shown = new List<Memory>();
        var chars = 0;
        foreach (var memory in (await UsableAsync(query, ctx, org, ct, withBasic: true)).Take(MaxInPrompt))
        {
            if ((chars += memory.Text.Length) > MaxPromptChars) break;
            shown.Add(memory);
        }
        return shown;
    }

    /// <summary>A person's own memories that they may see, newest first.</summary>
    public async Task<IReadOnlyList<Memory>> ListForAsync(OrgId org, PersonId person, CancellationToken ct)
    {
        var snapshot = await snapshots.GetAsync(org, ct);
        var key = Scope.Person(person).ToString();
        var all = await session.Query<Memory>().Where(m => m.OrgId == org.Value && m.Scope == key).OrderByDescending(m => m.At).ToListAsync(ct);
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
        return [.. rows.Where(m => VisibilityPolicy.CanSee(person, VisibilityOf(m), snapshot))];
    }

    /// <summary>
    /// Whether <paramref name="person"/> may mark <paramref name="note"/> basic or private: their own (<c>person:</c>) note, untagged. A tag
    /// is what the saving turn read under a tag rule, which a room's other people may not pass: such a note is never basic.
    /// </summary>
    public static bool IsMarkableBy(Memory note, PersonId person) => note.Scope == Scope.Person(person).ToString() && note.Tags.Count == 0;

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

    /// <summary>
    /// The turn's notes, newest first. With <paramref name="withBasic"/> (what a turn is given and finds), a shared room also has the basic
    /// notes of the people present (<see cref="IsBasicFor"/>); without it (forgetting, and the same-words check), only what everyone it
    /// speaks to may see, so a room turn can't forget someone's basic note.
    /// </summary>
    private static async Task<IReadOnlyList<Memory>> UsableAsync(IQuerySession query, TurnContext ctx, OrgSnapshot org, CancellationToken ct, bool withBasic = false)
    {
        var scope = ScopeOf(ctx);
        var key = scope.ToString();
        // A shared room also reads the rooms whose people include all of its own (LearnedStore.HomesFor); a private chat, its one scope.
        string[] homes = org.MemoryReachEveryone ? [.. LearnedStore.AllHomes(org)]
            : JobTools.InPrivateChat(ctx) ? [key] : [.. LearnedStore.HomesFor(ctx, org)];
        string[] basic = withBasic ? [.. LearnedStore.BasicPeople(ctx, org).Select(p => Scope.Person(p).ToString())] : [];
        string[] keys = [.. homes, .. basic];
        var all = await query.Query<Memory>().Where(m => m.OrgId == ctx.Org.Value && m.Scope.IsOneOf(keys)).OrderByDescending(m => m.At).ToListAsync(ct);
        // Under "Everyone here" only a note's tags still narrow it: its scope no longer does. A present person's home read only for their
        // basic notes admits nothing else of theirs.
        return [.. all.Where(m => (homes.Contains(m.Scope) && (m.Scope == key ? IsAgents(m, scope, ctx.Agent) : m.Agent == ctx.Agent.Value)
            && VisibilityPolicy.UsableFor(ctx.Audience, org.MemoryReachEveryone ? VisibilityOf(m) with { Scope = Scope.Org(ctx.Org) } : VisibilityOf(m), org))
            || (withBasic && IsBasicFor(m, ctx, org)))];
    }

    /// <summary>
    /// Whether <paramref name="note"/> is the basic note of a person present that this turn's agent saved, and that person may see it:
    /// used in a shared room without narrowing the reply (<see cref="LearnedStore.BasicPeople"/>).
    /// </summary>
    public static bool IsBasicFor(Memory note, TurnContext ctx, OrgSnapshot org) =>
        note.Basic && note.Tags.Count == 0 && note.Agent == ctx.Agent.Value
        && LearnedStore.BasicPeople(ctx, org).Any(p => note.Scope == Scope.Person(p).ToString() && VisibilityPolicy.CanSee(p, VisibilityOf(note), org));

    private static bool IsAgents(Memory memory, Scope scope, AgentId agent) =>
        scope.Kind != ScopeKind.Person || memory.AllAgents || memory.Agent == agent.Value;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
