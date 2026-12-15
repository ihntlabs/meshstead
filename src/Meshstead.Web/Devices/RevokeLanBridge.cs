using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public static class RevokeLanBridgeEndpoint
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

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/bridges/{deviceId:guid}"), EmptyResponse]
    public static (Update<UserDevice>, OutgoingMessages) Delete(
        [NotBody] UserDevice bridge,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        TimeProvider clock)
    {
        bridge.RevokedAt = clock.GetUtcNow();
        var bridgeId = bridge.Id;
        httpContext.Response.OnCompleted(() =>
        {
            registry.AbortDevice(bridgeId);
            return Task.CompletedTask;
        });

        OutgoingMessages outgoing = [new UserDeviceRevoked(bridge.OrgId, bridge.PersonId, bridge.Id)];
        return (Storage.Update(bridge), outgoing);
    }
}
