using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class FetchAttachmentEndpoint
{
    public static async Task<(ProblemDetails, ChatAttachment?)> LoadAsync(
        Guid threadId,
        string attachmentId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (member, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(member, WolverineContinue.NoProblems)) return (member, null);
        if (!ArtifactIds.IsValid(attachmentId)) return (Refusals.NotFound(), null);

        var attachment = await session.LoadAsync<ChatAttachment>(attachmentId, ct);
        if (attachment is null) return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        return AttachmentAuthority.CanRead(new PersonId(caller.Id), attachment, thread!, room!, org)
            ? (WolverineContinue.NoProblems, attachment)
            : (Refusals.NotFound(), null);
    }

    // Idiom deviation: streams attachment bytes via TypedResults.Stream with strict sandboxed headers;
    // returns Refusals.NotFound if underlying disk bytes are missing.
    [WolverineGet("/api/threads/{threadId}/attachments/{attachmentId}")]
    public static async Task<IResult> Get(
        Guid threadId,
        [NotBody] ChatAttachment attachment,
        IArtifactFileStore files,
        HttpContext http,
        ILogger logger,
        CancellationToken ct)
    {
        var stream = await files.OpenReadAsync(threadId, attachment.Id, ct);
        if (stream is null)
        {
            logger.LogWarning("Attachment {AttachmentId} in thread {ThreadId} has no bytes", attachment.Id, threadId);
            return TypedResults.Problem(Refusals.NotFound());
        }

        var inline = ChatAttachmentPolicy.IsImage(attachment.MediaType) || ChatAttachmentPolicy.IsAudio(attachment.MediaType);
        var contentType = inline
            ? attachment.MediaType
            : ChatAttachmentPolicy.IsText(attachment.MediaType)
                ? "text/plain; charset=utf-8"
                : attachment.MediaType == "application/pdf"
                    ? "application/pdf"
                    : "application/octet-stream";

        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        headers.ContentDisposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment")
        {
            FileNameStar = ArtifactFileNames.DownloadName(attachment.FileName, attachment.FileExtension),
        }.ToString();

        return TypedResults.Stream(stream, contentType);
    }
}
