using Meshstead.Delivery;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Delivery;

public sealed record RegisterPushDeviceRequest(string Endpoint, string P256dh, string Auth, string? Label)
{
    public override string ToString() => nameof(RegisterPushDeviceRequest);
}

public static class RegisterPushDeviceEndpoint
{
    public static async Task<(ProblemDetails, MeshsteadUser?)> LoadAsync(
        RegisterPushDeviceRequest req,
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users)
    {
        if (req is null) return (Refusals.BadRequest("Push subscription is required."), null);
        if (!PushEndpointPolicy.TryValidate(req.Endpoint, out _, out var err))
            return (Refusals.BadRequest(err ?? "Invalid push endpoint."), null);
        if (string.IsNullOrWhiteSpace(req.P256dh) || string.IsNullOrWhiteSpace(req.Auth))
            return (Refusals.BadRequest("Subscription encryption keys are required."), null);

        var (problem, login) = await SignIns.LoadLoginAsync(caller, users);
        if (problem.Status is not null) return (problem, null);
        if (string.IsNullOrEmpty(login!.SecurityStamp))
            return (Refusals.BadRequest("Sign-in session is missing a security stamp."), null);

        return (WolverineContinue.NoProblems, login);
    }

    [WolverinePost("/api/me/push/devices")]
    public static (PushDeviceView, Store<PushDevice>) Post(
        RegisterPushDeviceRequest req,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var endpoint = req.Endpoint.Trim();
        var device = new PushDevice
        {
            Id = DeliveryIds.DeviceId(endpoint),
            OrgId = caller.OrgId,
            PersonId = caller.Id,
            Endpoint = endpoint,
            P256dh = req.P256dh.Trim(),
            Auth = req.Auth.Trim(),
            Label = PushDevice.SanitizeLabel(req.Label),
            SecurityStamp = login.SecurityStamp!,
            AddedAt = now,
            LastSeenAt = now,
        };
        return (PushDeviceView.Of(device), Storage.Store(device));
    }
}
