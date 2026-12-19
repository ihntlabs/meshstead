using System.Text.Json;
using Marten;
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
/// deletes every <see cref="WorkspaceBinding"/> in the org, and enqueues async node cleanup.
/// </summary>
public static class OrgPersonalDevicesDisabledHandler
{
    [Transactional]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Handle(
        OrgPersonalDevicesDisabled m,
        NodeConnectionRegistry registry,
        IQuerySession session,
        WorkspaceBindingStore bindings,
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

        return (ops, outgoing);
    }
}

/// <summary>Cuts all live LAN bridge <c>/hubs/node</c> connections for an org when LAN bridges are disabled.</summary>
public static class OrgLanBridgesDisabledHandler
{
    public static void Handle(OrgLanBridgesDisabled m, NodeConnectionRegistry registry) =>
        registry.AbortOrgBridges(m.OrgId);
}

/// <summary>
/// Cuts the live <c>/hubs/node</c> connection for a revoked paired device, removes any remaining
/// <see cref="WorkspaceBinding"/> rows targeting it, and enqueues async node cleanup.
/// </summary>
public static class UserDeviceRevokedHandler
{
    [Transactional]
    public static async Task<(IEnumerable<IMartenOp>, OutgoingMessages)> Handle(
        UserDeviceRevoked m,
        NodeConnectionRegistry registry,
        WorkspaceBindingStore bindings,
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
/// processes and, solely for <see cref="WorkspaceTargetKind.NodeWorktree"/>, removes the managed worktree.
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

        if (!isWorktree || string.IsNullOrWhiteSpace(m.RootAlias))
            return;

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
