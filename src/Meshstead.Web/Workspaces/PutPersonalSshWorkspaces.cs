using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.WorkspaceBindings;

public sealed record PutPersonalSshWorkspacesRequest(bool? AllowPersonalSshWorkspaces);

/// <summary>Admin response carrying only the boolean switch (no user-named strings, per <c>AdminAnswerTests</c>).</summary>
public sealed record PersonalSshWorkspacesSettingView(bool AllowPersonalSshWorkspaces);

public static class PutPersonalSshWorkspacesEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(PutPersonalSshWorkspacesRequest? cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (cmd?.AllowPersonalSshWorkspaces is null)
            return Refusals.BadRequest("Specify whether personal SSH remote workspaces are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/personal-ssh-workspaces")]
    public static (PersonalSshWorkspacesSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        PutPersonalSshWorkspacesRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var next = cmd.AllowPersonalSshWorkspaces!.Value;
        if (org.AllowPersonalSshWorkspaces == next)
        {
            return (
                new PersonalSshWorkspacesSettingView(org.AllowPersonalSshWorkspaces),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowPersonalSshWorkspaces = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.PersonalDevicesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        if (!next)
            outgoing.Add(new OrgPersonalSshWorkspacesDisabled(org.Id));

        return (
            new PersonalSshWorkspacesSettingView(org.AllowPersonalSshWorkspaces),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
