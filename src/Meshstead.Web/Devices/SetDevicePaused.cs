using Meshstead.Devices;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public sealed record SetDevicePausedRequest(bool Paused);

public sealed record DevicePausedView(Guid Id, bool Paused);

public static class SetDevicePausedEndpoint
{
    public static async Task<(ProblemDetails, UserDevice?)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        UserDeviceStore devices,
        CancellationToken ct)
    {
        var device = await devices.FindOwnedAsync(caller.OrgId, caller.Id, deviceId, ct);
        return device is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, device);
    }

    public static ProblemDetails Validate(SetDevicePausedRequest? cmd) =>
        cmd is null ? Refusals.BadRequest("Request body is required.") : WolverineContinue.NoProblems;

    [WolverinePut("/api/me/devices/{deviceId:guid}/paused")]
    public static async Task<DevicePausedView> Put(
        SetDevicePausedRequest cmd,
        [NotBody] UserDevice device,
        NodeConnectionRegistry registry,
        INodeBridge nodeBridge,
        HubNodeApprovalNotifier notifier,
        CancellationToken ct)
    {
        registry.SetPaused(device.Id, cmd.Paused);
        if (cmd.Paused)
            await nodeBridge.CancelForDeviceAsync(device.Id, "Device paused by user.", ct);
        await notifier.NotifyDevicesChangedAsync(device.PersonId, ct);
        return new DevicePausedView(device.Id, cmd.Paused);
    }
}
