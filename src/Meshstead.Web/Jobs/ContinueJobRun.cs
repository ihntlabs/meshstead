using Marten;
using Meshstead.Addressing;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Jobs;

public sealed record ContinueJobRunRequest(string? ReplyText = null);

public sealed record ContinueJobRunResponse(Guid RoomId, Guid ThreadId);

public sealed record ContinueJobRunContext(
    Job Job,
    JobRunRecord Run,
    Room Room,
    MessageRecord? SourceMessage,
    AuthorNames Names,
    JobInboxState? InboxState,
    IReadOnlySet<Guid> ActiveRunIds,
    IReadOnlySet<string>? AccessibleAgents);

public static class ContinueJobRunEndpoint
{
    private const string FollowUpSuffix = " — follow-up";

    public static async Task<(ProblemDetails, ContinueJobRunContext?)> LoadAsync(
        Guid jobId,
        Guid runId,
        [NotBody] Person caller,
        IQuerySession session,
        IConversationReader reader,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, job) = await JobGate.OwnedAsync(jobId, caller, session, ct);
        if (job is null) return (problem, null);

        var run = (job.RecentRuns ?? []).FirstOrDefault(r => r.RunId == runId);
        if (run is null) return (Refusals.NotFound(), null);

        var targetRoomId = run.RoomId ?? (AgentId.TryParse(job.Agent, out var agentId) ? job.EffectiveRoomId(agentId) : (Guid?)null);
        if (targetRoomId is not { } roomId)
            return (Refusals.NotFound(), null);

        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null
            || room.Gone
            || room.OrgId != caller.OrgId
            || !room.People.Contains(caller.Id)
            || !room.Agents.Contains(job.Agent, StringComparer.Ordinal))
        {
            return (Refusals.NotFound(), null);
        }

        MessageRecord? sourceMessage = null;
        if (run.MessageId is { } msgId)
        {
            var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
            var visible = await reader.ReadByIdsAsync([msgId], new HashSet<PersonId> { new(caller.Id) }, org, ct);
            sourceMessage = visible.FirstOrDefault();
        }

        var batch = session.CreateBatchQuery();
        var ownedJobsTask = JobStore.AddMine(batch, caller.Id, caller.OrgId);
        var inboxTask = batch.Load<JobInboxState>(caller.Id);
        await batch.Execute(ct);

        var ownedJobs = JobStore.OrderMine(await ownedJobsTask);
        var activeRunIds = ownedJobs.SelectMany(j => j.RecentRuns ?? []).Select(r => r.RunId).ToHashSet();
        var inbox = await inboxTask;
        var names = await AuthorNames.LoadAsync(session, room.OrgId, ct);
        var accessibleAgents = await ThreadPosting.AccessibleRoomAgentsAsync(session, room, caller, ct);

        return (WolverineContinue.NoProblems, new ContinueJobRunContext(job, run, room, sourceMessage, names, inbox, activeRunIds, accessibleAgents));
    }

    public static ProblemDetails Validate(ContinueJobRunRequest cmd, [NotBody] ContinueJobRunContext ctx)
    {
        if (ctx.Room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (cmd.ReplyText is { Length: > 0 } reply && reply.Trim().Length > Chat.Messages.MaxLength)
            return Refusals.BadRequest($"Message is at most {Chat.Messages.MaxLength:N0} characters.");
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/jobs/{jobId:guid}/runs/{runId:guid}/continue")]
    public static (ContinueJobRunResponse, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        ContinueJobRunRequest cmd,
        [NotBody] ContinueJobRunContext ctx,
        [NotBody] Person caller,
        TimeProvider clock,
        EngagementSettings engagement)
    {
        var now = clock.GetUtcNow();
        var threadId = Guid.NewGuid();
        var title = FollowUpTitle(ctx.Job.Name);

        var events = new List<object>
        {
            new ThreadStarted(threadId, ctx.Room.Id, ctx.Room.OrgId, title, caller.Id),
        };

        var contextMessageId = Guid.NewGuid();
        var contextText = BuildContextMessage(ctx.Job, ctx.Run, ctx.SourceMessage);
        var jobPart = ctx.SourceMessage is not null ? JobPart.Output : JobPart.Notice;
        events.Add(new MessagePosted(
            contextMessageId,
            threadId,
            ctx.Room.Id,
            ctx.Room.OrgId,
            AuthorKind.Job,
            ctx.Job.Id.ToString(),
            contextText,
            Scope.Room(new RoomId(ctx.Room.Id)).ToString(),
            now,
            null,
            Job: new JobPost(jobPart, caller.Id, ctx.Job.Name, SharedRoom: ctx.Room.Kind == RoomKind.Shared)));

        var cascade = new OutgoingMessages { new BroadcastMessage(contextMessageId, threadId) };

        if (!string.IsNullOrWhiteSpace(cmd.ReplyText))
        {
            var (_, replyCascade, _) = ThreadPosting.AppendPost(
                events,
                thread: null,
                threadId,
                ctx.Room,
                caller,
                cmd.ReplyText.Trim(),
                ctx.Names,
                now.AddMilliseconds(1),
                engagement,
                accessibleAgents: ctx.AccessibleAgents);
            foreach (var msg in replyCascade)
                cascade.Add(msg);
        }

        var state = ctx.InboxState ?? new JobInboxState { Id = caller.Id, OrgId = caller.OrgId };
        state.OrgId = caller.OrgId;
        state.ReadRunIds.IntersectWith(ctx.ActiveRunIds);
        state.ReadRunIds.Add(ctx.Run.RunId);
        state.UpdatedAt = now;

        IMartenOp[] ops =
        [
            MartenOps.StartStream<ConversationThread>(threadId, events.ToArray()),
            MartenOps.Store(state),
        ];

        return (new ContinueJobRunResponse(ctx.Room.Id, threadId), ops, cascade);
    }

    internal static string FollowUpTitle(string jobName)
    {
        var trimmed = string.IsNullOrWhiteSpace(jobName) ? "Scheduled job" : jobName.Trim();
        var maxPrefix = Chat.Messages.MaxTitleLength - FollowUpSuffix.Length;
        if (trimmed.Length > maxPrefix)
            trimmed = trimmed[..maxPrefix].TrimEnd();
        return trimmed + FollowUpSuffix;
    }

    private static string BuildContextMessage(Job job, JobRunRecord run, MessageRecord? sourceMessage)
    {
        var name = string.IsNullOrWhiteSpace(job.Name) ? "Scheduled job" : job.Name.Trim();
        var header = $"Follow-up from scheduled job \"{name}\" ({run.EndedAt:u}):";
        string body;
        if (sourceMessage is not null && !string.IsNullOrWhiteSpace(sourceMessage.Text))
            body = $"{header}\n\n{sourceMessage.Text.Trim()}";
        else if (!string.IsNullOrWhiteSpace(run.Error))
            body = $"{header}\n\nOutcome: {run.Outcome}\n{run.Error.Trim()}";
        else
            body = $"{header}\n\nOutcome: {run.Outcome}";

        return body.Length <= Chat.Messages.MaxLength ? body : body[..(Chat.Messages.MaxLength - 1)].TrimEnd() + "…";
    }
}
