using System.Security.Claims;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.Net.Http.Headers;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class FetchArtifactEndpoint
{
    // The only types a browser is ever told a file is besides text and bytes: a picture shown inline.
    private static readonly HashSet<string> Pictures = new(StringComparer.Ordinal) { "image/png", "image/jpeg", "image/gif", "image/webp" };

    /// <summary>
    /// A shared file's bytes. 404, always the same empty answer, unless the caller is in the thread's room now, the file is
    /// in this thread, its visibility lets them see it against the org as it is now, and its bytes are there: the id is not
    /// a capability. A picture is shown inline; anything else is an attachment, as plain text or as bytes. Every answer is
    /// sandboxed, never sniffed and never cached. <see cref="IResult"/> because the body is streamed.
    /// <para>A request with no signed-in person is answered 401 by the authorization policy before any of this runs, so it
    /// looks nothing up and says nothing about the thread or the file.</para>
    /// </summary>
    [WolverineGet("/api/threads/{threadId}/artifacts/{id}")]
    public static async Task<IResult> Get(Guid threadId, string id, ClaimsPrincipal user, IQuerySession session, ChatArtifactStore artifacts,
        IArtifactFileStore files, IOrgSnapshotSource snapshots, HttpContext http, ILogger logger, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        // The store checks the room too; this is the routes' own check, so neither relies on the other.
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return TypedResults.NotFound();

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (await artifacts.ForViewerAsync(threadId, id, new PersonId(caller.Id), org, ct) is not { } artifact) return TypedResults.NotFound();

        var bytes = await files.OpenReadAsync(threadId, artifact.Id, ct);
        if (bytes is null)
        {
            logger.LogWarning("Shared file {ArtifactId} in thread {ThreadId} has no bytes", artifact.Id, threadId);
            return TypedResults.NotFound();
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
        // The title is the agent's: encoded as filename* (RFC 5987), a line break in it is text, never a new header.
        if (!picture) headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = artifact.Title }.ToString();

        // A seekable stream: its length is the Content-Length.
        return TypedResults.Stream(bytes, contentType);
    }
}
