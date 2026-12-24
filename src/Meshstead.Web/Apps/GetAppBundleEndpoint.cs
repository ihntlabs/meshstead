using System.Text;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class GetAppBundleEndpoint
{
    public static async Task<(ProblemDetails, AppBundleView?)> LoadAsync(
        Guid appId,
        [NotBody] Person caller,
        AppStore apps,
        IArtifactFileStore files,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var app = await apps.GetByIdForViewerAsync(caller.OrgId, appId, new PersonId(caller.Id), org, ct);
        if (app is null || !ArtifactIds.IsValid(app.CurrentArtifactId))
            return (Refusals.NotFound(), null);

        await using var stream = await files.OpenReadAsync(app.Id, app.CurrentArtifactId, ct);
        if (stream is null)
            return (Refusals.NotFound(), null);

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var html = await reader.ReadToEndAsync(ct);
        return (WolverineContinue.NoProblems, new AppBundleView(html, app.CurrentVersion, app.BundleSha256));
    }

    [WolverineGet("/api/apps/{appId:guid}/bundle")]
    public static AppBundleView Get([NotBody] AppBundleView bundle, HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return bundle;
    }
}
