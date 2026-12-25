using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class ListAppsEndpoint
{
    [WolverineGet("/api/apps")]
    public static async Task<IReadOnlyList<AppSummaryView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        var visible = await apps.ListVisibleAsync(caller.OrgId, callerId, org, ct);
        if (visible.Count == 0)
            return [];

        var ownerIds = visible.Select(a => a.OwnerPersonId).Distinct().ToArray();
        var groupIds = visible.SelectMany(a => a.GroupIds).Distinct().ToArray();

        var batch = session.CreateBatchQuery();
        var ownersTask = batch.LoadMany<Person>().ById(ownerIds);
        var groupsTask = groupIds.Length > 0
            ? batch.LoadMany<OrgGroup>().ById(groupIds)
            : null;
        await batch.Execute(ct);

        var ownerNames = (await ownersTask)
            .Where(p => p is not null && p.OrgId == caller.OrgId)
            .ToDictionary(p => p.Id, p => p.DisplayName);

        var groupNames = groupsTask is not null
            ? (await groupsTask)
                .Where(g => g is not null && g.OrgId == caller.OrgId)
                .ToDictionary(g => g.Id, g => g.Name)
            : new Dictionary<Guid, string>();

        return [.. visible.Select(a => AppViewMapper.ToSummary(a, callerId, org, ownerNames, groupNames))];
    }
}
