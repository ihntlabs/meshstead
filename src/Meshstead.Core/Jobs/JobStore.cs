using Marten;
using Marten.Services.BatchQuerying;

namespace Meshstead.Jobs;

/// <summary>
/// The one place <see cref="Job"/> is read (<c>ReadPathTests</c> holds it to that). A job is a person's own: it is found by its owner
/// in its org, and anything else reads as "no such job", so another person's job and a missing one are never told apart. What is
/// due leaves out every org whose jobs are paused, in the query itself.
/// </summary>
public static class JobStore
{
    /// <summary>
    /// The job by id, with no owner or org check. For the tick, a run and its end, which act for the job's owner already and
    /// find it by an id they hold. A person's request, and anything that names a job a person gave, goes through
    /// <see cref="OwnedAsync"/>. (It stays public because those callers live in other assemblies; <c>ReadPathTests</c> cannot tell
    /// the two apart.)
    /// </summary>
    public static Task<Job?> LoadAsync(IQuerySession session, Guid id, CancellationToken ct) => session.LoadAsync<Job>(id, ct);

    /// <summary>Queues a job load by id in a Marten batch query (for callers already acting for the job's owner).</summary>
    public static Task<Job?> AddLoad(IBatchedQuery batch, Guid id) => batch.Load<Job>(id);

    /// <summary>The job, only when <paramref name="owner"/> owns it and it is in <paramref name="org"/>; else null.</summary>
    public static async Task<Job?> OwnedAsync(IQuerySession session, Guid id, Guid owner, Guid org, CancellationToken ct)
    {
        var job = await session.LoadAsync<Job>(id, ct);
        return job is not null && job.Owner == owner && job.OrgId == org ? job : null;
    }

    /// <summary>
    /// The job, only when it is in <paramref name="org"/>; else null. No owner check: for an admin's pause of one job only
    /// (<c>POST /api/admin/jobs/{jobId}/pause</c>), which acts on any job of the admin's org and can do nothing else to it. Every other
    /// route or tool that takes a job id a person gave goes through <see cref="OwnedAsync"/>, so the id on an admin's screen opens
    /// nothing more.
    /// </summary>
    public static async Task<Job?> InOrgAsync(IQuerySession session, Guid id, Guid org, CancellationToken ct)
    {
        var job = await session.LoadAsync<Job>(id, ct);
        return job is not null && job.OrgId == org ? job : null;
    }

    /// <summary>
    /// Every job in the org, in no particular order. For an admin's view of the org's jobs only (<c>GET /api/admin/jobs</c>, which
    /// shows each job's operating facts and none of its content); a person's own request goes through <see cref="OwnedAsync"/> or
    /// <see cref="MineAsync"/>. It reads the org's jobs whole, as the org's own size allows: there is no index on the org for it.
    /// </summary>
    public static async Task<IReadOnlyList<Job>> InOrgAsync(IQuerySession session, Guid org, CancellationToken ct) =>
        await session.Query<Job>().Where(j => j.OrgId == org).ToListAsync(ct);

    /// <summary>The owner's jobs in the org, by name (by character value, in code: a database collation or the culture would order differently).</summary>
    public static async Task<IReadOnlyList<Job>> MineAsync(IQuerySession session, Guid owner, Guid org, CancellationToken ct)
    {
        var jobs = await MineQuery(session, owner, org).ToListAsync(ct);
        return [.. jobs.OrderBy(j => j.Name, StringComparer.Ordinal).ThenBy(j => j.Id)];
    }

    /// <summary>
    /// Up to <paramref name="take"/> jobs for the tick to claim, oldest next run first: those that are on and due with no run under way,
    /// and those whose run's lease has lapsed. Jobs of <paramref name="pausedOrgs"/> are not returned.
    /// </summary>
    public static async Task<IReadOnlyList<Job>> DueAsync(IQuerySession session, DateTimeOffset now, IReadOnlyCollection<Guid> pausedOrgs, int take,
        CancellationToken ct) =>
        pausedOrgs.Count == 0
            ? (await session.QueryAsync(new DueJobsUnpausedQuery
            {
                Now = now,
                Lapsed = now - JobLimits.Lease,
                TakeCount = take,
            }, ct)).ToList()
            : await DueQuery(session, now, pausedOrgs, take).ToListAsync(ct);

    internal static IQueryable<Job> DueQuery(IQuerySession session, DateTimeOffset now, IReadOnlyCollection<Guid> pausedOrgs, int take)
    {
        var lapsed = now - JobLimits.Lease;
        var paused = pausedOrgs.ToArray();
        return session.Query<Job>()
            .Where(j => j.State == JobState.On && !paused.Contains(j.OrgId)
                && ((j.Run == null && j.NextRunAt <= now) || (j.Run != null && j.Run.ClaimedAt <= lapsed)))
            .OrderBy(j => j.NextRunAt)
            .Take(take);
    }

    private sealed class DueJobsUnpausedQuery : Marten.Linq.ICompiledListQuery<Job>
    {
        public DateTimeOffset Now { get; init; }
        public DateTimeOffset Lapsed { get; init; }
        public int TakeCount { get; init; }

        public System.Linq.Expressions.Expression<Func<Marten.Linq.IMartenQueryable<Job>, IEnumerable<Job>>> QueryIs() =>
            q => q.Where(j => j.State == JobState.On
                    && ((j.Run == null && j.NextRunAt <= Now) || (j.Run != null && j.Run.ClaimedAt <= Lapsed)))
                .OrderBy(j => j.NextRunAt)
                .Take(TakeCount);
    }

    /// <summary>Queues an owner's jobs in a Marten batch query. Order with <see cref="OrderMine"/> after executing.</summary>
    public static Task<IReadOnlyList<Job>> AddMine(IBatchedQuery batch, Guid owner, Guid org) =>
        batch.Query<Job>().Where(j => j.Owner == owner && j.OrgId == org).ToList();

    /// <summary>Orders jobs by name (ordinal) then id, matching <see cref="MineAsync"/>.</summary>
    public static IReadOnlyList<Job> OrderMine(IEnumerable<Job> jobs) =>
        [.. jobs.OrderBy(j => j.Name, StringComparer.Ordinal).ThenBy(j => j.Id)];

    internal static IQueryable<Job> MineQuery(IQuerySession session, Guid owner, Guid org) =>
        session.Query<Job>().Where(j => j.Owner == owner && j.OrgId == org);
}
