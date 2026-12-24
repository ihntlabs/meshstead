using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.WorkspaceBindings;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace Meshstead.Web.Devices;

/// <summary>Hourly expiry sweep deleting expired <see cref="DevicePairingCode"/> documents.</summary>
public static class SweepExpiredDevicePairingCodesHandler
{
    public static IMartenOp Handle(SweepExpiredDevicePairingCodes m) =>
        MartenOps.DeleteWhere<DevicePairingCode>(c => c.ExpiresAt <= m.Occurrence);
}

/// <summary>
/// Cuts all live <c>/hubs/node</c> connections for an org when personal devices are disabled,
/// deletes every <see cref="WorkspaceBinding"/> and <see cref="ExternalAgentSession"/> in the org,
/// archives personal bridged ACP agents, and enqueues async node cleanup.
/// </summary>
public static class OrgPersonalDevicesDisabledHandler
{
    [Transactional]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Handle(
        OrgPersonalDevicesDisabled m,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier chatNotifier,
        IQuerySession session,
        WorkspaceBindingStore bindings,
        ExternalAgentSessionStore externalSessions,
        TimeProvider clock,
        CancellationToken ct)
    {
        registry.AbortOrg(m.OrgId);

        var peopleIds = await session.Query<Person>()
            .Where(p => p.OrgId == m.OrgId)
            .Select(p => p.Id)
            .ToListAsync(ct);

        List<IMartenOp> ops = [];
        OutgoingMessages outgoing = [];
        foreach (var personId in peopleIds)
        {
            var rows = await bindings.ListByOwnerAsync(m.OrgId, personId, ct);
            foreach (var b in rows)
            {
                ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
                outgoing.Add(new CleanupNodeWorkspace(
                    b.OrgId,
                    b.OwnerPersonId,
                    b.DeviceId,
                    b.WorkspaceKey,
                    (int)b.TargetKind,
                    b.RootAlias));
            }
        }

        var affectedOwners = await ArchivePersonalAcpAgentsAndSessionsAsync(
            session,
            externalSessions,
            m.OrgId,
            deviceId: null,
            clock.GetUtcNow(),
            ops,
            ct);
        foreach (var ownerId in affectedOwners)
            await chatNotifier.NotifyDevicesChangedAsync(ownerId, CancellationToken.None);

        return (ops, outgoing);
    }

    internal static async Task<IReadOnlyList<Guid>> ArchivePersonalAcpAgentsAndSessionsAsync(
        IQuerySession session,
        ExternalAgentSessionStore externalSessions,
        Guid orgId,
        Guid? deviceId,
        DateTimeOffset now,
        List<IMartenOp> ops,
        CancellationToken ct,
        bool includeOrgShared = false)
    {
        var candidates = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == orgId
                && a.Runtime == AgentRuntimeKind.ExternalAcp
                && a.ArchivedAt == null)
            .ToListAsync(ct);

        var affectedOwners = new HashSet<Guid>();
        foreach (var agent in candidates)
        {
            if (agent.OwnerPersonId is null && !includeOrgShared)
                continue;
            if (deviceId is { } targetDevice && agent.External?.DeviceId != targetDevice)
                continue;

            agent.ArchivedAt = now;
            ops.Add(MartenOps.Store(agent));
            if (agent.OwnerPersonId is { } ownerId)
                affectedOwners.Add(ownerId);
        }

        var sessions = deviceId is { } did
            ? await externalSessions.ListByDeviceAsync(orgId, did, ct)
            : await externalSessions.ListByOrgAsync(orgId, ct);
        if (sessions.Count > 0)
            ops.AddRange(ExternalAgentSessionStore.DeleteOps(sessions));

        return [.. affectedOwners];
    }

    internal static async Task ArchiveOrgSharedAcpAgentsAndSessionsAsync(
        IQuerySession session,
        ExternalAgentSessionStore externalSessions,
        Guid orgId,
        Guid? deviceId,
        DateTimeOffset now,
        List<IMartenOp> ops,
        CancellationToken ct)
    {
        var candidates = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == orgId
                && a.Runtime == AgentRuntimeKind.ExternalAcp
                && a.OwnerPersonId == null
                && a.ArchivedAt == null)
            .ToListAsync(ct);

        var archivedAgentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in candidates)
        {
            if (deviceId is { } targetDevice && agent.External?.DeviceId != targetDevice)
                continue;

            agent.ArchivedAt = now;
            ops.Add(MartenOps.Store(agent));
            archivedAgentIds.Add(agent.Id);
        }

        if (deviceId is { } did)
        {
            var sessions = await externalSessions.ListByDeviceAsync(orgId, did, ct);
            if (sessions.Count > 0)
                ops.AddRange(ExternalAgentSessionStore.DeleteOps(sessions));
        }
        else if (archivedAgentIds.Count > 0)
        {
            var sessions = await externalSessions.ListByOrgAsync(orgId, ct);
            var matching = sessions.Where(s => archivedAgentIds.Contains(s.AgentId)).ToList();
            if (matching.Count > 0)
                ops.AddRange(ExternalAgentSessionStore.DeleteOps(matching));
        }
    }
}

/// <summary>
/// Archives all personal (<c>acp-*</c>) and org-shared (<c>wh-*</c>) bridged ACP <see cref="AgentDefinition"/> documents
/// and deletes all <see cref="ExternalAgentSession"/> rows for an org when <c>Organization.AllowExternalNodeAgents</c> is turned off.
/// </summary>
public static class OrgExternalNodeAgentsDisabledHandler
{
    [Transactional]
    public static async Task<IEnumerable<IMartenOp>> Handle(
        OrgExternalNodeAgentsDisabled m,
        IQuerySession session,
        ExternalAgentSessionStore externalSessions,
        HubNodeApprovalNotifier chatNotifier,
        TimeProvider clock,
        CancellationToken ct)
    {
        List<IMartenOp> ops = [];
        var affectedOwners = await OrgPersonalDevicesDisabledHandler.ArchivePersonalAcpAgentsAndSessionsAsync(
            session,
            externalSessions,
            m.OrgId,
            deviceId: null,
            clock.GetUtcNow(),
            ops,
            ct,
            includeOrgShared: true);

        var adminIds = await session.Query<Person>()
            .Where(p => p.OrgId == m.OrgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
            .Select(p => p.Id)
            .ToListAsync(ct);

        await chatNotifier.NotifyPeopleDevicesChangedAsync(affectedOwners.Concat(adminIds), CancellationToken.None);

        return ops;
    }
}

/// <summary>Cuts all live LAN bridge <c>/hubs/node</c> connections for an org when LAN bridges are disabled.</summary>
public static class OrgLanBridgesDisabledHandler
{
    public static void Handle(OrgLanBridgesDisabled m, NodeConnectionRegistry registry) =>
        registry.AbortOrgBridges(m.OrgId);
}

/// <summary>
/// Cuts all live headless <c>WorkspaceHost</c> sockets for an org when <c>Organization.AllowWorkspaceHosts</c> is turned off,
/// archives org-shared <c>wh-*</c> ACP agents, reverts <c>r-*</c> bindings targeting those hosts back to <c>ManagedSandbox</c>,
/// deletes their <see cref="ExternalAgentSession"/> rows, and notifies org admins.
/// </summary>
public static class OrgWorkspaceHostsDisabledHandler
{
    [Transactional]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Handle(
        OrgWorkspaceHostsDisabled m,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier chatNotifier,
        IQuerySession session,
        UserDeviceStore devices,
        WorkspaceBindingStore bindings,
        ExternalAgentSessionStore externalSessions,
        TimeProvider clock,
        CancellationToken ct)
    {
        registry.AbortOrgWorkspaceHosts(m.OrgId);

        var hosts = await devices.ListActiveWorkspaceHostsForOrgAsync(m.OrgId, ct);
        var hostIds = hosts.Select(h => h.Id).ToHashSet();

        List<IMartenOp> ops = [];
        OutgoingMessages outgoing = [];
        foreach (var hostId in hostIds)
        {
            var rows = await bindings.ListByDeviceAsync(m.OrgId, hostId, ct);
            foreach (var b in rows)
            {
                ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
                outgoing.Add(new CleanupNodeWorkspace(
                    b.OrgId,
                    b.OwnerPersonId,
                    b.DeviceId,
                    b.WorkspaceKey,
                    (int)b.TargetKind,
                    b.RootAlias));
            }
        }

        await OrgPersonalDevicesDisabledHandler.ArchiveOrgSharedAcpAgentsAndSessionsAsync(
            session,
            externalSessions,
            m.OrgId,
            deviceId: null,
            clock.GetUtcNow(),
            ops,
            ct);

        var adminIds = await session.Query<Person>()
            .Where(p => p.OrgId == m.OrgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
            .Select(p => p.Id)
            .ToListAsync(ct);
        await chatNotifier.NotifyPeopleDevicesChangedAsync(adminIds, CancellationToken.None);

        return (ops, outgoing);
    }
}

/// <summary>
/// Reverts all <see cref="WorkspaceTargetKind.SshHost"/> bindings in an org back to <c>ManagedSandbox</c>
/// when <c>Organization.AllowSshWorkspaces</c> is turned off. Never deletes remote host paths.
/// </summary>
public static class OrgSshWorkspacesDisabledHandler
{
    [Transactional]
    public static async Task<IEnumerable<IMartenOp>> Handle(
        OrgSshWorkspacesDisabled m,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var rows = await bindings.ListSshByOrgAsync(m.OrgId, ct);
        return [.. rows.Select(b => MartenOps.Delete<WorkspaceBinding>(b.Id))];
    }
}

/// <summary>
/// Reverts all personal (<c>p-*</c>) <see cref="WorkspaceTargetKind.SshHost"/> bindings in an org back to <c>ManagedSandbox</c>
/// when <c>Organization.AllowPersonalSshWorkspaces</c> is turned off. Org-shared (<c>r-*</c>) SSH bindings stay untouched.
/// </summary>
public static class OrgPersonalSshWorkspacesDisabledHandler
{
    [Transactional]
    public static async Task<IEnumerable<IMartenOp>> Handle(
        OrgPersonalSshWorkspacesDisabled m,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var rows = await bindings.ListPersonalSshByOrgAsync(m.OrgId, ct);
        return [.. rows.Select(b => MartenOps.Delete<WorkspaceBinding>(b.Id))];
    }
}

/// <summary>
/// Cuts the live <c>/hubs/node</c> connection for a revoked paired device, removes any remaining
/// <see cref="WorkspaceBinding"/> and <see cref="ExternalAgentSession"/> rows targeting it,
/// archives its personal bridged ACP agents, and enqueues async node cleanup.
/// </summary>
public static class UserDeviceRevokedHandler
{
    [Transactional]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Handle(
        UserDeviceRevoked m,
        NodeConnectionRegistry registry,
        IQuerySession session,
        WorkspaceBindingStore bindings,
        ExternalAgentSessionStore externalSessions,
        TimeProvider clock,
        CancellationToken ct)
    {
        registry.AbortDevice(m.DeviceId);

        var rows = await bindings.ListByDeviceAsync(m.OrgId, m.DeviceId, ct);
        List<IMartenOp> ops = [];
        OutgoingMessages outgoing = [];
        foreach (var b in rows)
        {
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
            outgoing.Add(new CleanupNodeWorkspace(
                b.OrgId,
                b.OwnerPersonId,
                b.DeviceId,
                b.WorkspaceKey,
                (int)b.TargetKind,
                b.RootAlias));
        }

        await OrgPersonalDevicesDisabledHandler.ArchivePersonalAcpAgentsAndSessionsAsync(
            session,
            externalSessions,
            m.OrgId,
            m.DeviceId,
            clock.GetUtcNow(),
            ops,
            ct,
            includeOrgShared: true);

        return (ops, outgoing);
    }
}

/// <summary>
/// Deletes all <see cref="WorkspaceTargetKind.NodeDirect"/> bindings in an org when direct node workspaces
/// are disabled, preserving <see cref="WorkspaceTargetKind.NodeWorktree"/> bindings intact.
/// </summary>
public static class OrgDirectNodeWorkspacesDisabledHandler
{
    [Transactional]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Handle(
        OrgDirectNodeWorkspacesDisabled m,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var rows = await bindings.ListDirectByOrgAsync(m.OrgId, ct);
        List<IMartenOp> ops = [];
        OutgoingMessages outgoing = [];
        foreach (var b in rows)
        {
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
            outgoing.Add(new CleanupNodeWorkspace(
                b.OrgId,
                b.OwnerPersonId,
                b.DeviceId,
                b.WorkspaceKey,
                (int)b.TargetKind,
                b.RootAlias));
        }

        return (ops, outgoing);
    }
}

/// <summary>
/// Best-effort asynchronous cleanup for an unbound or replaced node workspace: stops tracked background
/// processes and, solely for <see cref="WorkspaceTargetKind.NodeWorktree"/> or <see cref="WorkspaceTargetKind.NodeClone"/>,
/// removes the managed worktree or isolated clone.
/// Never deletes host files for <see cref="WorkspaceTargetKind.NodeDirect"/>.
/// </summary>
public static class CleanupNodeWorkspaceHandler
{
    public static async Task Handle(
        CleanupNodeWorkspace m,
        INodeBridge bridge,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Meshstead.Web.Devices.CleanupNodeWorkspace");
        var isWorktree = m.PreviousKind == (int)WorkspaceTargetKind.NodeWorktree;
        var isClone = m.PreviousKind == (int)WorkspaceTargetKind.NodeClone;

        var stopArgs = JsonSerializer.Serialize(
            new WsProcessStopWorkspaceArgs(m.WorkspaceKey),
            NodeProtocolJsonContext.Default.WsProcessStopWorkspaceArgs);
        var stopResult = await bridge.InvokeWorkspaceAsync(
            new NodeWorkspaceCallRequest(
                m.OrgId,
                m.OwnerPersonId,
                m.DeviceId,
                m.WorkspaceKey,
                RequireDirectAllowed: false,
                Tool: NodeWorkspaceToolNames.ProcessStopWorkspace,
                ArgumentsJson: stopArgs,
                IsLifecycleCleanup: true),
            ct);

        if (!stopResult.Ok)
        {
            logger.LogDebug(
                "Best-effort ws_process_stop_workspace skipped for device {DeviceId}, workspace {WorkspaceKey}: {Code} {Message}",
                m.DeviceId,
                m.WorkspaceKey,
                stopResult.ErrorCode,
                stopResult.ErrorMessage);
        }

        if (string.IsNullOrWhiteSpace(m.RootAlias) || (!isWorktree && !isClone))
            return;

        if (isClone)
        {
            var cloneRemoveArgs = JsonSerializer.Serialize(
                new WsCloneRemoveArgs(m.WorkspaceKey, m.RootAlias),
                NodeProtocolJsonContext.Default.WsCloneRemoveArgs);
            var cloneRemoveResult = await bridge.InvokeWorkspaceAsync(
                new NodeWorkspaceCallRequest(
                    m.OrgId,
                    m.OwnerPersonId,
                    m.DeviceId,
                    m.WorkspaceKey,
                    RequireDirectAllowed: false,
                    Tool: NodeWorkspaceToolNames.CloneRemove,
                    ArgumentsJson: cloneRemoveArgs,
                    IsLifecycleCleanup: true),
                ct);

            if (!cloneRemoveResult.Ok)
            {
                logger.LogDebug(
                    "Best-effort ws_clone_remove skipped for device {DeviceId}, workspace {WorkspaceKey}, root {RootAlias}: {Code} {Message}",
                    m.DeviceId,
                    m.WorkspaceKey,
                    m.RootAlias,
                    cloneRemoveResult.ErrorCode,
                    cloneRemoveResult.ErrorMessage);
            }
            return;
        }

        var removeArgs = JsonSerializer.Serialize(
            new WsWorktreeRemoveArgs(m.WorkspaceKey, m.RootAlias),
            NodeProtocolJsonContext.Default.WsWorktreeRemoveArgs);
        var removeResult = await bridge.InvokeWorkspaceAsync(
            new NodeWorkspaceCallRequest(
                m.OrgId,
                m.OwnerPersonId,
                m.DeviceId,
                m.WorkspaceKey,
                RequireDirectAllowed: false,
                Tool: NodeWorkspaceToolNames.WorktreeRemove,
                ArgumentsJson: removeArgs,
                IsLifecycleCleanup: true),
            ct);

        if (!removeResult.Ok)
        {
            logger.LogDebug(
                "Best-effort ws_worktree_remove skipped for device {DeviceId}, workspace {WorkspaceKey}, root {RootAlias}: {Code} {Message}",
                m.DeviceId,
                m.WorkspaceKey,
                m.RootAlias,
                removeResult.ErrorCode,
                removeResult.ErrorMessage);
        }
    }
}
