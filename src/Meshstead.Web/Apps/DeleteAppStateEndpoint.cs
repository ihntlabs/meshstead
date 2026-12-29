using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Apps;

public static class DeleteAppStateEndpoint
{
    public static async Task<(ProblemDetails, AppStateDocument?)> LoadAsync(
        Guid appId,
        string key,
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

        if (!AppStateDocument.IsValidKey(key))
            return (Refusals.BadRequest("State key must be 1 to 64 characters of letters, digits, '.', '_', ':', or '-'."), null);

        var doc = await apps.GetStateAsync(app.Id, key, ct);
        return doc is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, doc);
    }

    [WolverineDelete("/api/apps/{appId:guid}/state/{key}")]
    [EmptyResponse]
    public static Delete<AppStateDocument> Delete([NotBody] AppStateDocument doc) =>
        Storage.Delete(doc);
}
