using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Hourly sweep deleting expired <c>DevicePairingCode</c> documents.</summary>
[MessageIdentity("meshstead.devices.sweep-expired-codes.v1")]
public sealed record SweepExpiredDevicePairingCodes(DateTimeOffset Occurrence)
{
    public const string ScheduleName = "SweepExpiredDevicePairingCodes";
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowPersonalDevices</c>,
/// cutting all active <c>/hubs/node</c> sockets for the organization on the durable <c>egress</c> queue.
/// </summary>
[MessageIdentity("meshstead.devices.org-disabled.v1")]
public sealed record OrgPersonalDevicesDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowLanBridges</c>,
/// cutting all active LAN bridge <c>/hubs/node</c> sockets for the organization on the durable <c>egress</c> queue.
/// </summary>
[MessageIdentity("meshstead.devices.org-lan-bridges-disabled.v1")]
public sealed record OrgLanBridgesDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that revokes a <c>UserDevice</c>,
/// immediately aborting any live <c>/hubs/node</c> socket for that device on the durable <c>egress</c> queue.
/// </summary>
[MessageIdentity("meshstead.devices.revoked.v1")]
public sealed record UserDeviceRevoked(Guid OrgId, Guid PersonId, Guid DeviceId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowDirectNodeWorkspaces</c>,
/// unbinding all <c>NodeDirect</c> workspaces for the organization while preserving <c>NodeWorktree</c> bindings.
/// </summary>
[MessageIdentity("meshstead.devices.org-direct-node-workspaces-disabled.v1")]
public sealed record OrgDirectNodeWorkspacesDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowExternalNodeAgents</c>,
/// archiving personal bridged ACP agents and removing stored <c>ExternalAgentSession</c> rows for the organization.
/// </summary>
[MessageIdentity("meshstead.devices.org-external-node-agents-disabled.v1")]
public sealed record OrgExternalNodeAgentsDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowWorkspaceHosts</c>,
/// disconnecting headless <c>WorkspaceHost</c> sockets and archiving org-shared <c>wh-*</c> ACP agents.
/// </summary>
[MessageIdentity("meshstead.devices.org-workspace-hosts-disabled.v1")]
public sealed record OrgWorkspaceHostsDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted when a node-backed workspace binding is removed or replaced so tracked background processes
/// (and any <c>NodeWorktree</c> checkout, never <c>NodeDirect</c> host files) are cleaned up asynchronously.
/// </summary>
[MessageIdentity("meshstead.workspaces.cleanup-node-workspace.v1")]
public sealed record CleanupNodeWorkspace(
    Guid OrgId,
    Guid OwnerPersonId,
    Guid DeviceId,
    string WorkspaceKey,
    int PreviousKind,
    string RootAlias)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowSshWorkspaces</c>,
/// unbinding all <c>SshHost</c> workspaces for the organization on the durable <c>egress</c> queue.
/// </summary>
[MessageIdentity("meshstead.workspaces.org-ssh-workspaces-disabled.v1")]
public sealed record OrgSshWorkspacesDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}

/// <summary>
/// Emitted in the same transaction that turns off <c>Organization.AllowPersonalSshWorkspaces</c>,
/// unbinding personal (<c>p-*</c>) <c>SshHost</c> workspaces for the organization on the durable <c>egress</c> queue.
/// </summary>
[MessageIdentity("meshstead.workspaces.personal-ssh-workspaces-disabled.v1")]
public sealed record OrgPersonalSshWorkspacesDisabled(Guid OrgId)
{
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}
