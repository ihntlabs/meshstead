using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Messages.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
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
        if (app is null || !AppAccess.CanRead(app, callerId, org))
            return (Refusals.NotFound(), null);

        if (!AppAccess.CanWriteData(app, callerId, org))
            return (Refusals.Forbidden(), null);

        var doc = await apps.GetFileAsync(app.Id, fileId, ct);
        return doc is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, doc);
    }

    [WolverineDelete("/api/apps/{appId:guid}/files/{fileId:guid}")]
    [EmptyResponse]
    public static (Delete<AppFileDocument>, OutgoingMessages) Delete([NotBody] AppFileDocument doc)
    {
        var outgoing = new OutgoingMessages();
        if (ArtifactIds.IsValid(doc.ArtifactId))
            outgoing.Add(new DeleteAppFileBlob(doc.AppId, doc.ArtifactId));

        return (Storage.Delete(doc), outgoing);
    }
}
