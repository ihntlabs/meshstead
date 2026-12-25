using Marten;
using Marten.Patching;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Devices;

/// <summary>
/// Outbound WebSocket-only SignalR hub for paired <c>meshstead-node</c> companions.
/// Protected exclusively by the standalone <c>NodeDevice</c> authentication scheme and <c>Policies.NodeDevice</c>.
/// </summary>
[Authorize(AuthenticationSchemes = NodeTokenAuthenticationHandler.SchemeName, Policy = Policies.NodeDevice)]
public sealed class NodeHub(
    NodeConnectionRegistry registry,
    HubNodeApprovalNotifier chatNotifier,
    IDocumentStore store,
    TimeProvider clock,
    ILogger<NodeHub> logger) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (!TryGetClaims(out var deviceId, out var personId, out var orgId, out var kind))
        {
            Context.Abort();
            return;
        }

        await using var query = store.QuerySession();
        var deviceStore = new UserDeviceStore(query);
        UserDevice? device;

        if (kind == NodeDeviceKind.LanBridge)
        {
            var batch = query.CreateBatchQuery();
            var deviceRead = UserDeviceStore.FindById(batch, deviceId);
            var orgRead = batch.Load<Organization>(orgId);
            await batch.Execute(Context.ConnectionAborted);

            device = UserDeviceStore.FilterLanBridge(await deviceRead, orgId);
            var org = await orgRead;
            if (device is null || org is null || !org.AllowLanBridges)
            {
                Context.Abort();
                return;
            }
        }
        else if (kind == NodeDeviceKind.WorkspaceHost)
        {
            var batch = query.CreateBatchQuery();
            var deviceRead = UserDeviceStore.FindById(batch, deviceId);
            var orgRead = batch.Load<Organization>(orgId);
            await batch.Execute(Context.ConnectionAborted);

            device = UserDeviceStore.FilterWorkspaceHost(await deviceRead, orgId);
            var org = await orgRead;
            if (device is null || org is null || !org.AllowWorkspaceHosts)
            {
                Context.Abort();
                return;
            }
        }
        else
        {
            device = await deviceStore.FindOwnedAsync(orgId, personId, deviceId, Context.ConnectionAborted);
            if (device is null)
            {
                Context.Abort();
                return;
            }

            var batch = query.CreateBatchQuery();
            var personRead = batch.Load<Person>(personId);
            var orgRead = batch.Load<Organization>(orgId);
            await batch.Execute(Context.ConnectionAborted);

            var person = await personRead;
            var org = await orgRead;
            if (person is null || person.DisabledAt is not null || person.OrgId != orgId || !Enum.IsDefined(person.Role)
                || org is null || !org.AllowPersonalDevices)
            {
                Context.Abort();
                return;
            }
        }

        registry.RegisterConnection(Context, device);
        logger.LogInformation("Paired {Kind} device {DeviceId} connected to /hubs/node.", kind, deviceId);
        if (kind == NodeDeviceKind.Personal)
            await chatNotifier.NotifyDevicesChangedAsync(personId, Context.ConnectionAborted);
        else if (kind == NodeDeviceKind.WorkspaceHost)
            await NotifyOrgAdminsDevicesChangedAsync(orgId, Context.ConnectionAborted);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var personId = registry.OnDisconnected(Context.ConnectionId);
        if (TryGetClaims(out _, out _, out var orgId, out var kind))
        {
            if (personId is { } pid && kind == NodeDeviceKind.Personal)
                await chatNotifier.NotifyDevicesChangedAsync(pid, CancellationToken.None);
            else if (kind == NodeDeviceKind.WorkspaceHost)
                await NotifyOrgAdminsDevicesChangedAsync(orgId, CancellationToken.None);
        }
        else if (personId is { } pid)
        {
            await chatNotifier.NotifyDevicesChangedAsync(pid, CancellationToken.None);
        }
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Called by <c>meshstead-node</c> right after connect to advertise coarse non-secret posture and OS metadata.</summary>
    public async Task Hello(NodeHello hello)
    {
        if (hello is null || hello.ProtocolVersion != NodeLimits.ProtocolVersion
            || !TryGetClaims(out var deviceId, out _, out var orgId, out var kind))
        {
            Context.Abort();
            return;
        }

        if (kind == NodeDeviceKind.LanBridge)
        {
            if (hello.Profile != NodeDeviceProfile.LanBridge
                || hello.Posture.Profile != NodeDeviceProfile.LanBridge
                || hello.Posture.Files != NodeFilesPosture.Off
                || hello.Posture.Shell != NodeShellPosture.Off
                || hello.Posture.Screen != NodeScreenPosture.Off
                || hello.Posture.Cua != NodeCuaPosture.Off
                || hello.Posture.AllowedRootCount != 0
                || hello.Posture.LocalMcpServerCount != 0
                || (hello.WorkspaceRoots is { Count: > 0 })
                || (hello.Agents is { Count: > 0 })
                || (hello.Capabilities is not null && hello.Capabilities.Any(NodeAccess.IsDeviceToolName)))
            {
                logger.LogWarning("LAN bridge {DeviceId} advertised disallowed desktop posture or personal MCP servers; aborting.", deviceId);
                Context.Abort();
                return;
            }
        }
        else if (kind == NodeDeviceKind.WorkspaceHost)
        {
            if (hello.Profile != NodeDeviceProfile.WorkspaceHost
                || hello.Posture.Profile != NodeDeviceProfile.WorkspaceHost
                || hello.Posture.Files != NodeFilesPosture.Off
                || hello.Posture.Shell != NodeShellPosture.Off
                || hello.Posture.Screen != NodeScreenPosture.Off
                || hello.Posture.Cua != NodeCuaPosture.Off
                || hello.Posture.AllowedRootCount != 0
                || hello.Posture.LocalMcpServerCount != 0
                || (hello.McpServers is { Count: > 0 })
                || (hello.BridgeServices is { Count: > 0 })
                || (hello.Capabilities is not null && hello.Capabilities.Any(NodeAccess.IsDeviceToolName)))
            {
                logger.LogWarning("WorkspaceHost {DeviceId} advertised disallowed desktop posture, local MCP servers, or bridge services; aborting.", deviceId);
                Context.Abort();
                return;
            }
        }
        else if (hello.Profile is NodeDeviceProfile.LanBridge or NodeDeviceProfile.WorkspaceHost
            || hello.Posture.Profile is NodeDeviceProfile.LanBridge or NodeDeviceProfile.WorkspaceHost)
        {
            logger.LogWarning("Personal device {DeviceId} advertised non-Personal profile {Profile}; aborting.", deviceId, hello.Profile);
            Context.Abort();
            return;
        }

        var personId = registry.RecordHello(Context.ConnectionId, hello);

        try
        {
            await using var write = store.LightweightSession();
            write.Patch<UserDevice>(d => d.Id == deviceId && d.RevokedAt == null)
                .Set(d => d.Os, Truncate(hello.Os, 120))
                .Set(d => d.Arch, Truncate(hello.Arch, 32))
                .Set(d => d.ClientVersion, Truncate(hello.ClientVersion, 40))
                .Set(d => d.LastSeenAt, clock.GetUtcNow());
            await write.SaveChangesAsync(Context.ConnectionAborted);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Best-effort device metadata update failed for {DeviceId}.", deviceId);
        }

        if (kind == NodeDeviceKind.Personal && personId is { } ownerPersonId)
        {
            var sanitizedAgents = NodeConnectionRegistry.SanitizeAdvertisedAcpAgents(hello.Agents);
            await SyncPersonalAcpAgentsAsync(deviceId, ownerPersonId, sanitizedAgents, Context.ConnectionAborted);
        }
        else if (kind == NodeDeviceKind.WorkspaceHost)
        {
            var sanitizedAgents = NodeConnectionRegistry.SanitizeAdvertisedAcpAgents(hello.Agents);
            await SyncWorkspaceHostAcpAgentsAsync(deviceId, orgId, sanitizedAgents, Context.ConnectionAborted);
        }

        if (personId is { } pid && kind == NodeDeviceKind.Personal)
            await chatNotifier.NotifyDevicesChangedAsync(pid, Context.ConnectionAborted);
        else if (kind == NodeDeviceKind.WorkspaceHost)
            await NotifyOrgAdminsDevicesChangedAsync(orgId, Context.ConnectionAborted);
    }

    /// <summary>Interim status update from <c>meshstead-node</c> (e.g. awaiting local approval).</summary>
    public Task ReportToolStatus(NodeToolStatusUpdate update)
    {
        if (update is null || string.IsNullOrWhiteSpace(update.CallKey))
            return Task.CompletedTask;
        return registry.ReportStatusAsync(Context.ConnectionId, update);
    }

    /// <summary>Bounded Base64 PNG chunk uploaded by <c>meshstead-node</c> for an active <c>device_screenshot</c> call.</summary>
    public Task ReportToolChunk(NodeToolChunk chunk)
    {
        if (chunk is null || string.IsNullOrWhiteSpace(chunk.CallKey))
            return Task.CompletedTask;
        registry.RecordCallChunk(Context.ConnectionId, chunk);
        return Task.CompletedTask;
    }

    /// <summary>Terminal tool execution result returned from <c>meshstead-node</c>.</summary>
    public Task ReportToolResult(NodeToolResponse response)
    {
        if (response is null || string.IsNullOrWhiteSpace(response.CallKey))
            return Task.CompletedTask;
        registry.CompleteCall(Context.ConnectionId, response);
        return Task.CompletedTask;
    }

    /// <summary>Incremental streaming event emitted by <c>meshstead-node</c> for an active <c>acp_turn</c> call.</summary>
    public Task ReportAcpEvent(NodeAcpStreamEvent ev)
    {
        if (ev is null || string.IsNullOrWhiteSpace(ev.CallKey))
            return Task.CompletedTask;
        return registry.ReportAcpEventAsync(Context.ConnectionId, ev);
    }

    /// <summary>
    /// Inbound loopback MCP tool call emitted by <c>meshstead-node</c> for an active <c>acp_turn</c> call.
    /// Verifies caller <c>deviceId</c> owns the active turn and returns the result via <c>DeliverAcpLoopbackToolResult</c>.
    /// </summary>
    public async Task InvokeAcpLoopbackTool(NodeAcpLoopbackToolCallRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.CallKey) || string.IsNullOrWhiteSpace(request.RequestId))
            return;

        var result = await registry.InvokeAcpLoopbackToolAsync(
            Context.ConnectionId,
            request,
            Context.ConnectionAborted);

        try
        {
            await Clients.Caller.SendAsync(
                NodeHubMethods.DeliverAcpLoopbackToolResult,
                result,
                Context.ConnectionAborted);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to deliver loopback MCP tool result for call {CallKey}, request {RequestId}.", request.CallKey, request.RequestId);
        }
    }

    private async Task SyncWorkspaceHostAcpAgentsAsync(
        Guid deviceId,
        Guid orgId,
        IReadOnlyList<NodeAdvertisedAgent> advertised,
        CancellationToken ct)
    {
        try
        {
            await using var session = store.LightweightSession();
            var batch = session.CreateBatchQuery();
            var deviceRead = UserDeviceStore.FindById(batch, deviceId);
            var orgRead = batch.Load<Organization>(orgId);
            var existingForOrgRead = batch.Query<AgentDefinition>()
                .Where(a => a.OrgId == orgId
                    && a.OwnerPersonId == null
                    && a.Runtime == AgentRuntimeKind.ExternalAcp)
                .ToList();
            await batch.Execute(ct);

            var device = UserDeviceStore.FilterWorkspaceHost(await deviceRead, orgId);
            var org = await orgRead;
            if (device is null || org is not { AllowWorkspaceHosts: true, AllowExternalNodeAgents: true })
                return;

            var existingById = (await existingForOrgRead).ToDictionary(a => a.Id, StringComparer.Ordinal);
            var activeIds = new HashSet<string>(StringComparer.Ordinal);
            var now = clock.GetUtcNow();
            var dirty = false;

            foreach (var adv in advertised)
            {
                var agentId = ExternalAgentIds.ForWorkspaceHost(device.Id, adv.Slug);
                activeIds.Add(agentId);

                if (existingById.TryGetValue(agentId, out var existing))
                {
                    if (existing.External is not null && existing.External.DeviceId != device.Id)
                        continue;

                    var nextExt = new ExternalAgentConfig(
                        device.Id,
                        device.Name,
                        adv.Slug,
                        adv.Preset,
                        adv.DefaultRootAlias,
                        existing.External?.LoopbackMcpTools,
                        existing.External?.EnableLoopbackMcp ?? true);

                    if (existing.ArchivedAt is not null
                        || existing.Provider != "external-acp"
                        || existing.Model != adv.Preset
                        || existing.External != nextExt)
                    {
                        existing.ArchivedAt = null;
                        existing.Provider = "external-acp";
                        existing.Model = adv.Preset;
                        existing.External = nextExt;
                        session.Store(existing);
                        dirty = true;
                    }
                }
                else
                {
                    var created = new AgentDefinition
                    {
                        Id = agentId,
                        OrgId = device.OrgId,
                        OwnerPersonId = null,
                        DisplayName = adv.DisplayName,
                        Soul = "",
                        Provider = "external-acp",
                        Model = adv.Preset,
                        Runtime = AgentRuntimeKind.ExternalAcp,
                        External = new ExternalAgentConfig(
                            device.Id,
                            device.Name,
                            adv.Slug,
                            adv.Preset,
                            adv.DefaultRootAlias),
                        ArchivedAt = null,
                    };
                    session.Store(created);
                    dirty = true;
                }
            }

            foreach (var existing in existingById.Values)
            {
                if (existing.External?.DeviceId == device.Id
                    && existing.ArchivedAt is null
                    && !activeIds.Contains(existing.Id))
                {
                    existing.ArchivedAt = now;
                    session.Store(existing);
                    dirty = true;
                }
            }

            if (dirty)
                await session.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync advertised ACP agents for workspace host {DeviceId}.", deviceId);
        }
    }

    private async Task NotifyOrgAdminsDevicesChangedAsync(Guid orgId, CancellationToken ct)
    {
        try
        {
            await using var query = store.QuerySession();
            var adminIds = await query.Query<Person>()
                .Where(p => p.OrgId == orgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
                .Select(p => p.Id)
                .ToListAsync(ct);
            await chatNotifier.NotifyPeopleDevicesChangedAsync(adminIds, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not notify org admins of WorkspaceHost change for org {OrgId}.", orgId);
        }
    }

    private async Task SyncPersonalAcpAgentsAsync(
        Guid deviceId,
        Guid ownerPersonId,
        IReadOnlyList<NodeAdvertisedAgent> advertised,
        CancellationToken ct)
    {
        try
        {
            await using var session = store.LightweightSession();
            var device = await new UserDeviceStore(session).FindByIdAsync(deviceId, ct);
            if (device is null || device.Kind != NodeDeviceKind.Personal || device.RevokedAt is not null || device.PersonId != ownerPersonId)
                return;

            var batch = session.CreateBatchQuery();
            var orgRead = batch.Load<Organization>(device.OrgId);
            var personRead = batch.Load<Person>(device.PersonId);
            var existingForDeviceRead = batch.Query<AgentDefinition>()
                .Where(a => a.OrgId == device.OrgId
                    && a.OwnerPersonId == device.PersonId
                    && a.Runtime == AgentRuntimeKind.ExternalAcp)
                .ToList();
            await batch.Execute(ct);

            var org = await orgRead;
            var person = await personRead;
            if (org is not { AllowPersonalDevices: true, AllowExternalNodeAgents: true }
                || person is not { DisabledAt: null }
                || person.OrgId != device.OrgId)
            {
                return;
            }

            var existingById = (await existingForDeviceRead).ToDictionary(a => a.Id, StringComparer.Ordinal);
            var activeIds = new HashSet<string>(StringComparer.Ordinal);
            var now = clock.GetUtcNow();
            var dirty = false;

            foreach (var adv in advertised)
            {
                var agentId = ExternalAgentIds.ForPersonalNode(device.Id, adv.Slug);
                activeIds.Add(agentId);

                if (existingById.TryGetValue(agentId, out var existing))
                {
                    if (existing.External is not null && existing.External.DeviceId != device.Id)
                        continue;

                    var nextExt = new ExternalAgentConfig(
                        device.Id,
                        device.Name,
                        adv.Slug,
                        adv.Preset,
                        adv.DefaultRootAlias,
                        existing.External?.LoopbackMcpTools,
                        existing.External?.EnableLoopbackMcp ?? true);

                    if (existing.ArchivedAt is not null
                        || existing.Provider != "external-acp"
                        || existing.Model != adv.Preset
                        || existing.External != nextExt)
                    {
                        existing.ArchivedAt = null;
                        existing.Provider = "external-acp";
                        existing.Model = adv.Preset;
                        existing.External = nextExt;
                        session.Store(existing);
                        dirty = true;
                    }
                }
                else
                {
                    var created = new AgentDefinition
                    {
                        Id = agentId,
                        OrgId = device.OrgId,
                        OwnerPersonId = device.PersonId,
                        DisplayName = adv.DisplayName,
                        Soul = "",
                        Provider = "external-acp",
                        Model = adv.Preset,
                        Runtime = AgentRuntimeKind.ExternalAcp,
                        External = new ExternalAgentConfig(
                            device.Id,
                            device.Name,
                            adv.Slug,
                            adv.Preset,
                            adv.DefaultRootAlias),
                        ArchivedAt = null,
                    };
                    session.Store(created);
                    dirty = true;
                }
            }

            foreach (var existing in existingById.Values)
            {
                if (existing.External?.DeviceId == device.Id
                    && existing.ArchivedAt is null
                    && !activeIds.Contains(existing.Id))
                {
                    existing.ArchivedAt = now;
                    session.Store(existing);
                    dirty = true;
                }
            }

            if (dirty)
                await session.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync advertised ACP agents for device {DeviceId}.", deviceId);
        }
    }

    private bool TryGetClaims(out Guid deviceId, out Guid personId, out Guid orgId, out NodeDeviceKind kind)
    {
        deviceId = Guid.Empty;
        personId = Guid.Empty;
        orgId = Guid.Empty;
        kind = NodeDeviceKind.Personal;
        var user = Context.User;
        if (user is null) return false;
        var kindStr = user.FindFirst(NodeTokenAuthenticationHandler.NodeKindClaim)?.Value;
        if (!string.IsNullOrEmpty(kindStr) && !Enum.TryParse(kindStr, out kind))
            return false;

        return Guid.TryParse(user.FindFirst(NodeTokenAuthenticationHandler.NodeDeviceIdClaim)?.Value, out deviceId)
            && Guid.TryParse(user.FindFirst(NodeTokenAuthenticationHandler.NodePersonIdClaim)?.Value, out personId)
            && Guid.TryParse(user.FindFirst(NodeTokenAuthenticationHandler.NodeOrgIdClaim)?.Value, out orgId);
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
