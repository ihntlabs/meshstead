using Marten;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools;

/// <summary>
/// The one place <see cref="NetworkUse"/> is written (and, when its read lands, read): a command's record, with the label of its
/// result, inserted once; and the prune of what is older than <see cref="Retention"/>. A singleton: it opens its own sessions, and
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
