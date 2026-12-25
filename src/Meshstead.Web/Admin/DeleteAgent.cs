using Marten;
using Meshstead.Agents;
using Meshstead.BrowserProfiles;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.WorkspaceBindings;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record AgentSharedRooms(
    IReadOnlyList<Room> Rooms,
    IReadOnlySet<string> AgentsWithContainers,
    IReadOnlyList<ChannelConfig> Channels,
    IReadOnlyList<BrowserProfile> BrowserProfiles,
    IReadOnlyList<WorkspaceBinding> WorkspaceBindings,
    IReadOnlyList<ExternalAgentSession>? ExternalSessions = null);

public static class DeleteAgentEndpoint
{
    public static async Task<(ProblemDetails, AgentDefinition?, AgentSharedRooms?)> LoadAsync(
        string id,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserProfileStore browserProfiles,
        WorkspaceBindingStore workspaceBindings,
        ExternalAgentSessionStore externalSessions,
        CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);
        if (agent.OwnerPersonId is { } owner && owner != caller.Id)
            return (Refusals.NotFound(), null, null);

        var batch = session.CreateBatchQuery();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.DeletingAt == null && r.Agents.Contains(agent.Id))
            .ToList();
        var channelsRead = batch.Query<ChannelConfig>()
            .Where(c => c.OrgId == caller.OrgId && c.AgentId == agent.Id)
            .ToList();
        await batch.Execute(ct);
        var rooms = await roomsRead;
        var channels = await channelsRead;

        HashSet<string> withContainers = new(StringComparer.Ordinal);
        if (agent.MachineContainers && rooms.Count > 0)
        {
            var otherIds = rooms.SelectMany(r => r.Agents)
                .Where(a => !string.Equals(a, agent.Id, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (otherIds.Count > 0)
            {
                var others = await session.LoadManyAsync<AgentDefinition>(ct, otherIds);
                foreach (var o in others)
                    if (o.MachineContainers) withContainers.Add(o.Id);
            }
        }

        var browserProfilesForAgent = await browserProfiles.ListForAgentAsync(session, caller.OrgId, agent.Id, ct);
        var bindingsForAgent = await workspaceBindings.ListByAgentSuffixAsync(caller.OrgId, agent.Id, ct);
        IReadOnlyList<ExternalAgentSession> sessionsForAgent = [];
        if (agent.IsPersonalExternal && agent.External is { } ext)
        {
            var deviceSessions = await externalSessions.ListByDeviceAsync(caller.OrgId, ext.DeviceId, ct);
            sessionsForAgent = [.. deviceSessions.Where(s => string.Equals(s.AgentId, agent.Id, StringComparison.Ordinal))];
        }
        else if (agent.Runtime == AgentRuntimeKind.ExternalA2a)
        {
            var a2aSessions = await externalSessions.ListByDeviceAsync(caller.OrgId, Guid.Empty, ct);
            sessionsForAgent = [.. a2aSessions.Where(s => string.Equals(s.AgentId, agent.Id, StringComparison.Ordinal))];
        }
        return (WolverineContinue.NoProblems, agent, new AgentSharedRooms(rooms, withContainers, channels, browserProfilesForAgent, bindingsForAgent, sessionsForAgent));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/agents/{id}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete(
        [NotBody] AgentDefinition agent,
        [NotBody] Person caller,
        [NotBody] AgentSharedRooms sharedRooms,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (agent.ArchivedAt is null)
            agent.ArchivedAt = now;

        Guid? a2aBlobToDelete = null;
        if (agent.Runtime == AgentRuntimeKind.ExternalA2a && agent.A2a?.SecretBlobId is { } a2aBlobId && a2aBlobId != Guid.Empty)
        {
            a2aBlobToDelete = a2aBlobId;
            agent.A2a = agent.A2a with { SecretBlobId = null };
        }

        List<IMartenOp> ops = [MartenOps.Store(agent)];
        if (sharedRooms.BrowserProfiles.Count > 0)
            ops.AddRange(BrowserProfileStore.RemoveOps(sharedRooms.BrowserProfiles));
        if (sharedRooms.ExternalSessions is { Count: > 0 } extSessions)
            ops.AddRange(ExternalAgentSessionStore.DeleteOps(extSessions));
        if (a2aBlobToDelete is { } blobId)
            ops.Add(MartenOps.Delete<SecretBlob>(blobId));
        var cascade = new OutgoingMessages();
        foreach (var b in sharedRooms.WorkspaceBindings)
        {
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
            cascade.Add(new CleanupNodeWorkspace(
                b.OrgId,
                b.OwnerPersonId,
                b.DeviceId,
                b.WorkspaceKey,
                (int)b.TargetKind,
                b.RootAlias));
        }

        foreach (var room in sharedRooms.Rooms)
        {
            room.Agents.RemoveAll(a => string.Equals(a, agent.Id, StringComparison.Ordinal));
            if (!room.FormerAgents.Contains(agent.Id, StringComparer.Ordinal))
                room.FormerAgents.Add(agent.Id);

            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.AgentsChanged,
                Actor = caller.Id,
                At = now,
            }));
            if (room.Agents.Count == 0 || (agent.MachineContainers && !room.Agents.Any(a => sharedRooms.AgentsWithContainers.Contains(a))))
                cascade.Add(new StopWorkspace(WorkspaceKey.ForRoom(room.Id)));
            cascade.Add(LifecycleNotice.RoomChanged(room, room.People));
        }

        if (sharedRooms.Channels.Count > 0)
        {
            var reloaded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cfg in sharedRooms.Channels)
            {
                ops.Add(MartenOps.Delete(cfg));
                if (!reloaded.Add(cfg.ChannelId)) continue;
                if (string.Equals(cfg.ChannelId, TelegramChannel.Id, StringComparison.Ordinal))
                    cascade.Add(new TelegramPollingConfigChanged());
                else if (string.Equals(cfg.ChannelId, DiscordChannel.Id, StringComparison.Ordinal))
                    cascade.Add(new DiscordGatewayConfigChanged());
                else if (string.Equals(cfg.ChannelId, SlackChannel.Id, StringComparison.Ordinal))
                    cascade.Add(new SlackSocketConfigChanged());
            }
        }

        return (ops, cascade);
    }
}
