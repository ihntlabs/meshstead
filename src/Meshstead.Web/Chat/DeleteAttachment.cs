using Marten;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class DeleteAttachmentEndpoint
{
    public static async Task<(ProblemDetails, ChatAttachment?, Room?)> LoadAsync(
        Guid threadId,
        string attachmentId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (member, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(member, WolverineContinue.NoProblems)) return (member, null, null);
        if (!ArtifactIds.IsValid(attachmentId)) return (Refusals.NotFound(), null, null);

        var attachment = await session.LoadAsync<ChatAttachment>(attachmentId, ct);
        if (attachment is null || attachment.ThreadId != threadId || attachment.UploadedBy != caller.Id || attachment.MessageId is not null)
            return (Refusals.NotFound(), null, null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!org.RoomMembers.TryGetValue(new RoomId(room!.Id), out var members) || !members.Contains(new PersonId(caller.Id)))
            return (Refusals.NotFound(), null, null);

        return (WolverineContinue.NoProblems, attachment, room);
    }

    public static ProblemDetails Validate([NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle) : WolverineContinue.NoProblems;

    [WolverineDelete("/api/threads/{threadId}/attachments/{attachmentId}"), EmptyResponse]
    public static async Task Delete(
        Guid threadId,
        [NotBody] ChatAttachment attachment,
        IDocumentSession session,
        IArtifactFileStore files,
        CancellationToken ct)
    {
        session.Delete(attachment);
        await session.SaveChangesAsync(ct);
        await files.DeleteAsync(threadId, attachment.Id);
    }
}
