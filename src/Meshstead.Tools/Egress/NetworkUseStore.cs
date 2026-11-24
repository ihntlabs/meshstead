using Marten;
using Meshstead.Orgs;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// What <see cref="NetworkUseStore.ListAsync"/> found: the rows a person may read, newest first (at most
/// <see cref="NetworkUseStore.PageSize"/>), and whether more visible rows exist beyond them.
/// </summary>
public sealed record NetworkUsePage(IReadOnlyList<NetworkUse> Rows, bool Capped);

/// <summary>
/// The one place <see cref="NetworkUse"/> is written and read: a command's record, with the label of its
/// result, inserted once; the page of rows a person may read; and the prune of what is older than <see cref="Retention"/>. A singleton: it opens its own sessions, and
/// holds the time of the last prune, so that the prune runs at most once an hour in this process (the one core process holds the
/// windows, egress Decided 17; the delete is idempotent in any case).
/// </summary>
public sealed class NetworkUseStore(IDocumentStore store, TimeProvider clock, ILogger<NetworkUseStore> logger)
{
    /// <summary>How long a row is kept, counted from <see cref="NetworkUse.ClosedAt"/>.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private DateTimeOffset? _pruned;

    /// <summary>
    /// Inserts one row for <paramref name="record"/>, which the caller has found not empty, labelled <paramref name="label"/>: the
    /// visibility the command's own result was given, read after the sandbox call. Then the prune, in a session of its own.
    /// Never throws, whatever the database says: a failure is logged with its type only, and the command's result is unchanged.
    /// </summary>
    public async Task AddAsync(TurnContext ctx, EgressRecord record, Visibility label, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        try
        {
            await using var session = store.LightweightSession();
            session.Insert(Of(ctx, record, label, now));
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e)
        {
            logger.LogWarning("The network use of turn {TurnId} could not be recorded ({Failure})", ctx.Turn.Value, e.GetType().Name);
            return;
        }
        await PruneAsync(now, ct);
    }

    /// <summary>How many visible rows one page holds.</summary>
    public const int PageSize = 200;

    /// <summary>How many rows one read of the database brings in; <see cref="ListAsync"/> reads batches until a page is full.</summary>
    internal const int BatchSize = 100;

    /// <summary>
    /// The page of network use <paramref name="viewer"/> may read, newest first, against <paramref name="org"/> as it is now: the only
    /// reader of <see cref="NetworkUse"/>. The query holds the org, the last <see cref="Retention"/> (so "kept 30 days" is true when
    /// nobody writes and no prune has run) and the scope arm: rows whose scope is the viewer's own person scope, or a room the viewer is in
    /// now, and no tag the viewer's rules hide (<see cref="ListQuery"/>). Then each row passes <see cref="VisibilityPolicy.CanSee"/> on the label it was written with, which adds the tags: that is the
    /// floor, the arm only narrows what is read. Rows are read in batches until <see cref="PageSize"/> visible rows are held and one more
    /// visible row proves there are more; rows that are not visible shorten no page and set no <see cref="NetworkUsePage.Capped"/>
    /// (invariant 7: no one is told that something was left out). No admin arm: an admin reads what they would as a member.
    /// <para>
    /// A person-scoped row made in a shared room by a one-person audience belongs to that person, so it stays readable to them after they
    /// leave the room, and after the room is deleted until the chat's sweep or the prune removes it. Rows up to the time the read began
    /// only, so a command that ends while a page is being read cannot shift a batch and repeat a row.
    /// </para>
    /// </summary>
    public async Task<NetworkUsePage> ListAsync(PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await ListAsync(session, viewer, org, ct);
    }

    /// <summary>As <see cref="ListAsync(PersonId, OrgSnapshot, CancellationToken)"/>, on the session given (a test counts its round trips).</summary>
    internal async Task<NetworkUsePage> ListAsync(IQuerySession session, PersonId viewer, OrgSnapshot org, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var since = now - Retention;
        var scopes = new List<string> { Scope.Person(viewer).ToString() };
        scopes.AddRange(org.RoomMembers.Where(r => r.Value.Contains(viewer)).Select(r => Scope.Room(r.Key).ToString()));
        // The tags whose rule leaves this viewer out: rows carrying one are never read (CanSee would drop them, so this only spares the
        // read, and a viewer whose rooms hold many rows tagged against them is not walked through all of them, 100 at a time).
        var hidden = org.TagRules.Where(r => !r.VisibleOnlyTo.Contains(viewer)).Select(r => r.Tag).Distinct(StringComparer.Ordinal).ToList();

        var visible = new List<NetworkUse>();
        for (var skip = 0; visible.Count <= PageSize; skip += BatchSize)
        {
            var batch = await ListQuery(session, org.Id.Value, since, now, scopes, hidden, skip).ToListAsync(ct);
            visible.AddRange(batch.Where(n => CanSee(viewer, n, org)));
            if (batch.Count < BatchSize) break;
        }
        return new NetworkUsePage([.. visible.Take(PageSize)], Capped: visible.Count > PageSize);
    }

    /// <summary>
    /// One batch of the list's read: the org, the last <see cref="Retention"/> up to <paramref name="now"/>, the scope arm, and (when
    /// there are any) not carrying a tag in <paramref name="hiddenTags"/>, newest first from <paramref name="skip"/>. Shared with the index
    /// test, so the query planned is the query run. A tag in a different case slips past the SQL and
    /// <see cref="VisibilityPolicy.CanSee"/> drops it: the floor does not depend on this query.
    /// </summary>
    internal static IQueryable<NetworkUse> ListQuery(IQuerySession session, Guid org, DateTimeOffset since, DateTimeOffset now,
        IReadOnlyCollection<string> scopes, IReadOnlyCollection<string> hiddenTags, int skip)
    {
        var scopeList = scopes.ToArray();
        var hidden = hiddenTags.ToArray();
        var rows = session.Query<NetworkUse>()
            .Where(n => n.OrgId == org && n.ClosedAt >= since && n.ClosedAt <= now && scopeList.Contains(n.Scope));
        if (hidden.Length > 0) rows = rows.Where(n => !n.Tags.Any(t => hidden.Contains(t)));
        return rows.OrderByDescending(n => n.ClosedAt).ThenBy(n => n.Id).Skip(skip).Take(BatchSize);
    }

    /// <summary>Whether <paramref name="viewer"/> may read the row: its own label (scope and tags) through the one visibility rule. A scope that cannot be read is no one's.</summary>
    private static bool CanSee(PersonId viewer, NetworkUse row, OrgSnapshot org) =>
        Scope.TryParse(row.Scope, out var scope)
        && VisibilityPolicy.CanSee(viewer, new Visibility(scope, row.Tags.ToHashSet(StringComparer.Ordinal), new HashSet<PersonId>()), org);

    /// <summary>
    /// The row for a command: the record as it is, its host as the record keeps it (a name carrying a key is null, on the row's verdict
    /// as well as on a missing host: <see cref="EgressRow.HostHidden"/>), and the label's scope and tags. Built, not stored.
    /// </summary>
    internal static NetworkUse Of(TurnContext ctx, EgressRecord record, Visibility label, DateTimeOffset closedAt) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = ctx.Org.Value,
        RoomId = ctx.Room.Value,
        ThreadId = ctx.Thread.Value,
        Agent = ctx.Agent.Value,
        ClosedAt = closedAt,
        Scope = label.Scope.ToString(),
        Tags = [.. label.Tags.Order(StringComparer.Ordinal)],
        Allowed = record.Allowed,
        Refused = record.Refused,
        Up = record.Up,
        Down = record.Down,
        More = record.More,
        GitUses = [.. record.GitUses],
        MoreGitUses = record.MoreGitUses,
        Rows =
        [
            .. record.Rows.Select(r => new NetworkUseRow
            {
                Host = r.HostHidden ? null : r.Host,
                Port = r.Port,
                Refusal = r.Verdict.Refused?.ToString(),
                Figure = r.Verdict.Refused is null ? null : r.Verdict.Figure,
                Count = r.Count,
                Up = r.Up,
                Down = r.Down,
                Cut = r.Cut?.ToString(),
            }),
        ],
    };

    /// <summary>
    /// Deletes every row of the install whose window closed more than <see cref="Retention"/> ago, at most once an hour, in a session of its
    /// own. It is awaited, so once an hour one command waits for it inside its <c>finally</c> (an indexed range delete, bounded by the
    /// database's command timeout; not fire-and-forget, so the command's scope outlives it). A failure is logged by type and swallowed
    /// (an hour on, the next row tries again).
    /// </summary>
    private async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_pruned is { } last && now - last < PruneEvery) return;
            _pruned = now;
        }
        var cutoff = now - Retention;
        try
        {
            await using var session = store.LightweightSession();
            session.DeleteWhere<NetworkUse>(n => n.ClosedAt < cutoff);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e)
        {
            logger.LogWarning("Old network use could not be pruned ({Failure})", e.GetType().Name);
        }
    }
}
