using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Devices;

public static class RevokeDeviceEndpoint
{
    public static async Task<(ProblemDetails, UserDevice?, IReadOnlyList<WorkspaceBinding>)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        UserDeviceStore devices,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var device = await devices.FindOwnedAsync(caller.OrgId, caller.Id, deviceId, ct);
        if (device is null)
            return (Refusals.NotFound(), null, []);

        var deviceBindings = await bindings.ListByDeviceAsync(caller.OrgId, deviceId, ct);
        return (WolverineContinue.NoProblems, device, deviceBindings);
    }

    [WolverineDelete("/api/me/devices/{deviceId:guid}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete(
        [NotBody] UserDevice device,
        [NotBody] IReadOnlyList<WorkspaceBinding> deviceBindings,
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

        List<IMartenOp> ops = [MartenOps.Update(device)];
        OutgoingMessages outgoing = [new UserDeviceRevoked(device.OrgId, device.PersonId, device.Id)];
        foreach (var b in deviceBindings)
        {
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
            outgoing.Add(new CleanupNodeWorkspace(
                b.OrgId,
                b.OwnerPersonId,
                b.DeviceId,
                b.WorkspaceKey,
                (int)b.TargetKind,
                b.RootAlias));
        }

        return (ops, outgoing);
    }
}
