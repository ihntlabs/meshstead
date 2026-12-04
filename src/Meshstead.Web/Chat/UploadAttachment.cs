using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record UploadedAttachmentView(
    string AttachmentId,
    Guid ThreadId,
    string FileName,
    string MediaType,
    AttachmentKind Kind,
    long Size,
    string? FileExtension,
    DateTimeOffset CreatedAt);

public static class UploadAttachmentEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        Guid threadId,
        [NotBody] Room room,
        [NotBody] Person caller,
        IQuerySession session,
        ChatArtifactStore artifacts,
        IOrgSnapshotSource snapshots,
        ArtifactSettings settings,
        CancellationToken ct)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!AttachmentAuthority.CanUpload(new PersonId(caller.Id), room, org))
            return Refusals.NotFound();

        if (await RemainingThreadBytesAsync(threadId, session, artifacts, settings, ct) <= 0)
            return Refusals.BadRequest($"This conversation already holds {FileSizes.Text(settings.MaxThreadBytes)} of files, the most it may hold.");

        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Streams a single multipart file upload into <see cref="IArtifactFileStore"/>, enforces per-file and per-thread byte caps,
    /// validates the bytes against the safe MIME allow-list (<see cref="ChatAttachmentPolicy"/>), and records a draft
    /// <see cref="ChatAttachment"/> owned by the authenticated caller.
    /// </summary>
    // Idiom deviation: streams a multipart file upload via MultipartReader and returns dynamic 201 / 400 / 413 ProblemDetails
    // depending on stream validation while compensating on disk if persistence fails.
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = ArtifactSettings.MaxFileBytesCeiling + 65_536)]
    [WolverinePost("/api/threads/{threadId}/attachments")]
    public static async Task<IResult> Post(
        Guid threadId,
        MultipartReader reader,
        [NotBody] ConversationThread thread,
        [NotBody] Room room,
        [NotBody] Person caller,
        IDocumentSession session,
        ChatArtifactStore artifacts,
        IArtifactFileStore files,
        ArtifactSettings settings,
        TimeProvider clock,
        ILogger logger,
        CancellationToken ct)
    {
        var remaining = await RemainingThreadBytesAsync(threadId, session, artifacts, settings, ct);
        if (remaining <= 0)
            return TypedResults.Problem(Refusals.BadRequest($"This conversation already holds {FileSizes.Text(settings.MaxThreadBytes)} of files, the most it may hold."));

        var maxAllowed = Math.Min(settings.MaxUploadBytes, remaining);

        MultipartSection? fileSection = null;
        string? rawFileName = null;
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd) || !cd.IsFileDisposition())
                    continue;
                if (fileSection is not null)
                    return TypedResults.Problem(Refusals.BadRequest("Upload one file per request."));
                fileSection = section;
                rawFileName = HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue ? cd.FileNameStar : cd.FileName).Value;
                break;
            }
        }
        catch (InvalidDataException)
        {
            return TypedResults.Problem(Refusals.BadRequest("Invalid multipart upload payload."));
        }

        if (fileSection is null)
            return TypedResults.Problem(Refusals.BadRequest("Select a file to upload."));

        var attachmentId = ArtifactIds.New();
        StoredFile? stored;
        try
        {
            stored = await files.WriteAsync(threadId, attachmentId, fileSection.Body, maxAllowed, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Attachment upload failed for thread {ThreadId}: {Error}", threadId, e.GetType().Name);
            return TypedResults.Problem(Refusals.BadRequest("The uploaded file could not be saved."));
        }

        if (stored is null)
        {
            var limitMsg = remaining < settings.MaxUploadBytes
                ? $"This conversation already holds {FileSizes.Text(settings.MaxThreadBytes)} of files, the most it may hold."
                : $"File exceeds the {FileSizes.Text(settings.MaxUploadBytes)} upload limit.";
            return TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: limitMsg);
        }

        ValidatedAttachment? validated;
        string? validationError;
        await using (var readBack = await files.OpenReadAsync(threadId, attachmentId, ct))
        {
            if (readBack is null)
                return TypedResults.Problem(Refusals.BadRequest("The uploaded file could not be read back."));
            (validated, validationError) = await ChatAttachmentPolicy.ValidateAsync(readBack, fileSection.ContentType, rawFileName, stored.Size, ct);
        }

        if (validated is null)
        {
            await DeleteQuietlyAsync(files, threadId, attachmentId, logger);
            return TypedResults.Problem(Refusals.BadRequest(validationError ?? "Unsupported file type."));
        }

        var cleanName = ArtifactTitles.Clean(rawFileName, "attachment");
        var extension = ArtifactFileNames.Extension(rawFileName ?? "");
        var now = clock.GetUtcNow();
        var attachment = new ChatAttachment
        {
            Id = attachmentId,
            ThreadId = threadId,
            RoomId = room.Id,
            OrgId = room.OrgId,
            UploadedBy = caller.Id,
            MessageId = null,
            FileName = cleanName,
            FileExtension = extension,
            MediaType = validated.MediaType,
            Kind = validated.Kind,
            Size = stored.Size,
            Sha256 = stored.Sha256,
            Scope = Scope.Room(new RoomId(room.Id)).ToString(),
            CreatedAt = now,
        };

        try
        {
            session.Insert(attachment);
            await session.SaveChangesAsync(ct);
        }
        catch
        {
            await DeleteQuietlyAsync(files, threadId, attachmentId, logger);
            throw;
        }

        var view = new UploadedAttachmentView(
            attachment.Id,
            attachment.ThreadId,
            attachment.FileName,
            attachment.MediaType,
            attachment.Kind,
            attachment.Size,
            attachment.FileExtension,
            attachment.CreatedAt);
        return TypedResults.Created($"/api/threads/{threadId}/attachments/{attachment.Id}", view);
    }

    private static async Task<long> RemainingThreadBytesAsync(
        Guid threadId,
        IQuerySession session,
        ChatArtifactStore artifacts,
        ArtifactSettings settings,
        CancellationToken ct)
    {
        var (_, artifactBytes) = await artifacts.UsageAsync(threadId, Guid.Empty, ct);
        var attachmentBytes = await session.Query<ChatAttachment>()
            .Where(a => a.ThreadId == threadId)
            .SumAsync(a => a.Size, ct);
        return settings.MaxThreadBytes - (artifactBytes + attachmentBytes);
    }

    private static async Task DeleteQuietlyAsync(IArtifactFileStore files, Guid threadId, string attachmentId, ILogger logger)
    {
        try
        {
            await files.DeleteAsync(threadId, attachmentId);
        }
        catch (Exception e)
        {
            logger.LogError("Could not delete rejected attachment {AttachmentId} in thread {ThreadId}: {Error}",
                attachmentId, threadId, e.GetType().Name);
        }
    }
}
