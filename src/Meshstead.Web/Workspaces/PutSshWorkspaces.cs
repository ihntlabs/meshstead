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

public sealed record PutSshWorkspacesRequest(bool? AllowSshWorkspaces);

/// <summary>Admin response carrying only the boolean switch (no user-named strings, per <c>AdminAnswerTests</c>).</summary>
public sealed record SshWorkspacesSettingView(bool AllowSshWorkspaces);

public static class PutSshWorkspacesEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(PutSshWorkspacesRequest? cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (cmd?.AllowSshWorkspaces is null)
            return Refusals.BadRequest("Specify whether SSH remote workspaces are allowed.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/ssh-workspaces")]
    public static (SshWorkspacesSettingView, IStorageAction<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        PutSshWorkspacesRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var next = cmd.AllowSshWorkspaces!.Value;
        if (org.AllowSshWorkspaces == next)
        {
            return (
                new SshWorkspacesSettingView(org.AllowSshWorkspaces),
                Storage.Nothing<Organization>(),
                Storage.Nothing<OrgAudit>(),
                []);
        }

        org.AllowSshWorkspaces = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.LanBridgesToggled, caller.Id, clock.GetUtcNow());
        OutgoingMessages outgoing = [];
        if (!next)
            outgoing.Add(new OrgSshWorkspacesDisabled(org.Id));

        return (
            new SshWorkspacesSettingView(org.AllowSshWorkspaces),
            Storage.Update(org),
            Storage.Insert(audit),
            outgoing);
    }
}
