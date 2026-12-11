using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Webhooks;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Jobs;

public sealed record JobCheckView(IReadOnlyList<string> Fetch, bool HasScript, string? Script);

public sealed record JobRunRecordView(
    Guid RunId,
    DateTimeOffset DueAt,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string Outcome,
    Guid? RoomId,
    Guid? ThreadId,
    Guid? TurnId,
    Guid? MessageId,
    long TokensUsed,
    string? Error);

public sealed record JobDetailView(
    JobRow Summary,
    string? Instruction,
    string? Cron,
    DateTimeOffset? Once,
    JobCheckView? Check,
    IReadOnlyList<DateTimeOffset> NextRuns,
    IReadOnlyList<JobRunRecordView> RecentRuns);

public static class GetJobEndpoint
{
    public static async Task<(ProblemDetails, JobDetailView?)> LoadAsync(
        Guid jobId,
        [NotBody] Person caller,
        IQuerySession session,
        InboundWebhookStore webhookStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (problem, job) = await JobGate.OwnedAsync(jobId, caller, session, ct);
        if (job is null) return (problem, null);

        var org = await JobGate.OrgAsync(caller, session, ct);
        string? targetRoomName = null;
        if (job.TargetRoomId is { } tid)
        {
            var targetRoom = await session.LoadAsync<Room>(tid, ct);
            if (targetRoom is { Gone: false }) targetRoomName = targetRoom.Name;
        }

        WaitingJobApproval? waiting = null;
        if (job.Run?.TurnId is { } turnId && AgentId.TryParse(job.Agent, out var agentId))
        {
            var effectiveRoomId = job.EffectiveRoomId(agentId);
            var room = await session.LoadAsync<Room>(effectiveRoomId, ct);
            if (room?.BriefsThreadId is { } briefsId)
            {
                var thread = await session.LoadAsync<ConversationThread>(briefsId, ct);
                if (thread is { Closed: false })
                {
                    var card = thread.PendingApprovals.Values
                        .Where(a => a.TurnId == turnId)
                        .OrderBy(a => a.RequestedAt)
                        .FirstOrDefault();
                    if (card is not null)
                        waiting = new WaitingJobApproval(card.RequestedAt, room.Id, thread.Id);
                }
            }
        }

        string? webhookName = null;
        if (job.Arrival?.WebhookId is { } wid)
        {
            var webhook = await webhookStore.LoadAsync(session, caller.OrgId, wid, ct);
            webhookName = webhook?.Name;
        }

        var now = clock.GetUtcNow();
        var summary = JobRowView.Of(job, org.JobsPaused, now, waiting, targetRoomName, webhookName);
        var check = job.Check is { } c ? new JobCheckView(c.Fetch, !string.IsNullOrEmpty(c.Script), c.Script) : null;
        var nextRuns = job.Schedule.Cron is null && job.Schedule.Once is null
            ? (IReadOnlyList<DateTimeOffset>)[]
            : JobTimes.NextThree(job.Schedule, job.TimeZone, now);
        var recentRuns = (job.RecentRuns ?? [])
            .Select(r => new JobRunRecordView(
                r.RunId, r.DueAt, r.StartedAt, r.EndedAt, r.Outcome,
                r.RoomId, r.ThreadId, r.TurnId, r.MessageId, r.TokensUsed, r.Error))
            .ToList();

        var detail = new JobDetailView(
            summary,
            job.Instruction,
            job.Schedule.Cron,
            job.Schedule.Once,
            check,
            nextRuns,
            recentRuns);
        return (WolverineContinue.NoProblems, detail);
    }

    [WolverineGet("/api/jobs/{jobId:guid}")]
    public static JobDetailView Get([NotBody] JobDetailView detail) => detail;
}
