using System.Globalization;
using JasperFx;
using Marten;
using Meshstead.Orgs;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Jobs;

/// <summary>
/// Reactive arrival handler (A-frame compound handler): when mail/calendar activity arrives for an account (via webhook/push or
/// on-demand poll), finds matching idle active jobs and dispatches <see cref="RunJob"/> immediately.
/// </summary>
public static class MailCalAccountActivityHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<ConcurrencyException>().OrInner<ConcurrencyException>().RetryTimes(3);

    public static async Task<IReadOnlyList<Job>> LoadAsync(
        MailCalAccountActivity activity,
        IDocumentSession session,
        CancellationToken ct)
    {
        if (activity.SharedAccount)
        {
            var inOrg = await JobStore.InOrgAsync(session, activity.OrgId, ct);
            var candidates = inOrg.Where(j =>
                j.State == JobState.On
                && j.Run is null
                && j.Arrival is { } arr
                && arr.AccountId == activity.AccountId)
                .ToList();
            if (candidates.Count == 0)
                return [];

            var ownerIds = candidates.Select(j => j.Owner).Distinct().ToArray();
            var owners = await session.LoadManyAsync<Person>(ct, ownerIds);
            var activeOwners = owners
                .Where(p => p.DisabledAt is null && p.OrgId == activity.OrgId && Enum.IsDefined(p.Role))
                .Select(p => p.Id)
                .ToHashSet();

            return [.. candidates.Where(j => activeOwners.Contains(j.Owner))];
        }

        var owner = await session.LoadAsync<Person>(activity.Owner, ct);
        if (owner is null || owner.DisabledAt is not null || owner.OrgId != activity.OrgId || !Enum.IsDefined(owner.Role))
            return [];

        var mine = await JobStore.MineAsync(session, activity.Owner, activity.OrgId, ct);
        return
        [
            .. mine.Where(j =>
                j.State == JobState.On
                && j.Run is null
                && j.Arrival is { } arr
                && (arr.AccountId is null || arr.AccountId == activity.AccountId)),
        ];
    }

    public static (IEnumerable<IMartenOp>, OutgoingMessages) Handle(
        MailCalAccountActivity activity,
        IReadOnlyList<Job> matchingJobs,
        TimeProvider clock)
    {
        if (matchingJobs.Count == 0) return ([], []);

        var now = clock.GetUtcNow();
        var ops = new List<IMartenOp>();
        var outbox = new OutgoingMessages();
        var key = activity.ObservedAt.UtcTicks.ToString(CultureInfo.InvariantCulture);

        foreach (var job in matchingJobs)
        {
            var runId = JobIds.ArrivalRunId(job, key);
            job.Run = new JobRun(runId, DueAt: now, ClaimedAt: now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);
            job.NextRunAt = JobTimes.Next(job, now);
            ops.Add(MartenOps.Update(job));
            outbox.Add(new RunJob(job.Id, runId));
        }

        return (ops, outbox);
    }
}
