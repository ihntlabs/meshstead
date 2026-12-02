using Marten;
using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Delivery;

public sealed record SyncPushDeviceRequest(string Endpoint)
{
    public override string ToString() => nameof(SyncPushDeviceRequest);
}

public sealed record SyncPushDeviceResponse(string Status, Guid? DeviceId = null);

public static class SyncPushDeviceEndpoint
{
    public static async Task<(ProblemDetails, PushDevice?, MeshsteadUser?)> LoadAsync(
        SyncPushDeviceRequest req,
        [NotBody] Person caller,
        IDocumentSession session,
        UserManager<MeshsteadUser> users,
        CancellationToken ct)
    {
        if (req is null) return (Refusals.BadRequest("Push endpoint is required."), null, null);
        if (!PushEndpointPolicy.TryValidate(req.Endpoint, out _, out var err))
            return (Refusals.BadRequest(err ?? "Invalid push endpoint."), null, null);

        var (problem, login) = await SignIns.LoadLoginAsync(caller, users);
        if (problem.Status is not null) return (problem, null, null);

        var device = await session.LoadAsync<PushDevice>(DeliveryIds.DeviceId(req.Endpoint.Trim()), ct);
        return (WolverineContinue.NoProblems, device, login);
    }

    [WolverinePost("/api/me/push/devices/sync")]
    public static (SyncPushDeviceResponse, IStorageAction<PushDevice>) Post(
        SyncPushDeviceRequest req,
        [NotBody] Person caller,
        [NotBody] PushDevice? device,
        [NotBody] MeshsteadUser login,
        TimeProvider clock)
    {
        if (device is null)
            return (new SyncPushDeviceResponse("unknown"), Storage.Nothing<PushDevice>());

        if (device.PersonId != caller.Id || device.OrgId != caller.OrgId)
            return (new SyncPushDeviceResponse("other-person"), Storage.Delete(device));

        device.LastSeenAt = clock.GetUtcNow();
        if (!string.IsNullOrEmpty(login.SecurityStamp))
            device.SecurityStamp = login.SecurityStamp;

        return (new SyncPushDeviceResponse("active", device.Id), Storage.Update(device));
    }
}
