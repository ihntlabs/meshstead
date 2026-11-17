using Marten;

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

    /// <summary>The job, only when <paramref name="owner"/> owns it and it is in <paramref name="org"/>; else null.</summary>
    public static async Task<Job?> OwnedAsync(IQuerySession session, Guid id, Guid owner, Guid org, CancellationToken ct)
    {
        var job = await session.LoadAsync<Job>(id, ct);
        return job is not null && job.Owner == owner && job.OrgId == org ? job : null;
    }

    /// <summary>
    /// The zone a new job of <paramref name="owner"/>'s is made in (it is stored on the job and never follows a later change): the
    /// person's own, when they are a person of <paramref name="org"/>; else null. Here, with the job's own reads, because the tools
    /// module that makes jobs reads no person (people reach it as an <c>OrgSnapshot</c>, which carries no zone).
    /// </summary>
    public static async Task<string?> OwnerZoneAsync(IQuerySession session, Guid owner, Guid org, CancellationToken ct) =>
        await session.LoadAsync<Meshstead.Orgs.Person>(owner, ct) is { } person && person.OrgId == org ? person.TimeZone : null;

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
        await DueQuery(session, now, pausedOrgs, take).ToListAsync(ct);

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

    internal static IQueryable<Job> MineQuery(IQuerySession session, Guid owner, Guid org) =>
        session.Query<Job>().Where(j => j.Owner == owner && j.OrgId == org);
}
