using System.Text.Json;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class ListAppStateEndpoint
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

    [WolverineGet("/api/apps/{appId:guid}/state")]
    public static async Task<AppStateView> Get(
        [NotBody] MeshsteadApp app,
        AppStore apps,
        CancellationToken ct)
    {
        var docs = await apps.ListStateAsync(app.Id, ct);
        var entries = new Dictionary<string, JsonElement>(docs.Count, StringComparer.Ordinal);
        foreach (var doc in docs)
        {
            using var parsed = JsonDocument.Parse(doc.ValueJson);
            entries[doc.Key] = parsed.RootElement.Clone();
        }
        return new AppStateView(entries);
    }
}
