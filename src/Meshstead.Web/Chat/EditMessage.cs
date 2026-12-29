using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record EditMessage(string? Text);

public sealed record EditMessageResult(Guid MessageId, string Text, DateTimeOffset? EditedAt);

public static class EditMessageEndpoint
{
    private const int MaxTextLength = 64_000;

    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    public static ProblemDetails Validate(EditMessage? cmd, [NotBody] ConversationThread thread, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        var text = cmd?.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength) return Refusals.BadRequest(PostMessageEndpoint.TextTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/threads/{threadId}/messages/{messageId}")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid threadId, Guid messageId, EditMessage cmd, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var text = cmd.Text!.Trim();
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

        if (message.AuthorKind != AuthorKind.Person || !string.Equals(message.AuthorId, caller.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            return (TypedResults.Problem(Refusals.Forbidden()), []);

        if (string.Equals(message.Text, text, StringComparison.Ordinal))
            return (TypedResults.Ok(new EditMessageResult(message.Id, message.Text, message.EditedAt)), []);

        var editedAt = clock.GetUtcNow();
        stream.AppendOne(new MessageEdited(messageId, threadId, currentRoom.Id, currentRoom.OrgId, text, editedAt));
        return (
            TypedResults.Ok(new EditMessageResult(messageId, text, editedAt)),
            [
                new BroadcastMessageEdited(messageId, threadId),
                new RedactMessage(threadId, messageId),
            ]);
    }
}
