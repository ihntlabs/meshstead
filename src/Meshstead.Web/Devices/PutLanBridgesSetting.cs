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

public sealed record LanBridgesSettingRequest(bool? AllowLanBridges);

public sealed record LanBridgesSettingView(bool AllowLanBridges);

public static class PutLanBridgesSettingEndpoint
{
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    public static ProblemDetails Validate(LanBridgesSettingRequest? cmd)
    {
        if (cmd?.AllowLanBridges is null)
            return Refusals.BadRequest("Specify whether LAN bridges are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/lan-bridges")]
    public static (LanBridgesSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        LanBridgesSettingRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        TimeProvider clock)
    {
        var next = cmd.AllowLanBridges!.Value;
        if (org.AllowLanBridges == next)
        {
            return (
                new LanBridgesSettingView(org.AllowLanBridges),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowLanBridges = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.LanBridgesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        if (!next)
        {
            var orgId = org.Id;
            httpContext.Response.OnCompleted(() =>
            {
                registry.AbortOrgBridges(orgId);
                return Task.CompletedTask;
            });
            outgoing.Add(new OrgLanBridgesDisabled(org.Id));
        }

        return (
            new LanBridgesSettingView(org.AllowLanBridges),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
