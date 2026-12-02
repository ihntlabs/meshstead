using Marten;
using Meshstead.Delivery;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Delivery;

public static class DeletePushDeviceEndpoint
{
    public static async Task<(ProblemDetails, PushDevice?)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var device = await session.LoadAsync<PushDevice>(deviceId, ct);
        if (device is null || device.OrgId != caller.OrgId || device.PersonId != caller.Id)
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, device);
    }

    [WolverineDelete("/api/me/push/devices/{deviceId}"), EmptyResponse]
    public static Delete<PushDevice> Delete([NotBody] PushDevice device) => Storage.Delete(device);
}
