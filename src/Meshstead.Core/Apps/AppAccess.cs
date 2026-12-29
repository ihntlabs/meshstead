using Meshstead.Orgs;

namespace Meshstead.Apps;

/// <summary>
/// Fail-closed Wall-1 visibility and mutation rules for <see cref="MeshsteadApp"/>.
/// Unknown callers, mismatched orgs, and missing groups are always denied.
/// </summary>
public static class AppAccess
{
    public static bool CanRead(MeshsteadApp app, PersonId person, OrgSnapshot org)
    {
        if (app.OrgId != org.Id.Value || !org.People.TryGetValue(person, out var role))
            return false;

        return app.ScopeKind switch
        {
            AppScopeKind.Personal => app.OwnerPersonId == person.Value,
            AppScopeKind.Group => app.OwnerPersonId == person.Value
                || role == OrgRole.Admin
                || app.GroupIds.Any(gid => IsInGroup(person, gid, org)),
            AppScopeKind.Org => true,
            _ => false,
        };
    }

    public static bool CanWriteData(MeshsteadApp app, PersonId person, OrgSnapshot org) =>
        CanManage(app, person, org) || (app.ViewersCanEditData && CanRead(app, person, org));

    public static bool CanManage(MeshsteadApp app, PersonId person, OrgSnapshot org)
    {
        if (app.OrgId != org.Id.Value || !org.People.TryGetValue(person, out var role))
            return false;

        return app.ScopeKind switch
        {
            AppScopeKind.Personal => app.OwnerPersonId == person.Value,
            AppScopeKind.Group => app.OwnerPersonId == person.Value
                || role == OrgRole.Admin
                || (org.GroupManagers is not null
                    && app.GroupIds.Any(gid => org.GroupManagers.TryGetValue(gid, out var managers) && managers.Contains(person))),
            AppScopeKind.Org => app.OwnerPersonId == person.Value || role == OrgRole.Admin,
            _ => false,
        };
    }

    /// <summary>
    /// Any active org member may choose <see cref="AppScopeKind.Personal"/> or <see cref="AppScopeKind.Org"/>.
    /// <see cref="AppScopeKind.Group"/> requires at least one valid org group, and either Admin role or
    /// membership/managership in every target group.
    /// </summary>
    public static bool CanSetScope(
        AppScopeKind scopeKind,
        IReadOnlyList<Guid> groupIds,
        PersonId caller,
        OrgSnapshot org)
    {
        if (!org.People.TryGetValue(caller, out var role))
            return false;

        return scopeKind switch
        {
            AppScopeKind.Personal => true,
            AppScopeKind.Org => true,
            AppScopeKind.Group => groupIds.Count > 0
                && groupIds.All(gid => GroupExists(gid, org))
                && (role == OrgRole.Admin || groupIds.All(gid => IsInGroup(caller, gid, org))),
            _ => false,
        };
    }

    /// <summary>True when every person in <paramref name="ctx"/>'s non-empty audience can read <paramref name="app"/>.</summary>
    public static bool UsableInTurn(MeshsteadApp app, TurnContext ctx, OrgSnapshot org) =>
        app.OrgId == ctx.Org.Value
        && ctx.Audience.Count > 0
        && ctx.Audience.All(person => CanRead(app, person, org));

    public static bool GroupExists(Guid groupId, OrgSnapshot org) =>
        (org.GroupMembers is not null && org.GroupMembers.ContainsKey(groupId))
        || (org.GroupManagers is not null && org.GroupManagers.ContainsKey(groupId));

    private static bool IsInGroup(PersonId person, Guid groupId, OrgSnapshot org) =>
        (org.GroupMembers is not null && org.GroupMembers.TryGetValue(groupId, out var members) && members.Contains(person))
        || (org.GroupManagers is not null && org.GroupManagers.TryGetValue(groupId, out var managers) && managers.Contains(person));
}
