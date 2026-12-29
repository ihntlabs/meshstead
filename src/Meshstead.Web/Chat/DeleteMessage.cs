using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class DeleteMessageEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate([NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle) : WolverineContinue.NoProblems;

    [WolverineDelete("/api/threads/{threadId}/messages/{messageId}")]
    public static async Task<(IResult, OutgoingMessages)> Delete(Guid threadId, Guid messageId, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread) return (TypedResults.Problem(Refusals.NotFound()), []);

        var currentRoom = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (currentRoom is null || currentRoom.Gone || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);
        if (currentRoom.Archived)
            return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);

        var message = await session.LoadAsync<MessageRecord>(messageId, ct);
        if (message is null || message.ThreadId != threadId)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var isAuthor = message.AuthorKind == AuthorKind.Person && string.Equals(message.AuthorId, caller.Id.ToString(), StringComparison.OrdinalIgnoreCase);
        var isAdmin = caller.Role == OrgRole.Admin;
        if (!isAuthor && !isAdmin)
            return (TypedResults.Problem(Refusals.Forbidden()), []);

        var attachmentIds = message.Attachments?.Select(a => a.AttachmentId).ToList();
        if (attachmentIds is { Count: > 0 })
            session.DeleteWhere<ChatAttachment>(a => a.ThreadId == threadId && a.MessageId == messageId);

        session.DeleteWhere<Meshstead.Delivery.Delivery>(d => d.ThreadId == threadId && d.MessageId == messageId);

        stream.AppendOne(new MessageDeleted(messageId, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, clock.GetUtcNow()));
        return (
            TypedResults.NoContent(),
            [
                new BroadcastMessageDeleted(messageId, threadId, currentRoom.Id, currentRoom.OrgId, message.Scope, attachmentIds),
                new RedactMessage(threadId, messageId),
            ]);
    }
}
