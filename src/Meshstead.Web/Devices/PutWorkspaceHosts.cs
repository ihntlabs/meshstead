using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record PutWorkspaceHostsRequest(bool? AllowWorkspaceHosts);

/// <summary>Admin response carrying only the boolean switch (no user-named strings, per <c>AdminAnswerTests</c>).</summary>
public sealed record WorkspaceHostsSettingView(bool AllowWorkspaceHosts);

public sealed record LoadedWorkspaceHostsSetting(Organization Org, IReadOnlyList<Guid> AdminIds);

public static class PutWorkspaceHostsEndpoint
{
    public static async Task<LoadedWorkspaceHostsSetting> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var adminIdsRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
            .Select(p => p.Id)
            .ToList();
        await batch.Execute(ct);

        var org = await orgRead
            ?? throw new InvalidOperationException("The caller's org does not exist.");
        return new LoadedWorkspaceHostsSetting(org, await adminIdsRead);
    }

    public static ProblemDetails Validate(PutWorkspaceHostsRequest? cmd)
    {
        if (cmd?.AllowWorkspaceHosts is null)
            return Refusals.BadRequest("Specify whether workspace hosts are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/workspace-hosts")]
    public static (WorkspaceHostsSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        PutWorkspaceHostsRequest cmd,
        [NotBody] LoadedWorkspaceHostsSetting loaded,
        [NotBody] Person caller,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        HubNodeApprovalNotifier notifier,
        TimeProvider clock)
    {
        var org = loaded.Org;
        var next = cmd.AllowWorkspaceHosts!.Value;
        if (org.AllowWorkspaceHosts == next)
        {
            return (
                new WorkspaceHostsSettingView(org.AllowWorkspaceHosts),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowWorkspaceHosts = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.LanBridgesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        var orgId = org.Id;
        var notifyIds = loaded.AdminIds.ToArray();

        if (!next)
        {
            httpContext.Response.OnCompleted(async () =>
            {
                registry.AbortOrgWorkspaceHosts(orgId);
                await notifier.NotifyPeopleDevicesChangedAsync(notifyIds, CancellationToken.None);
            });
            outgoing.Add(new OrgWorkspaceHostsDisabled(org.Id));
        }
        else
        {
            httpContext.Response.OnCompleted(() =>
                notifier.NotifyPeopleDevicesChangedAsync(notifyIds, CancellationToken.None));
        }

        return (
            new WorkspaceHostsSettingView(org.AllowWorkspaceHosts),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
