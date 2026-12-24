using Marten;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class GetAppEndpoint
{
    public static async Task<(ProblemDetails, AppViewMapper.LoadedApp?)> LoadAsync(
        Guid appId,
        [NotBody] Person caller,
        IQuerySession session,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var loaded = await AppViewMapper.LoadAppContextAsync(
            appId, caller, session, apps, snapshots, includeAllOrgGroups: false, ct);
        return loaded is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, loaded);
    }

    [WolverineGet("/api/apps/{appId:guid}")]
    public static AppDetailView Get(
        [NotBody] Person caller,
        [NotBody] AppViewMapper.LoadedApp loaded) =>
        AppViewMapper.ToDetail(loaded.App, new PersonId(caller.Id), loaded.Org, loaded.OwnerName, loaded.GroupNames);
}
