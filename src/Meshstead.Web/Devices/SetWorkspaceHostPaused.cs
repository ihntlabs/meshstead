using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public static class SetWorkspaceHostPausedEndpoint
{
    public static async Task<(ProblemDetails, UserDevice?, IReadOnlyList<Guid>)> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var hostRead = UserDeviceStore.FindById(batch, deviceId);
        var adminsRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
            .Select(p => p.Id)
            .ToList();
        await batch.Execute(ct);

        var host = UserDeviceStore.FilterWorkspaceHost(await hostRead, caller.OrgId);
        return host is null
            ? (Refusals.NotFound(), null, [])
            : (WolverineContinue.NoProblems, host, await adminsRead);
    }

    public static ProblemDetails Validate(SetDevicePausedRequest? cmd) =>
        cmd is null ? Refusals.BadRequest("Request body is required.") : WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/workspace-hosts/{deviceId:guid}/paused")]
    public static async Task<DevicePausedView> Put(
        SetDevicePausedRequest cmd,
        [NotBody] UserDevice host,
        [NotBody] IReadOnlyList<Guid> adminIds,
        NodeConnectionRegistry registry,
        INodeBridge nodeBridge,
        HubNodeApprovalNotifier notifier,
        CancellationToken ct)
    {
        registry.SetPaused(host.Id, cmd.Paused);
        if (cmd.Paused)
            await nodeBridge.CancelForDeviceAsync(host.Id, "Workspace host paused by admin.", ct);
        await notifier.NotifyPeopleDevicesChangedAsync(adminIds, ct);
        return new DevicePausedView(host.Id, cmd.Paused);
    }
}
