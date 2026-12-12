using Meshstead.Devices;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record RenameDeviceRequest(string Name);

public sealed record RenamedDeviceView(Guid Id, string Name, string Slug);

public static class RenameDeviceEndpoint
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

    public static ProblemDetails Validate(RenameDeviceRequest? cmd)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Name))
            return Refusals.BadRequest("Device name is required.");
        if (cmd.Name.Trim().Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Device name must be at most {UserDevice.MaxNameLength} characters.");
        return WolverineContinue.NoProblems;
    }

    [WolverinePatch("/api/me/devices/{deviceId:guid}")]
    public static (RenamedDeviceView, Update<UserDevice>) Patch(
        RenameDeviceRequest cmd,
        [NotBody] UserDevice device,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier notifier)
    {
        var trimmed = cmd.Name.Trim();
        device.Name = trimmed;
        registry.UpdateDeviceName(device.Id, trimmed);
        var personId = device.PersonId;
        httpContext.Response.OnCompleted(() => notifier.NotifyDevicesChangedAsync(personId, CancellationToken.None));
        return (new RenamedDeviceView(device.Id, trimmed, NodeCrypto.ToSlug(trimmed, device.Id)), Storage.Update(device));
    }
}
