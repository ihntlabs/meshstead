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
