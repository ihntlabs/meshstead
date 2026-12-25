using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public static class RenameWorkspaceHostEndpoint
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

    public static ProblemDetails Validate(RenameDeviceRequest? cmd)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Name))
            return Refusals.BadRequest("Workspace host name is required.");
        if (cmd.Name.Trim().Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Workspace host name must be at most {UserDevice.MaxNameLength} characters.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePatch("/api/admin/workspace-hosts/{deviceId:guid}")]
    public static (RenamedDeviceView, Update<UserDevice>) Patch(
        RenameDeviceRequest cmd,
        [NotBody] UserDevice host,
        [NotBody] IReadOnlyList<Guid> adminIds,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier notifier)
    {
        var trimmed = cmd.Name.Trim();
        host.Name = trimmed;
        registry.UpdateDeviceName(host.Id, trimmed);
        var notifyIds = adminIds.ToArray();
        httpContext.Response.OnCompleted(() =>
            notifier.NotifyPeopleDevicesChangedAsync(notifyIds, CancellationToken.None));
        return (new RenamedDeviceView(host.Id, trimmed, NodeCrypto.ToSlug(trimmed, host.Id)), Storage.Update(host));
    }
}
