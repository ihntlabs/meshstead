using Marten;
using Meshstead.Apps;
using Meshstead.Messages.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Apps;

public static class DeleteAppEndpoint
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
        if (app is null)
            return (Refusals.NotFound(), null);

        if (!AppAccess.CanManage(app, new PersonId(caller.Id), org))
            return (Refusals.Forbidden(), null);

        return (WolverineContinue.NoProblems, app);
    }

    [WolverineDelete("/api/apps/{appId:guid}")]
    [EmptyResponse]
    public static (Delete<MeshsteadApp>, OutgoingMessages) Delete(
        [NotBody] MeshsteadApp app,
        IDocumentSession session)
    {
        session.DeleteWhere<AppStateDocument>(d => d.AppId == app.Id);
        session.DeleteWhere<AppFileDocument>(d => d.AppId == app.Id);
        OutgoingMessages messages = [new DeleteAppBundles(app.Id)];
        return (Storage.Delete(app), messages);
    }
}
