using Marten;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public static class ListGroupsEndpoint
{
    /// <summary>
    /// Org Admins see all groups in the org; Members see groups they belong to or manage.
    /// </summary>
    [WolverineGet("/api/groups")]
    public static async Task<IReadOnlyList<GroupView>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var groups = await session.Query<OrgGroup>()
            .Where(g => g.OrgId == caller.OrgId)
            .OrderBy(g => g.Name)
            .ToListAsync(ct);

        var isAdmin = caller.Role == OrgRole.Admin;
        return groups
            .Where(g => isAdmin || g.IsMember(caller.Id) || g.IsManager(caller.Id))
            .Select(GroupView.From)
            .ToList();
    }
}
