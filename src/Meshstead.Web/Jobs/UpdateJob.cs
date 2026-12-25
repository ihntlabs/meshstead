using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record UpdateJobInput(
    string Name,
    string? Cron,
    string? Once,
    string? TimeZone,
    string? Instruction,
    Guid? TargetRoomId = null,
    bool? Notify = null,
    bool? DenyAndCarryOn = null);

public static class UpdateJobEndpoint
{
    public sealed record PreparedUpdate(
        Organization Org,
        Job Job,
        string? TargetRoomName,
        Room? NewPrivateRoom);

    public static async Task<(ProblemDetails, PreparedUpdate?)> LoadAsync(
        Guid jobId,
        UpdateJobInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore accountStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (input is null)
            return (Refusals.BadRequest("Job details are required."), null);

        var (problem, job) = await JobGate.OwnedAsync(jobId, caller, session, ct);
        if (job is null) return (problem, null);

        var (name, nameRefusal) = JobInputValidation.ValidateName(input.Name);
        if (nameRefusal is not null)
            return (Refusals.BadRequest(nameRefusal), null);

        var instructionRequired = job.Check is null && job.Arrival is null;
        var (instruction, instRefusal) = JobInputValidation.ValidateInstruction(input.Instruction, instructionRequired);
        if (instRefusal is not null)
            return (Refusals.BadRequest(instRefusal), null);

        var org = await JobGate.OrgAsync(caller, session, ct);

        if (!AgentId.TryParse(job.Agent, out var agentId))
            return (Refusals.BadRequest("This job's agent id is invalid."), null);

        var jobAgent = await session.LoadAsync<AgentDefinition>(job.Agent, ct);
        if (jobAgent is { IsPersonalExternal: true })
            return (Refusals.BadRequest(CreateJobEndpoint.PersonalExternalJobRefusal), null);

        string? targetRoomName = null;
        Room? newPrivateRoom = null;
        if (input.TargetRoomId is { } targetRoomId)
        {
            var room = await session.LoadAsync<Room>(targetRoomId, ct);
            if (room is null || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared || room.Gone || !room.People.Contains(caller.Id))
                return (Refusals.NotFound(), null);
            if (room.Archived)
                return (Refusals.Conflict("This room is archived."), null);
            if (!room.Agents.Contains(job.Agent))
                return (Refusals.BadRequest("That agent is not in the selected room."), null);
            if (job.Arrival is { AccountId: { } accId }
                && await accountStore.FindForJobAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), job.Agent, isSharedRoom: true, accId, ct) is null)
            {
                return (Refusals.BadRequest("Shared-room jobs cannot use a personal mail or calendar arrival trigger."), null);
            }
            targetRoomName = room.Name;
        }
        else
        {
            if (jobAgent is { Runtime: AgentRuntimeKind.ExternalAcp, OwnerPersonId: null })
                return (Refusals.BadRequest("Workspace host agents require a shared target room for scheduled jobs."), null);
            var privateId = Room.PrivateRoomId(new PersonId(caller.Id), agentId);
            var existingPrivate = await session.LoadAsync<Room>(privateId, ct);
            if (existingPrivate is null)
            {
                newPrivateRoom = new Room
                {
                    Id = privateId,
                    OrgId = caller.OrgId,
                    Kind = RoomKind.Private,
                    Name = jobAgent?.DisplayName ?? job.Agent,
                    People = [caller.Id],
                    Agents = [agentId.Value],
                };
            }
            else if (existingPrivate.Gone || existingPrivate.Archived)
            {
                return (Refusals.Conflict("Your private chat with this agent is archived or deleted."), null);
            }
        }

        var zone = !string.IsNullOrWhiteSpace(input.TimeZone)
            ? input.TimeZone.Trim()
            : (!string.IsNullOrWhiteSpace(job.TimeZone) ? job.TimeZone : "UTC");

        var now = clock.GetUtcNow();
        JobSchedule schedule;
        if (job.Arrival?.Source == JobArrivalSource.Webhook
            && (!string.IsNullOrWhiteSpace(input.Cron) || !string.IsNullOrWhiteSpace(input.Once)))
        {
            return (Refusals.BadRequest("Webhook arrival jobs cannot have a cron or one-time schedule."), null);
        }
        if (job.Arrival is not null && string.IsNullOrWhiteSpace(input.Cron) && string.IsNullOrWhiteSpace(input.Once))
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
                return (Refusals.BadRequest($"Unknown time zone '{zone}'."), null);
            schedule = new JobSchedule(null, null);
        }
        else
        {
            var (parsed, schedRefusal) = JobInputValidation.ParseSchedule(input.Cron, input.Once, zone, now);
            if (schedRefusal is not null)
                return (Refusals.BadRequest(schedRefusal), null);
            schedule = parsed!;
        }

        var behaviorChanged = !string.Equals(job.Instruction, instruction, StringComparison.Ordinal)
            || job.TargetRoomId != input.TargetRoomId;

        job.Name = name!;
        job.Schedule = schedule;
        job.TimeZone = zone;
        job.Instruction = instruction;
        job.TargetRoomId = input.TargetRoomId;
        if (input.Notify is { } notify) job.Notify = notify;
        if (input.DenyAndCarryOn is { } deny) job.DenyAndCarryOn = deny;
        if (behaviorChanged)
        {
            job.Yolo = false;
            job.AllowCodeShip = false;
            job.Secrets.Clear();
        }
        if (job.TargetRoomId is not null)
        {
            job.Secrets.Clear();
        }

        if (job.State == JobState.Done && JobTimes.Next(job, now) is { } nextForDone)
        {
            job.State = JobState.On;
            job.DoneAt = null;
            job.Attempt = 0;
            job.NextRunAt = nextForDone;
        }
        else if (job.State == JobState.On)
        {
            job.Attempt = 0;
            job.NextRunAt = JobTimes.Next(job, now);
        }

        return (WolverineContinue.NoProblems, new PreparedUpdate(org, job, targetRoomName, newPrivateRoom));
    }

    [WolverinePut("/api/jobs/{jobId:guid}")]
    public static (JobRow, Update<Job>, IStorageAction<Room>) Put(
        UpdateJobInput input,
        [NotBody] Person caller,
        [NotBody] PreparedUpdate prepared,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var roomOp = prepared.NewPrivateRoom is { } room
            ? (IStorageAction<Room>)Storage.Store(room)
            : Storage.Nothing<Room>();
        return (
            JobRowView.Of(prepared.Job, prepared.Org.JobsPaused, now, targetRoomName: prepared.TargetRoomName),
            Storage.Update(prepared.Job),
            roomOp);
    }
}
