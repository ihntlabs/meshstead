using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Webhooks;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record JobArrivalInput(
    JobArrivalSource Source,
    JobArrivalMode Mode = JobArrivalMode.OnArrival,
    Guid? AccountId = null,
    string? Folder = null,
    string? FromFilter = null,
    string? SubjectFilter = null,
    bool UnreadOnly = true,
    int LookaheadHours = 24,
    int PollIntervalMinutes = 5,
    Guid? WebhookId = null,
    string? EventFilter = null);

public sealed record CreateArrivalJobInput(
    string Name,
    string Agent,
    string? Cron,
    string? Instruction,
    JobArrivalInput Arrival,
    Guid? TargetRoomId = null);

public static class CreateArrivalJobEndpoint
{
    public sealed record PreparedTarget(Room? NewPrivateRoom, string? TargetRoomName);

    public static async Task<(ProblemDetails, Organization?, AgentDefinition?, PreparedTarget?)> LoadAsync(
        CreateArrivalJobInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is null) return (Refusals.NotFound(), null, null, null);
        if (input is null || string.IsNullOrWhiteSpace(input.Agent))
            return (Refusals.BadRequest("An agent id is required."), null, null, null);
        var agent = await session.LoadAsync<AgentDefinition>(input.Agent.Trim(), ct);
        if (agent is null || agent.OrgId != caller.OrgId || agent.ArchivedAt is not null)
            return (Refusals.BadRequest("That agent was not found in your organization."), null, null, null);
        var groups = await session.Query<OrgGroup>()
            .Where(g => g.OrgId == caller.OrgId && g.Members.Contains(caller.Id))
            .ToListAsync(ct);
        if (!GroupAccess.CanAccessAgent(agent, caller.Id, caller.Role, groups.Select(g => g.Id).ToHashSet()))
            return (Refusals.BadRequest("You don't have access to that agent."), null, null, null);
        if (agent.IsPersonalExternal)
            return (Refusals.BadRequest(CreateJobEndpoint.PersonalExternalJobRefusal), null, null, null);
        if (!AgentId.TryParse(agent.Id, out var agentId))
            return (Refusals.BadRequest("That agent id is invalid."), null, null, null);

        if (input.TargetRoomId is { } targetRoomId)
        {
            if (input.Arrival?.Source != JobArrivalSource.Webhook)
                return (Refusals.BadRequest("Only webhook arrival jobs can be created directly in a shared room."), null, null, null);
            var room = await session.LoadAsync<Room>(targetRoomId, ct);
            if (room is null || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared || room.Gone || !room.People.Contains(caller.Id))
                return (Refusals.NotFound(), null, null, null);
            if (room.Archived)
                return (Refusals.Conflict("This room is archived."), null, null, null);
            if (!room.Agents.Contains(agent.Id))
                return (Refusals.BadRequest("That agent is not in the selected room."), null, null, null);
            return (WolverineContinue.NoProblems, org, agent, new PreparedTarget(null, room.Name));
        }

        if (agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null)
            return (Refusals.BadRequest("Workspace host agents require a shared target room for scheduled jobs."), null, null, null);

        var privateId = Room.PrivateRoomId(new PersonId(caller.Id), agentId);
        var existingPrivate = await session.LoadAsync<Room>(privateId, ct);
        Room? newPrivateRoom = null;
        if (existingPrivate is null)
        {
            newPrivateRoom = new Room
            {
                Id = privateId,
                OrgId = caller.OrgId,
                Kind = RoomKind.Private,
                Name = agent.DisplayName,
                People = [caller.Id],
                Agents = [agentId.Value],
            };
        }
        else if (existingPrivate.Gone || existingPrivate.Archived)
            return (Refusals.Conflict("Your private chat with this agent is archived or deleted."), null, null, null);
        return (WolverineContinue.NoProblems, org, agent, new PreparedTarget(newPrivateRoom, null));
    }

    public static async Task<(ProblemDetails, string?)> ValidateAsync(
        CreateArrivalJobInput input,
        [NotBody] Organization org,
        [NotBody] Person caller,
        [NotBody] AgentDefinition agent,
        IQuerySession session,
        MailCalAccountStore accountStore,
        InboundWebhookStore webhookStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > JobManageTool.MaxNameChars)
            return (Refusals.BadRequest("A job name between 1 and 80 characters is required."), null);
        if (input.Arrival is null)
            return (Refusals.BadRequest("Arrival trigger settings are required."), null);

        string? webhookName = null;
        if (input.Arrival.Source == JobArrivalSource.Webhook)
        {
            if (input.Arrival.WebhookId is not { } wid)
                return (Refusals.BadRequest("A webhook must be selected."), null);
            var webhook = await webhookStore.LoadAsync(session, caller.OrgId, wid, ct);
            if (webhook is null)
                return (Refusals.BadRequest("The selected webhook was not found in your organization."), null);
            if (caller.Role != OrgRole.Admin && !webhook.AllowMemberBinding)
                return (Refusals.BadRequest("This webhook is restricted to organization admins."), null);
            if (!string.IsNullOrWhiteSpace(input.Cron))
                return (Refusals.BadRequest("Webhook arrival jobs cannot have a cron schedule."), null);
            webhookName = webhook.Name;
        }
        else
        {
            if (!org.IsPluginEnabled(MailCalendarPlugin.PluginId))
                return (Refusals.BadRequest("Mail & Calendar is disabled for this organization."), null);
            if (input.Arrival.AccountId is { } accId
                && await accountStore.FindForJobAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), agent.Id, isSharedRoom: false, accId, ct) is null)
            {
                return (Refusals.BadRequest("The selected mail/calendar account was not found."), null);
            }
            if (!string.IsNullOrWhiteSpace(input.Cron))
            {
                var (_, refusal) = JobTimes.Parse(input.Cron, null, caller.TimeZone, clock.GetUtcNow());
                if (refusal is not null) return (Refusals.BadRequest(refusal), null);
            }
        }
        return (WolverineContinue.NoProblems, webhookName);
    }

    [WolverinePost("/api/jobs/arrival")]
    public static (JobRow, Insert<Job>, IStorageAction<Room>) Post(
        CreateArrivalJobInput input,
        [NotBody] Organization org,
        [NotBody] Person owner,
        [NotBody] AgentDefinition agent,
        [NotBody] PreparedTarget target,
        [NotBody] string? webhookName,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var isWebhook = input.Arrival.Source == JobArrivalSource.Webhook;
        var schedule = isWebhook || string.IsNullOrWhiteSpace(input.Cron)
            ? new JobSchedule(null, null)
            : JobTimes.Parse(input.Cron, null, owner.TimeZone, now).Schedule!;
        var arrival = isWebhook
            ? new JobArrivalTrigger(
                JobArrivalSource.Webhook,
                JobArrivalMode.OnArrival,
                WebhookId: input.Arrival.WebhookId,
                EventFilter: string.IsNullOrWhiteSpace(input.Arrival.EventFilter) ? null : input.Arrival.EventFilter.Trim())
            : new JobArrivalTrigger(
                input.Arrival.Source,
                input.Arrival.Mode,
                input.Arrival.AccountId,
                string.IsNullOrWhiteSpace(input.Arrival.Folder) ? null : input.Arrival.Folder.Trim(),
                string.IsNullOrWhiteSpace(input.Arrival.FromFilter) ? null : input.Arrival.FromFilter.Trim(),
                string.IsNullOrWhiteSpace(input.Arrival.SubjectFilter) ? null : input.Arrival.SubjectFilter.Trim(),
                input.Arrival.UnreadOnly,
                Math.Clamp(input.Arrival.LookaheadHours, 1, 168),
                Math.Clamp(input.Arrival.PollIntervalMinutes, (int)JobLimits.Floor.TotalMinutes, 1440));

        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = org.Id,
            Owner = owner.Id,
            Agent = agent.Id,
            TargetRoomId = input.TargetRoomId,
            Name = input.Name.Trim(),
            Schedule = schedule,
            TimeZone = owner.TimeZone,
            Instruction = string.IsNullOrWhiteSpace(input.Instruction) ? null : input.Instruction.Trim(),
            Arrival = arrival,
            State = JobState.On,
            AllowCodeShip = false,
            Yolo = false,
        };
        job.NextRunAt = JobTimes.Next(job, now);
        var roomOp = target.NewPrivateRoom is { } room
            ? (IStorageAction<Room>)Storage.Store(room)
            : Storage.Nothing<Room>();
        return (JobRowView.Of(job, org.JobsPaused, now, targetRoomName: target.TargetRoomName, webhookName: webhookName), Storage.Insert(job), roomOp);
    }
}

public static class PutJobArrivalEndpoint
{
    public static Task<(ProblemDetails, Job?)> LoadAsync(Guid jobId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        JobGate.OwnedAsync(jobId, caller, session, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        JobArrivalInput? input,
        [NotBody] Job job,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore accountStore,
        InboundWebhookStore webhookStore,
        CancellationToken ct)
    {
        if (input is null) return Refusals.BadRequest("Arrival trigger settings are required.");
        var jobAgent = await session.LoadAsync<AgentDefinition>(job.Agent, ct);
        if (jobAgent is { IsPersonalExternal: true })
            return Refusals.BadRequest(CreateJobEndpoint.PersonalExternalJobRefusal);
        if (job.State == JobState.Done) return Refusals.Conflict("That job has already run.");
        if (job.Check is not null) return Refusals.Conflict("This job already has a web check; remove it before setting an arrival trigger.");
        if (input.Source == JobArrivalSource.Webhook)
        {
            if (job.Schedule.Cron is not null || job.Schedule.Once is not null)
                return Refusals.BadRequest("Remove the cron or one-time schedule before binding a webhook trigger.");
            if (input.WebhookId is not { } wid)
                return Refusals.BadRequest("A webhook must be selected.");
            var webhook = await webhookStore.LoadAsync(session, caller.OrgId, wid, ct);
            if (webhook is null)
                return Refusals.BadRequest("The selected webhook was not found in your organization.");
            if (caller.Role != OrgRole.Admin && !webhook.AllowMemberBinding)
                return Refusals.BadRequest("This webhook is restricted to organization admins.");
            return WolverineContinue.NoProblems;
        }
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return Refusals.BadRequest("Mail & Calendar is disabled for this organization.");

        if (job.TargetRoomId is not null)
        {
            if (input.AccountId is not { } sharedAccId
                || await accountStore.FindForJobAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), job.Agent, isSharedRoom: true, sharedAccId, ct) is null)
            {
                return Refusals.BadRequest("Shared-room arrival jobs must select an organization or agent mail/calendar account.");
            }
        }
        else if (input.AccountId is { } accId
            && await accountStore.FindForJobAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), job.Agent, isSharedRoom: false, accId, ct) is null)
        {
            return Refusals.BadRequest("The selected mail/calendar account was not found.");
        }
        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/jobs/{jobId}/arrival"), EmptyResponse]
    public static Update<Job> Put(
        JobArrivalInput input,
        [NotBody] Job job,
        TimeProvider clock)
    {
        var updated = input.Source == JobArrivalSource.Webhook
            ? new JobArrivalTrigger(
                JobArrivalSource.Webhook,
                JobArrivalMode.OnArrival,
                WebhookId: input.WebhookId,
                EventFilter: string.IsNullOrWhiteSpace(input.EventFilter) ? null : input.EventFilter.Trim())
            : new JobArrivalTrigger(
                input.Source,
                input.Mode,
                input.AccountId,
                string.IsNullOrWhiteSpace(input.Folder) ? null : input.Folder.Trim(),
                string.IsNullOrWhiteSpace(input.FromFilter) ? null : input.FromFilter.Trim(),
                string.IsNullOrWhiteSpace(input.SubjectFilter) ? null : input.SubjectFilter.Trim(),
                input.UnreadOnly,
                Math.Clamp(input.LookaheadHours, 1, 168),
                Math.Clamp(input.PollIntervalMinutes, (int)JobLimits.Floor.TotalMinutes, 1440));

        if (!JobCard.SameArrival(job.Arrival, updated) || updated.Source == JobArrivalSource.Webhook)
        {
            job.Yolo = false;
            job.AllowCodeShip = false;
            if (!JobCard.SameArrival(job.Arrival, updated))
                job.Secrets.Clear();
        }
        job.Arrival = updated;
        job.NextRunAt = JobTimes.Next(job, clock.GetUtcNow());
        return Storage.Update(job);
    }
}
