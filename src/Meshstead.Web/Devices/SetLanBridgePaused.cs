using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public static class SetLanBridgePausedEndpoint
{
    public static async Task<(ProblemDetails, UserDevice?)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        UserDeviceStore devices,
        CancellationToken ct)
    {
        var bridge = await devices.FindActiveLanBridgeAsync(caller.OrgId, deviceId, ct);
        return bridge is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, bridge);
    }

    public static ProblemDetails Validate(SetDevicePausedRequest? cmd) =>
        cmd is null ? Refusals.BadRequest("Request body is required.") : WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/bridges/{deviceId:guid}/paused")]
    public static async Task<DevicePausedView> Put(
        SetDevicePausedRequest cmd,
        [NotBody] UserDevice bridge,
        NodeConnectionRegistry registry,
        INodeBridge nodeBridge,
        CancellationToken ct)
    {
        registry.SetPaused(bridge.Id, cmd.Paused);
        if (cmd.Paused)
            await nodeBridge.CancelForDeviceAsync(bridge.Id, "LAN bridge paused by admin.", ct);
        return new DevicePausedView(bridge.Id, cmd.Paused);
    }
}
