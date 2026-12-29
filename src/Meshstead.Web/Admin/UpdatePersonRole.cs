using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>The body of <c>PUT /api/admin/people/{personId}/role</c>.</summary>
public sealed record UpdatePersonRole(OrgRole? Role);

/// <summary>The target person loaded by an admin person-lifecycle endpoint, distinct from <c>Person caller</c>.</summary>
public sealed record TargetPerson(Person Value);

/// <summary>How many active admins the org currently has.</summary>
public sealed record ActiveAdminCount(int Value);

public static class UpdatePersonRoleEndpoint
{
    public const string UnknownRoleTitle = "Unknown role.";
    public const string SelfDemoteTitle = "You cannot demote yourself.";
    public const string LastAdminTitle = "Cannot demote the last active admin.";
    public const string ErasedAccountTitle = "Cannot modify an erased account.";

    public static async Task<(ProblemDetails, TargetPerson?, ActiveAdminCount?)> LoadAsync(
        Guid personId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var target = await session.LoadAsync<Person>(personId, ct);
        if (target is null || target.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        var activeAdmins = await session.Query<Person>()
            .CountAsync(p => p.OrgId == caller.OrgId && p.Role == OrgRole.Admin && p.DisabledAt == null && p.ErasedAt == null, ct);

        return (WolverineContinue.NoProblems, new TargetPerson(target), new ActiveAdminCount(activeAdmins));
    }

    public static ProblemDetails Validate(
        UpdatePersonRole cmd,
        [NotBody] TargetPerson target,
        [NotBody] Person caller,
        [NotBody] ActiveAdminCount activeAdmins)
    {
        if (target.Value.ErasedAt is not null)
            return Refusals.Conflict(ErasedAccountTitle);

        if (cmd.Role is not (OrgRole.Admin or OrgRole.Member))
            return Refusals.BadRequest(UnknownRoleTitle);

        if (cmd.Role == OrgRole.Member && target.Value.Role == OrgRole.Admin)
        {
            if (target.Value.Id == caller.Id)
                return Refusals.Conflict(SelfDemoteTitle);
            if (target.Value.DisabledAt is null && activeAdmins.Value <= 1)
                return Refusals.Conflict(LastAdminTitle);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/people/{personId}/role"), EmptyResponse]
    public static IStorageAction<Person> Put(
        UpdatePersonRole cmd,
        [NotBody] TargetPerson target)
    {
        target.Value.Role = cmd.Role!.Value;
        return Storage.Store(target.Value);
    }
}
