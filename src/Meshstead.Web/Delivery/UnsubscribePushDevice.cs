using Marten;
using Meshstead.Delivery;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Delivery;

public sealed record UnsubscribePushDeviceRequest(string Endpoint)
{
    public override string ToString() => nameof(UnsubscribePushDeviceRequest);
}

public static class UnsubscribePushDeviceEndpoint
{
    public static async Task<(ProblemDetails, PushDevice?)> LoadAsync(
        UnsubscribePushDeviceRequest req,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Endpoint))
            return (WolverineContinue.NoProblems, null);

        var device = await session.LoadAsync<PushDevice>(DeliveryIds.DeviceId(req.Endpoint.Trim()), ct);
        if (device is null || device.OrgId != caller.OrgId || device.PersonId != caller.Id)
            return (WolverineContinue.NoProblems, null);

        return (WolverineContinue.NoProblems, device);
    }

    [WolverinePost("/api/me/push/devices/unsubscribe"), EmptyResponse]
    public static IStorageAction<PushDevice> Post(UnsubscribePushDeviceRequest req, [NotBody] PushDevice? device) =>
        device is null ? Storage.Nothing<PushDevice>() : Storage.Delete(device);
}
