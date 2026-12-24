using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public sealed record UploadAppFileRequest(string FileName, string? ContentType, string DataBase64);

public static class UploadAppFileEndpoint
{
    private const int MaxBase64Length = ((AppFileDocument.MaxFileBytes + 2) / 3) * 4 + 4;

    public static async Task<(ProblemDetails, MeshsteadApp?)> LoadAsync(
        Guid appId,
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

        return (WolverineContinue.NoProblems, app);
    }

    public static ProblemDetails Validate(UploadAppFileRequest? cmd)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.DataBase64))
            return Refusals.BadRequest("File data (dataBase64) is required.");

        if (cmd.DataBase64.Length > MaxBase64Length)
            return Refusals.BadRequest($"Uploaded file exceeds the {AppFileDocument.MaxFileBytes / (1024 * 1024)} MiB limit.");

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: delegates atomic quota-checked blob + metadata persistence to AppFileUploadService
    // (backed by IDocumentStore + per-app semaphore) so concurrent uploads never exceed 50 files / 50 MiB,
    // without calling SaveChangesAsync on an injected IDocumentSession.
    [WolverinePost("/api/apps/{appId:guid}/files")]
    [RequestSizeLimit(8 * 1024 * 1024)]
    public static async Task<IResult> Post(
        UploadAppFileRequest cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadApp app,
        AppFileUploadService uploads,
        CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(cmd.DataBase64);
        }
        catch (FormatException)
        {
            return TypedResults.Problem(Refusals.BadRequest("dataBase64 is not valid base64."));
        }

        var sanitizedName = AppFileDocument.SanitizeFileName(cmd.FileName);
        var sniff = AppFileValidator.Validate(bytes, sanitizedName, cmd.ContentType);
        if (!sniff.IsValid)
            return TypedResults.Problem(Refusals.BadRequest(sniff.Error!));

        var outcome = await uploads.UploadAsync(app, caller.Id, sanitizedName, sniff.ContentType!, bytes, ct);
        if (outcome.Error is not null)
            return TypedResults.Problem(outcome.Error);

        var file = outcome.File!;
        return TypedResults.Created($"/api/apps/{app.Id}/files/{file.Id}", file);
    }
}
