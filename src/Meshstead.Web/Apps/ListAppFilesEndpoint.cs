using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class ListAppFilesEndpoint
{
    public static async Task<(ProblemDetails, MeshsteadApp?)> LoadAsync(
        Guid appId,
        [NotBody] Person caller,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var app = await apps.GetByIdForViewerAsync(caller.OrgId, appId, new PersonId(caller.Id), org, ct);
        return app is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, app);
    }

    [WolverineGet("/api/apps/{appId:guid}/files")]
    public static async Task<IReadOnlyList<AppFileView>> Get(
        [NotBody] MeshsteadApp app,
        AppStore apps,
        CancellationToken ct)
    {
        var docs = await apps.ListFilesAsync(app.Id, ct);
        return [.. docs.Select(AppFileView.Of)];
    }
}
