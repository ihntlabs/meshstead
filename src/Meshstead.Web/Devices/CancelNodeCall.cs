using Meshstead.Devices;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public sealed record CancelNodeCallRequest(string CallKey);

public static class CancelNodeCallEndpoint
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

    public static ProblemDetails Validate(CancelNodeCallRequest? cmd) =>
        cmd is null || string.IsNullOrWhiteSpace(cmd.CallKey)
            ? Refusals.BadRequest("Call key is required.")
            : WolverineContinue.NoProblems;

    [WolverinePost("/api/me/devices/{deviceId:guid}/calls/cancel"), EmptyResponse]
    public static Task Post(
        CancelNodeCallRequest cmd,
        [NotBody] UserDevice device,
        INodeBridge nodeBridge,
        CancellationToken ct) =>
        nodeBridge.CancelAsync(device.Id, cmd.CallKey.Trim(), "Cancelled by user.", ct);
}
