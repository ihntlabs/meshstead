using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Apps;

public static class DeleteAppFileEndpoint
{
    public static async Task<(ProblemDetails, AppFileDocument?)> LoadAsync(
        Guid appId,
        Guid fileId,
        [NotBody] Person caller,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        var app = await apps.GetByIdAsync(caller.OrgId, appId, ct);
        if (app is null || !AppAccess.CanWriteData(app, callerId, org))
            return (Refusals.NotFound(), null);

        var doc = await apps.GetFileAsync(app.Id, fileId, ct);
        return doc is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, doc);
    }

    [WolverineDelete("/api/apps/{appId:guid}/files/{fileId:guid}")]
    [EmptyResponse]
    public static async Task<Delete<AppFileDocument>> Delete(
        [NotBody] AppFileDocument doc,
        IArtifactFileStore files)
    {
        if (ArtifactIds.IsValid(doc.ArtifactId))
            await files.DeleteAsync(doc.AppId, doc.ArtifactId);

        return Storage.Delete(doc);
    }
}
