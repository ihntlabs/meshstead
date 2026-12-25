using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

public static class PrivateRoomEndpoint
{
    /// <summary>
    /// Validates the agent id and loads the agent and any existing private room in one batch. Refuses with the fixed 404
    /// (<see cref="Refusals.NotFound"/>) when the id is invalid, missing, or belongs to another org.
    /// </summary>
    public static async Task<(ProblemDetails, AgentDefinition?, Room?)> LoadAsync(
        string agentId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (!AgentId.TryParse(agentId, out var agent)) return (Refusals.NotFound(), null, null);
        var roomId = Room.PrivateRoomId(new PersonId(caller.Id), agent);
        var batch = session.CreateBatchQuery();
        var agentRead = batch.Load<AgentDefinition>(agent.Value);
        var roomRead = batch.Load<Room>(roomId);
        await batch.Execute(ct);
        var definition = await agentRead;
        if (definition is null || definition.OrgId != caller.OrgId || definition.ArchivedAt is not null) return (Refusals.NotFound(), null, null);
        if (definition.OwnerPersonId is not null || (caller.Role != OrgRole.Admin && definition.GroupIds.Count > 0))
        {
            var callerGroups = definition.GroupIds.Count > 0
                ? await Meshstead.Web.Admin.RoomRules.CallerGroupIdsAsync(session, caller.OrgId, caller.Id, ct)
                : (IReadOnlySet<Guid>)new HashSet<Guid>();
            if (!GroupAccess.CanAccessAgent(definition, caller.Id, caller.Role, callerGroups))
                return (Refusals.NotFound(), null, null);
        }
        if (definition.Runtime == AgentRuntimeKind.ExternalAcp && definition.OwnerPersonId is null)
            return (Refusals.BadRequest(WorkspaceHostAccess.PrivateRoomRefusal), null, null);
        return (WolverineContinue.NoProblems, definition, await roomRead);
    }

    /// <summary>
    /// Opens (creating on first call) the caller's one private room with this agent in the endpoint's one commit.
    /// </summary>
    [WolverinePost("/api/agents/{agentId}/private-room")]
    public static (RoomCreated, IStorageAction<Room>) Post(
        [NotBody] AgentDefinition definition, [NotBody] Room? existing, [NotBody] Person caller)
    {
        if (existing is not null) return (new RoomCreated(existing.Id), Storage.Nothing<Room>());
        var id = Room.PrivateRoomId(new PersonId(caller.Id), new AgentId(definition.Id));
        return (new RoomCreated(id), Storage.Store(new Room
        {
            Id = id,
            OrgId = caller.OrgId,
            Kind = RoomKind.Private,
            Name = definition.DisplayName,
            People = [caller.Id],
            Agents = [definition.Id],
        }));
    }
}
