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

public sealed record DirectNodeWorkspacesSettingRequest(bool? AllowDirectNodeWorkspaces);

/// <summary>Admin response carrying only the boolean switch (no user-named strings, per <c>AdminAnswerTests</c>).</summary>
public sealed record DirectNodeWorkspacesSettingView(bool AllowDirectNodeWorkspaces);

public static class PutDirectNodeWorkspacesEndpoint
{
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    public static ProblemDetails Validate(DirectNodeWorkspacesSettingRequest? cmd)
    {
        if (cmd?.AllowDirectNodeWorkspaces is null)
            return Refusals.BadRequest("Specify whether direct node workspaces are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/direct-node-workspaces")]
    public static (DirectNodeWorkspacesSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        DirectNodeWorkspacesSettingRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var next = cmd.AllowDirectNodeWorkspaces!.Value;
        var changed = org.AllowDirectNodeWorkspaces != next;
        if (!changed)
        {
            return (
                new DirectNodeWorkspacesSettingView(org.AllowDirectNodeWorkspaces),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowDirectNodeWorkspaces = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.PersonalDevicesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        if (!next)
            outgoing.Add(new OrgDirectNodeWorkspacesDisabled(org.Id));

        return (
            new DirectNodeWorkspacesSettingView(org.AllowDirectNodeWorkspaces),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
