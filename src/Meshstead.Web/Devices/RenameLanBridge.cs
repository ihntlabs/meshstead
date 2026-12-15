using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public static class RenameLanBridgeEndpoint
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

    public static ProblemDetails Validate(RenameDeviceRequest? cmd)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Name))
            return Refusals.BadRequest("Bridge name is required.");
        if (cmd.Name.Trim().Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Bridge name must be at most {UserDevice.MaxNameLength} characters.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePatch("/api/admin/bridges/{deviceId:guid}")]
    public static (RenamedDeviceView, Update<UserDevice>) Patch(
        RenameDeviceRequest cmd,
        [NotBody] UserDevice bridge,
        NodeConnectionRegistry registry)
    {
        var trimmed = cmd.Name.Trim();
        bridge.Name = trimmed;
        registry.UpdateDeviceName(bridge.Id, trimmed);
        return (new RenamedDeviceView(bridge.Id, trimmed, NodeCrypto.ToSlug(trimmed, bridge.Id)), Storage.Update(bridge));
    }
}
