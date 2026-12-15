using Meshstead.Devices;
using Meshstead.Messages;
using Wolverine.Marten;

namespace Meshstead.Web.Devices;

/// <summary>Hourly expiry sweep deleting expired <see cref="DevicePairingCode"/> documents.</summary>
public static class SweepExpiredDevicePairingCodesHandler
{
    public static IMartenOp Handle(SweepExpiredDevicePairingCodes m) =>
        MartenOps.DeleteWhere<DevicePairingCode>(c => c.ExpiresAt <= m.Occurrence);
}

/// <summary>Cuts all live <c>/hubs/node</c> connections for an org when personal devices are disabled.</summary>
public static class OrgPersonalDevicesDisabledHandler
{
    public static void Handle(OrgPersonalDevicesDisabled m, NodeConnectionRegistry registry) =>
        registry.AbortOrg(m.OrgId);
}

/// <summary>Cuts all live LAN bridge <c>/hubs/node</c> connections for an org when LAN bridges are disabled.</summary>
public static class OrgLanBridgesDisabledHandler
{
    public static void Handle(OrgLanBridgesDisabled m, NodeConnectionRegistry registry) =>
        registry.AbortOrgBridges(m.OrgId);
}

/// <summary>Cuts the live <c>/hubs/node</c> connection for a revoked paired device.</summary>
public static class UserDeviceRevokedHandler
{
    public static void Handle(UserDeviceRevoked m, NodeConnectionRegistry registry) =>
        registry.AbortDevice(m.DeviceId);
}
