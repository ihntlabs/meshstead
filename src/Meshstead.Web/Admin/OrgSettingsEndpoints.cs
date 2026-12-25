using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record OrgSettingsView(
    Guid Id,
    string Name,
    bool AllowPersonalDevices = true,
    ProviderChoice? SkillReviewModel = null,
    bool AllowDirectNodeWorkspaces = true,
    bool AllowExternalNodeAgents = true,
    bool AllowSshWorkspaces = true,
    bool AllowPersonalSshWorkspaces = true);

public sealed record RenameOrgRequest(string Name);

public static class GetOrgSettingsEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/org")]
    public static OrgSettingsView Get([NotBody] Organization? org, [NotBody] Person caller) =>
        new(
            caller.OrgId,
            org?.Name ?? "",
            org?.AllowPersonalDevices ?? true,
            org?.SkillReviewModel,
            org?.AllowDirectNodeWorkspaces ?? true,
            org?.AllowExternalNodeAgents ?? true,
            org?.AllowSshWorkspaces ?? true,
            org?.AllowPersonalSshWorkspaces ?? true);
}

public static class PutOrgSettingsEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(RenameOrgRequest cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (Names.Invalid(cmd?.Name))
            return Refusals.BadRequest($"Organization name is required (up to {Names.MaxLength} characters).");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/org")]
    public static (OrgSettingsView, IStorageAction<Organization>, IStorageAction<OrgAudit>) Put(
        RenameOrgRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var trimmed = cmd.Name.Trim();
        if (string.Equals(org.Name, trimmed, StringComparison.Ordinal))
            return (new OrgSettingsView(org.Id, org.Name, org.AllowPersonalDevices, org.SkillReviewModel, org.AllowDirectNodeWorkspaces, org.AllowExternalNodeAgents, org.AllowSshWorkspaces, org.AllowPersonalSshWorkspaces), Storage.Nothing<Organization>(), Storage.Nothing<OrgAudit>());

        org.Name = trimmed;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.OrgRenamed, caller.Id, clock.GetUtcNow());
        return (new OrgSettingsView(org.Id, org.Name, org.AllowPersonalDevices, org.SkillReviewModel, org.AllowDirectNodeWorkspaces, org.AllowExternalNodeAgents, org.AllowSshWorkspaces, org.AllowPersonalSshWorkspaces), Storage.Update(org), Storage.Insert(audit));
    }
}
