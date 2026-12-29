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
    bool AllowPersonalSshWorkspaces = true,
    int ToolOutputRetentionDays = Organization.DefaultToolOutputRetentionDays,
    int AuditRetentionDays = Organization.DefaultAuditRetentionDays)
{
    public static OrgSettingsView From(Guid orgId, Organization? org) => new(
        orgId,
        org?.Name ?? "",
        org?.AllowPersonalDevices ?? true,
        org?.SkillReviewModel,
        org?.AllowDirectNodeWorkspaces ?? true,
        org?.AllowExternalNodeAgents ?? true,
        org?.AllowSshWorkspaces ?? true,
        org?.AllowPersonalSshWorkspaces ?? true,
        org?.ToolOutputRetentionDays ?? Organization.DefaultToolOutputRetentionDays,
        org?.AuditRetentionDays ?? Organization.DefaultAuditRetentionDays);
}

public sealed record RenameOrgRequest(string Name);

public sealed record ToolOutputRetentionRequest(int? Days);

public sealed record ToolOutputRetentionView(int ToolOutputRetentionDays);

public sealed record AuditRetentionRequest(int? Days);

public sealed record AuditRetentionView(int AuditRetentionDays);

public static class GetOrgSettingsEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/org")]
    public static OrgSettingsView Get([NotBody] Organization? org, [NotBody] Person caller) =>
        OrgSettingsView.From(caller.OrgId, org);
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
            return (OrgSettingsView.From(org.Id, org), Storage.Nothing<Organization>(), Storage.Nothing<OrgAudit>());

        org.Name = trimmed;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.OrgRenamed, caller.Id, clock.GetUtcNow());
        return (OrgSettingsView.From(org.Id, org), Storage.Update(org), Storage.Insert(audit));
    }
}

public static class PutToolOutputRetentionEndpoint
{
    public const string InvalidRetentionMessage =
        "Tool output retention must be between 1 and 3,650 days, or 0 to keep until chat deletion.";

    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(ToolOutputRetentionRequest? cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (cmd?.Days is not { } days || days < 0 || days > Organization.MaxToolOutputRetentionDays)
            return Refusals.BadRequest(InvalidRetentionMessage);
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/org/tool-output-retention")]
    public static (ToolOutputRetentionView, IStorageAction<Organization>, IStorageAction<OrgAudit>) Put(
        ToolOutputRetentionRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var days = cmd.Days!.Value;
        var current = org.ToolOutputRetentionDays ?? Organization.DefaultToolOutputRetentionDays;
        if (days == current)
            return (new ToolOutputRetentionView(current), Storage.Nothing<Organization>(), Storage.Nothing<OrgAudit>());

        org.ToolOutputRetentionDays = days;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.ToolOutputRetentionUpdated, caller.Id, clock.GetUtcNow());
        return (new ToolOutputRetentionView(days), Storage.Update(org), Storage.Insert(audit));
    }
}

public static class PutAuditRetentionEndpoint
{
    public const string InvalidRetentionMessage =
        "Audit log retention must be between 1 and 3,650 days, or 0 to keep indefinitely.";

    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(AuditRetentionRequest? cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (cmd?.Days is not { } days || days < 0 || days > Organization.MaxAuditRetentionDays)
            return Refusals.BadRequest(InvalidRetentionMessage);
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/org/audit-retention")]
    public static (AuditRetentionView, IStorageAction<Organization>, IStorageAction<OrgAudit>) Put(
        AuditRetentionRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var days = cmd.Days!.Value;
        var current = org.AuditRetentionDays ?? Organization.DefaultAuditRetentionDays;
        if (days == current)
            return (new AuditRetentionView(current), Storage.Nothing<Organization>(), Storage.Nothing<OrgAudit>());

        org.AuditRetentionDays = days;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.AuditRetentionUpdated, caller.Id, clock.GetUtcNow());
        return (new AuditRetentionView(days), Storage.Update(org), Storage.Insert(audit));
    }
}
