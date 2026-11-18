using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class FetchArtifactEndpoint
{
    // The only types a browser is ever told a file is besides text and bytes: a picture shown inline.
    private static readonly HashSet<string> Pictures = new(StringComparer.Ordinal) { "image/png", "image/jpeg", "image/gif", "image/webp" };

    /// <summary>
    /// The gate, in this order, stopping at the first refusal: the member gate
    /// (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>: the caller is in the thread's room
    /// now; the store checks the room too, this is the route's own check, so neither relies on the other), then the file, in this
    /// thread, with a visibility that lets the caller see it against the org as it is now. Either refusal is the same 404 problem
    /// with the fixed RFC body, so the id is not a capability. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<(ProblemDetails, ChatArtifact?)> LoadAsync(Guid threadId, string id, [NotBody] Person caller, IQuerySession session,
        ChatArtifactStore artifacts, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var (member, _, _) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(member, WolverineContinue.NoProblems)) return (member, null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        return await artifacts.ForViewerAsync(threadId, id, new PersonId(caller.Id), org, ct) is { } artifact
            ? (WolverineContinue.NoProblems, artifact)
            : (Refusals.NotFound(), null);
    }

    /// <summary>
    /// A shared file's bytes, behind <see cref="LoadAsync"/>. 404, always the same answer (the fixed RFC problem body), unless the
    /// caller is in the thread's room now, the file is in this thread, its visibility lets them see it, and its bytes are there. A
    /// picture is shown inline (named, for a Download click, by its title and extension); anything else is an attachment, as plain text or as bytes. Every answer is sandboxed, never sniffed
    /// and never cached.
    /// <para>A request with no signed-in person is answered 401 by the authorization policy before any of this runs, so it
    /// looks nothing up and says nothing about the thread or the file.</para>
    /// </summary>
    // Idiom deviation: the answer is the file's bytes streamed to the response (TypedResults.Stream), not a resource Wolverine can
    // serialize, so this stays IResult (skill wolverine-http-return-types, decision table last row: "a redirect, file/stream/zip"). Its
    // one refusal left here, bytes that are missing, is only known once the store is opened for reading; it answers with the shared
    // refusal bytes (Refusals.NotFound through TypedResults.Problem), byte-identical to the loader's 404.
    [WolverineGet("/api/threads/{threadId}/artifacts/{id}")]
    public static async Task<IResult> Get(Guid threadId, [NotBody] ChatArtifact artifact, IArtifactFileStore files, HttpContext http, ILogger logger,
        CancellationToken ct)
    {
        var bytes = await files.OpenReadAsync(threadId, artifact.Id, ct);
        if (bytes is null)
        {
            logger.LogWarning("Shared file {ArtifactId} in thread {ThreadId} has no bytes", artifact.Id, threadId);
            return TypedResults.Problem(Refusals.NotFound());
        }

        var picture = Pictures.Contains(artifact.MediaType);
        var contentType = picture ? artifact.MediaType
            : artifact.Display == "text" ? "text/plain; charset=utf-8"
            : "application/octet-stream";

        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        // The title is the agent's, and the extension is kept from the file's own name so a saved file still opens: encoded as
        // filename* (RFC 5987), a line break in either is text, never a new header. A picture is shown inline, and its filename is
        // only what a Download click saves it as (the client's download attribute has no extension to add); a picture over the
        // inline size is marked Download in the chat but is served the same way.
        headers.ContentDisposition = new ContentDispositionHeaderValue(picture ? "inline" : "attachment")
        {
            FileNameStar = ArtifactFileNames.DownloadName(artifact.Title, artifact.FileExtension),
        }.ToString();

        // A seekable stream: its length is the Content-Length.
        return TypedResults.Stream(bytes, contentType);
    }
}
