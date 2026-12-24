using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class GetAppFileEndpoint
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
        var app = await apps.GetByIdForViewerAsync(caller.OrgId, appId, new PersonId(caller.Id), org, ct);
        if (app is null)
            return (Refusals.NotFound(), null);

        var doc = await apps.GetFileAsync(app.Id, fileId, ct);
        if (doc is null || !ArtifactIds.IsValid(doc.ArtifactId))
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, doc);
    }

    // Idiom deviation: streams binary file bytes via TypedResults.Stream with strict sandboxed headers.
    [WolverineGet("/api/apps/{appId:guid}/files/{fileId:guid}")]
    public static async Task<IResult> Get(
        [NotBody] AppFileDocument doc,
        IArtifactFileStore files,
        HttpContext http,
        CancellationToken ct)
    {
        var stream = await files.OpenReadAsync(doc.AppId, doc.ArtifactId, ct);
        if (stream is null)
            return TypedResults.Problem(Refusals.NotFound());

        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = doc.FileName,
        }.ToString();

        return TypedResults.Stream(stream, doc.ContentType);
    }
}
