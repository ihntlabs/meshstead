using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public static class RevokeDeviceEndpoint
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

    [WolverineDelete("/api/me/devices/{deviceId:guid}"), EmptyResponse]
    public static (Update<UserDevice>, OutgoingMessages) Delete(
        [NotBody] UserDevice device,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier notifier,
        TimeProvider clock)
    {
        device.RevokedAt = clock.GetUtcNow();
        var deviceId = device.Id;
        var personId = device.PersonId;
        httpContext.Response.OnCompleted(() =>
        {
            registry.AbortDevice(deviceId);
            return notifier.NotifyDevicesChangedAsync(personId, CancellationToken.None);
        });

        OutgoingMessages outgoing = [new UserDeviceRevoked(device.OrgId, device.PersonId, device.Id)];
        return (Storage.Update(device), outgoing);
    }
}
