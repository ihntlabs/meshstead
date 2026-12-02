using Marten;
using Meshstead.Addressing;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record PostMessage(string? Text);
public sealed record MessageAccepted(Guid MessageId);

public static class PostMessageEndpoint
{
    public const string TextTitle = "A message is 1 to 64,000 characters.";

    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/>): a continue with
    /// the chat's own room for someone in it, otherwise a 404 problem with the fixed RFC body. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>). The chat it hands on is not taken: the post reads it again under the chat's lock.
    /// </summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>
    /// After the gate, in this order: 409 for an archived room (restore it first); 400 for text that is empty or over
    /// <see cref="Messages.MaxLength"/>. (A post that passed this just before the archive is harmless: no turn it queues will start.)
    /// </summary>
    public static ProblemDetails Validate(PostMessage cmd, [NotBody] Room room)
    {
        if (room.Archived) return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (string.IsNullOrEmpty(cmd.Text) || cmd.Text.Length > Messages.MaxLength) return Refusals.BadRequest(TextTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Posts as the authenticated caller. There is no way to name another author. Who answers is
    /// decided here (<see cref="Meshstead.Addressing.Addressing"/>): each planned turn is recorded and cascaded as a
    /// <see cref="RunTurn"/> through the outbox; optional ones wait out the debounce. It takes the session because it locks the
    /// chat's stream (the gate has already decided), and answers a 404 problem if the chat was closed (deleted) while it waited for
    /// the lock. 202 with <see cref="MessageAccepted"/> and the chat's messages as its <c>Location</c>.
    /// </summary>
    // Idiom deviation: the verdict is decided inside the write, under the chat's lock: whether the chat is still open is only known
    // once the lock is held and the stream read. Under default 2 of plan 2026-11-16-idiom-cleanup-2 that 404 stays in this method
    // rather than in a Validate/Load ProblemDetails (a later before-method that took the exclusive lock could return one; today the lock
    // is taken here, after the gate). From this method a ProblemDetails would answer 200 and send the cascade (skill
    // wolverine-http-return-types "Traps"), and the status is not a constant, so not an AcceptResponse: keep IResult, with the shared
    // refusal bytes (Refusals.NotFound through TypedResults.Problem, byte-identical to the gate's 404). The 202 is the concrete
    // TypedResults.Accepted it always was.
    [WolverinePost("/api/threads/{threadId}/messages")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, PostMessage cmd, [NotBody] Room room, [NotBody] Person caller,
        IDocumentSession session, TimeProvider clock, EngagementSettings engagement, CancellationToken ct)
    {
        // Several writers share a thread stream (people posting, the turn runner); the exclusive
        // fetch locks it, so appends serialize and the engagement read here is the current one. Locked here, after the gate, not by
        // [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not post would take the chat's lock.
        var (messageId, cascade, _) = await ThreadPosting.PostAsync(session, room, threadId, caller, cmd.Text!, clock, engagement, ct);
        if (messageId is null) return (TypedResults.Problem(Refusals.NotFound()), []);
        return (TypedResults.Accepted($"/api/threads/{threadId}/messages", new MessageAccepted(messageId.Value)), cascade);
    }
}
