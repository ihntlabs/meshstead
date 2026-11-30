using System.Globalization;
using System.Text;
using Marten;
using Meshstead.Memories;
using Meshstead.Orgs;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>
/// One thing agents know: a pinned note (<c>note</c>) or a learned fact (<c>learned</c>, with where it came from). <see cref="Basic"/>:
/// null when the caller may not flip it (<c>PUT /api/me/known/{id}/basic</c>), else whether it is shared in their rooms.
/// </summary>
public sealed record KnownView(string Kind, Guid Id, string Text, string Agent, bool AllAgents, DateTimeOffset At, LearnedFromView? From, bool? Basic = null);

/// <summary>A page of <see cref="KnownView"/>, newest first; <see cref="Next"/> asks for the next one, null at the end.</summary>
public sealed record KnownPage(IReadOnlyList<KnownView> Items, string? Next);

public static class ListMyKnownEndpoint
{
    public const int PageSize = 50;

    /// <summary>
    /// What agents know that the caller may see: their own notes and what agents learned, together, 50 at a time, newest first.
    /// <paramref name="q"/> searches (words, or text a row contains), <paramref name="agent"/> and <paramref name="from"/>
    /// (<c>private</c> or <c>room:{id}</c>) filter, and <paramref name="after"/> is the previous page's <see cref="KnownPage.Next"/>.
    /// Each source is read one page past the cut so the merge is exact.
    /// </summary>
    [NonTransactional]
    [WolverineGet("/api/me/known")]
    public static async Task<KnownPage> Get([NotBody] Person caller, MemoryStore notes, LearnedStore learned, IQuerySession session,
        IOrgSnapshotSource snapshots, CancellationToken ct, string? q = null, string? agent = null, string? from = null, string? after = null)
    {
        var (beforeAt, beforeId) = Cursor(after);
        var query = new KnownQuery(q is { Length: > 200 } ? q[..200] : q, agent, from, beforeAt, beforeId, PageSize + 1);
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);

        // Basic memories are "Where it was said"'s alone: under "Everyone here" there is nothing to flip.
        var marks = !(await snapshots.GetAsync(org, ct)).MemoryReachEveryone;
        var noteViews = (await notes.ListForAsync(org, person, query, ct))
            .Select(m => new KnownView("note", m.Id, m.Text, m.Agent, m.AllAgents, m.At, null,
                marks && MemoryStore.IsMarkableBy(m, person) ? m.Basic : null));
        var facts = await learned.ListForAsync(org, person, query, ct);
        var markable = facts.Where(m => marks && LearnedStore.IsMarkableBy(m, person)).ToDictionary(m => m.Id, m => m.Basic);
        var learnedViews = (await ListMyLearnedEndpoint.ViewsAsync(facts, session, caller.Id, ct))
            .Select(m => new KnownView("learned", m.Id, m.Text, m.Agent, false, m.At, m.From, markable.TryGetValue(m.Id, out var basic) ? basic : null));

        // Ties by the id as Postgres orders a uuid (its text, ordinal), so the merge agrees with each store's cursor.
        var merged = noteViews.Concat(learnedViews).OrderByDescending(v => KnownQuery.Micro(v.At)).ThenByDescending(v => v.Id.ToString(), StringComparer.Ordinal).ToList();
        var page = merged.Take(PageSize).ToList();
        return new KnownPage(page, merged.Count > PageSize ? CursorOf(page[^1]) : null);
    }

    private static string CursorOf(KnownView last) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{KnownQuery.Micro(last.At):O}|{last.Id}"));

    /// <summary>A cursor this endpoint made; anything else reads as the first page.</summary>
    private static (DateTimeOffset?, Guid?) Cursor(string? after)
    {
        if (string.IsNullOrWhiteSpace(after)) return (null, null);
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(after)).Split('|');
            return parts.Length == 2
                   && DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                   && Guid.TryParse(parts[1], out var id)
                ? (at, id) : (null, null);
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }
}
