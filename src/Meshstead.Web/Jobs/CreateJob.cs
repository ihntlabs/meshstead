using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Jobs;

public sealed record CreateJobInput(
    string Name,
    string Agent,
    string? Cron,
    string? Once,
    string? TimeZone,
    string Instruction,
    Guid? TargetRoomId = null,
    bool Notify = true,
    bool DenyAndCarryOn = false);

public static class CreateJobEndpoint
{
    public const string PersonalExternalJobRefusal = "Personal bridged device agents cannot run unattended scheduled jobs or webhooks.";

    public sealed record PreparedCreate(
        Organization Org,
        Job Job,
        string? TargetRoomName,
        Room? NewPrivateRoom);

    public static async Task<(ProblemDetails, PreparedCreate?)> LoadAsync(
        CreateJobInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (input is null)
            return (Refusals.BadRequest("Job details are required."), null);

        var (name, nameRefusal) = JobInputValidation.ValidateName(input.Name);
        if (nameRefusal is not null)
            return (Refusals.BadRequest(nameRefusal), null);

        var (instruction, instRefusal) = JobInputValidation.ValidateInstruction(input.Instruction, required: true);
        if (instRefusal is not null)
            return (Refusals.BadRequest(instRefusal), null);

        if (string.IsNullOrWhiteSpace(input.Agent))
            return (Refusals.BadRequest("An agent id is required."), null);

        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is null)
            return (Refusals.NotFound(), null);

        var agent = await session.LoadAsync<AgentDefinition>(input.Agent.Trim(), ct);
        if (agent is null || agent.OrgId != caller.OrgId || agent.ArchivedAt is not null)
            return (Refusals.BadRequest("That agent was not found in your organization."), null);

        var groups = await session.Query<OrgGroup>()
            .Where(g => g.OrgId == caller.OrgId && g.Members.Contains(caller.Id))
            .ToListAsync(ct);
        var groupIds = groups.Select(g => g.Id).ToHashSet();
        if (!GroupAccess.CanAccessAgent(agent, caller.Id, caller.Role, groupIds))
            return (Refusals.BadRequest("You don't have access to that agent."), null);
        if (agent.IsPersonalExternal)
            return (Refusals.BadRequest(PersonalExternalJobRefusal), null);

        if (!AgentId.TryParse(agent.Id, out var agentId))
            return (Refusals.BadRequest("That agent id is invalid."), null);

        string? targetRoomName = null;
        Room? newPrivateRoom = null;
        if (input.TargetRoomId is { } targetRoomId)
        {
            var room = await session.LoadAsync<Room>(targetRoomId, ct);
            if (room is null || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared || room.Gone || !room.People.Contains(caller.Id))
                return (Refusals.NotFound(), null);
            if (room.Archived)
                return (Refusals.Conflict("This room is archived."), null);
            if (!room.Agents.Contains(agent.Id))
                return (Refusals.BadRequest("That agent is not in the selected room."), null);
            targetRoomName = room.Name;
        }
        else
        {
            if (agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null)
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
                    Name = agent.DisplayName,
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
            : (!string.IsNullOrWhiteSpace(caller.TimeZone) ? caller.TimeZone : "UTC");

        var now = clock.GetUtcNow();
        var (schedule, schedRefusal) = JobInputValidation.ParseSchedule(input.Cron, input.Once, zone, now);
        if (schedRefusal is not null)
            return (Refusals.BadRequest(schedRefusal), null);

        var job = new Job
        {
            Id = Guid.NewGuid(),
            OrgId = org.Id,
            Owner = caller.Id,
            Agent = agent.Id,
            Name = name!,
            Schedule = schedule!,
            TimeZone = zone,
            Instruction = instruction,
            State = JobState.On,
            Notify = input.Notify,
            DenyAndCarryOn = input.DenyAndCarryOn,
            TargetRoomId = input.TargetRoomId,
        };
        job.NextRunAt = JobTimes.Next(job, now);

        return (WolverineContinue.NoProblems, new PreparedCreate(org, job, targetRoomName, newPrivateRoom));
    }

    [WolverinePost("/api/jobs")]
    public static (JobRow, Insert<Job>, IStorageAction<Room>) Post(
        CreateJobInput input,
        [NotBody] Person caller,
        [NotBody] PreparedCreate prepared,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var roomOp = prepared.NewPrivateRoom is { } room
            ? (IStorageAction<Room>)Storage.Store(room)
            : Storage.Nothing<Room>();
        return (JobRowView.Of(prepared.Job, prepared.Org.JobsPaused, now, targetRoomName: prepared.TargetRoomName), Storage.Insert(prepared.Job), roomOp);
    }
}
