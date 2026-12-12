using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record JobInboxItemView(
    Guid JobId,
    string JobName,
    string Agent,
    string TimeZone,
    Guid RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Outcome,
    bool Unread,
    Guid? RoomId,
    Guid? ThreadId,
    Guid? MessageId,
    long TokensUsed,
    string? Error,
    string? Excerpt);

public sealed record JobsInboxView(int UnreadCount, IReadOnlyList<JobInboxItemView> Items);

public sealed record JobsInboxUnreadView(int Count);

public sealed record MarkJobsInboxRead(IReadOnlyList<Guid>? RunIds = null, bool All = false);

public static class GetJobsInboxEndpoint
{
    public static async Task<JobsInboxView> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        IConversationReader reader,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var jobsTask = JobStore.AddMine(batch, caller.Id, caller.OrgId);
        var inboxTask = batch.Load<JobInboxState>(caller.Id);
        await batch.Execute(ct);

        var jobs = JobStore.OrderMine(await jobsTask);
        var inbox = await inboxTask;

        var actionable = jobs
            .SelectMany(job => (job.RecentRuns ?? [])
                .Where(JobInbox.IsActionable)
                .Select(run => (Job: job, Run: run)))
            .OrderByDescending(x => x.Run.EndedAt)
            .ThenByDescending(x => x.Run.StartedAt)
            .ThenBy(x => x.Run.RunId)
            .ToList();

        var messageIds = actionable
            .Select(x => x.Run.MessageId)
            .OfType<Guid>()
            .Distinct()
            .ToArray();

        Dictionary<Guid, MessageRecord> messagesById = [];
        if (messageIds.Length > 0)
        {
            var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
            var visible = await reader.ReadByIdsAsync(messageIds, new HashSet<PersonId> { new(caller.Id) }, org, ct);
            messagesById = visible.ToDictionary(m => m.Id);
        }

        var items = new List<JobInboxItemView>(actionable.Count);
        var unreadCount = 0;
        foreach (var (job, run) in actionable)
        {
            var unread = JobInbox.IsUnread(run, inbox);
            if (unread) unreadCount++;
            var excerpt = run.MessageId is { } mid && messagesById.TryGetValue(mid, out var msg)
                ? JobInbox.ExcerptOf(msg.Text)
                : null;
            items.Add(new JobInboxItemView(
                job.Id,
                job.Name,
                job.Agent,
                job.TimeZone,
                run.RunId,
                run.StartedAt,
                run.EndedAt,
                run.Outcome,
                unread,
                run.RoomId,
                run.ThreadId,
                run.MessageId,
                run.TokensUsed,
                run.Error,
                excerpt));
        }

        return new JobsInboxView(unreadCount, items);
    }

    [WolverineGet("/api/jobs/inbox")]
    public static JobsInboxView Get([NotBody] JobsInboxView view) => view;
}

public static class GetJobsInboxUnreadEndpoint
{
    public static async Task<JobsInboxUnreadView> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var jobsTask = JobStore.AddMine(batch, caller.Id, caller.OrgId);
        var inboxTask = batch.Load<JobInboxState>(caller.Id);
        await batch.Execute(ct);

        var jobs = JobStore.OrderMine(await jobsTask);
        var inbox = await inboxTask;
        return new JobsInboxUnreadView(JobInbox.CountUnread(jobs, inbox));
    }

    [WolverineGet("/api/jobs/inbox/unread")]
    public static JobsInboxUnreadView Get([NotBody] JobsInboxUnreadView view) => view;
}

public static class MarkJobsInboxReadEndpoint
{
    public static async Task<(IReadOnlyList<Job>, JobInboxState?)> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var jobsTask = JobStore.AddMine(batch, caller.Id, caller.OrgId);
        var inboxTask = batch.Load<JobInboxState>(caller.Id);
        await batch.Execute(ct);

        var jobs = JobStore.OrderMine(await jobsTask);
        var inbox = await inboxTask;
        return (jobs, inbox);
    }

    public static ProblemDetails Validate(MarkJobsInboxRead cmd) =>
        !cmd.All && (cmd.RunIds is null || cmd.RunIds.Count == 0)
            ? Refusals.BadRequest("Provide runIds or set all to true.")
            : WolverineContinue.NoProblems;

    [WolverinePost("/api/jobs/inbox/read")]
    public static (JobsInboxUnreadView, IStorageAction<JobInboxState>) Post(
        MarkJobsInboxRead cmd,
        [NotBody] Person caller,
        [NotBody] IReadOnlyList<Job> jobs,
        [NotBody] JobInboxState? existing,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var state = existing ?? new JobInboxState { Id = caller.Id, OrgId = caller.OrgId };
        state.OrgId = caller.OrgId;

        var activeRunIds = jobs
            .SelectMany(j => j.RecentRuns ?? [])
            .Select(r => r.RunId)
            .ToHashSet();
        state.ReadRunIds.IntersectWith(activeRunIds);

        if (cmd.All)
        {
            var latestActionable = jobs
                .SelectMany(j => j.RecentRuns ?? [])
                .Where(JobInbox.IsActionable)
                .Select(r => (DateTimeOffset?)r.EndedAt)
                .Max();
            var cutoff = latestActionable is { } latest && latest > now ? latest : now;
            if (state.MarkAllReadBefore is null || cutoff > state.MarkAllReadBefore.Value)
                state.MarkAllReadBefore = cutoff;
            state.ReadRunIds.Clear();
        }
        else if (cmd.RunIds is { Count: > 0 })
        {
            foreach (var runId in cmd.RunIds)
            {
                if (activeRunIds.Contains(runId))
                    state.ReadRunIds.Add(runId);
            }
        }

        state.UpdatedAt = now;
        var unreadCount = JobInbox.CountUnread(jobs, state);
        return (new JobsInboxUnreadView(unreadCount), Storage.Store(state));
    }
}
