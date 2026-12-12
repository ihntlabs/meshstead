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

public sealed record PersonalDevicesSettingRequest(bool? AllowPersonalDevices);

/// <summary>Admin response carrying only the boolean switch (no user-named strings, per <c>AdminAnswerTests</c>).</summary>
public sealed record PersonalDevicesSettingView(bool AllowPersonalDevices);

public static class PutPersonalDevicesEndpoint
{
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    public static ProblemDetails Validate(PersonalDevicesSettingRequest? cmd)
    {
        if (cmd?.AllowPersonalDevices is null)
            return Refusals.BadRequest("Specify whether personal devices are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/personal-devices")]
    public static (PersonalDevicesSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        PersonalDevicesSettingRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        HttpContext httpContext,
        NodeConnectionRegistry registry,
        TimeProvider clock)
    {
        var next = cmd.AllowPersonalDevices!.Value;
        var changed = org.AllowPersonalDevices != next;
        if (!changed)
        {
            return (
                new PersonalDevicesSettingView(org.AllowPersonalDevices),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowPersonalDevices = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.PersonalDevicesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        if (!next)
        {
            var orgId = org.Id;
            httpContext.Response.OnCompleted(() =>
            {
                registry.AbortOrg(orgId);
                return Task.CompletedTask;
            });
            outgoing.Add(new OrgPersonalDevicesDisabled(org.Id));
        }

        return (
            new PersonalDevicesSettingView(org.AllowPersonalDevices),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
