using System.Security.Claims;
using Marten;
using Marten.Patching;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Lifecycle;

/// <summary>What a delete answers: when it was asked for, and when it finished (null while the erase is still to run).</summary>
public sealed record ThreadDeletionView(Guid ThreadId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)
{
    public static ThreadDeletionView Of(ThreadDeletion d) => new(d.Id, d.RequestedAt, d.CompletedAt);
}

/// <summary>
/// What <see cref="DeleteThreadEndpoint.LoadAsync"/> decided, for the endpoint method to act on: the caller; an earlier
/// <see cref="ThreadDeletion"/> when there is one (nothing else is then read); otherwise the chat's room. On a refusal it holds only
/// what was read before the refusal: <see cref="Asked"/> as read, and <see cref="Room"/> only if the gate got as far as reading it.
/// </summary>
public sealed record ThreadDeleteAsk(Person Caller, ThreadDeletion? Asked, Room? Room);

/// <summary>
/// What a chat delete asked for again writes when it sends the erase again: <see cref="ThreadDeletion.ResentAt"/>, and only that
/// field (a patch, not the record as it was read), executed by Wolverine in the commit that stores the erase it sends.
/// </summary>
public sealed record ThreadEraseResent(Guid ThreadId, DateTimeOffset At) : IMartenOp
{
    public void Execute(IDocumentSession session) => session.Patch<ThreadDeletion>(ThreadId).Set(d => d.ResentAt, At);
}

public static class DeleteThreadEndpoint
{
    public const string WorkspaceGoesWithRoomTitle = "A room's workspace goes with the room, not with one chat.";

    /// <summary>
    /// The gate, in today's order, stopping at the first refusal and reading nothing more: the caller; then an earlier
    /// <see cref="ThreadDeletion"/>, which whoever may hear it (<see cref="DeletionAnswer.MayHear"/>) continues with and anyone else is
    /// answered 404 (the chat is not read). Otherwise: 404 for a chat that is not there or already closed; 404 for a room that is
    /// not there, being deleted or in another org; 404 for someone neither in the room nor an admin of a shared room; and only
    /// then the chat's starter is read (<see cref="ThreadStarter.OfAsync"/>) and an empty 403 answers someone who may not delete it
    /// (<see cref="ThreadDeleteAuthority"/>). Nothing here takes the chat's lock: the endpoint method does, once this has allowed it.
    /// </summary>
    public static async Task<(IResult, ThreadDeleteAsk)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.LoadAsync<ThreadDeletion>(threadId, ct) is { } asked)
            return (DeletionAnswer.MayHear(caller, asked.RequestedBy, asked.OrgId) ? WolverineContinue.Result() : Results.NotFound(),
                new ThreadDeleteAsk(caller, asked, null));

        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        if (thread is null or { Closed: true }) return (Results.NotFound(), new ThreadDeleteAsk(caller, null, null));
        var room = await session.LoadAsync<Room>(thread.RoomId, ct);
        var ask = new ThreadDeleteAsk(caller, null, room);
        if (room is null || room.Gone || room.OrgId != caller.OrgId) return (Results.NotFound(), ask);
        var inRoom = room.People.Contains(caller.Id);
        if (!inRoom && !(room.Kind == RoomKind.Shared && caller.Role == OrgRole.Admin)) return (Results.NotFound(), ask);

        var startedBy = await ThreadStarter.OfAsync(session, thread, ct);
        return (ThreadDeleteAuthority.CanDelete(caller, room, startedBy) ? WolverineContinue.Result() : Results.StatusCode(StatusCodes.Status403Forbidden), ask);
    }

    /// <summary>
    /// Deletes a chat for everyone in it, behind <see cref="LoadAsync"/>. A delete already asked for answers 202 as it did, to
    /// whoever asked or an admin of its org, and 404 to anyone else; while its erase has not finished it also sends
    /// <see cref="DeleteThread"/> again, at most once per retry budget (<see cref="DeletionAnswer.MayResend"/>), and writes when
    /// (<see cref="ThreadEraseResent"/>) in the same commit. Otherwise: 400 for <paramref name="clearWorkspace"/> in a shared room; then, in one commit
    /// under the thread's lock: the thread is closed (<see cref="ThreadCloser.Close"/>), its <see cref="ThreadDeletion"/> stored, and
    /// <see cref="DeleteThread"/> published. From that commit the chat answers 404 everywhere. 202.
    /// </summary>
    [WolverineDelete("/api/threads/{threadId}")]
    public static async Task<(IResult, OutgoingMessages, ThreadEraseResent?)> Delete(Guid threadId, [NotBody] ThreadDeleteAsk ask,
        IDocumentSession session, IConversationReader reader, TimeProvider clock, CancellationToken ct, bool clearWorkspace = false)
    {
        // Asked for again: the answer is the record as it stands. An erase that has not finished is sent again (it may have run out
        // of its retries, with no one else to start it; sending it twice is safe), but only once its retries have had their time
        // since it was last sent, and when is written in the same commit. A rate limit: it does not end the room erase's 720 s loop
        // for a chat that is stuck for good. The gate let in only who may hear it; this does not rely on that.
        // The record has no concurrency check and nothing here locks it, so two asks at once can both pass the bound: at most two
        // are sent for two asks (one for each ask that read the record before the first wrote its time), and the erase is safe to
        // run twice. Only ResentAt is written, not the record as read: the erase stores the whole record when it completes
        // (DeleteThreadHandler), and its last retry lands at about the time the budget opens, so a store of the record read here
        // could write its CompletedAt back to null; the erase sent would then run again, and the room be told again. The other way
        // round, an erase that read the record before this write stores it with the old ResentAt, but it is then complete, and a
        // complete record is never sent again.
        if (ask.Asked is { } asked) return AskedAgain(asked, ask.Caller, clock.GetUtcNow());

        // The loader continues only with the room.
        var room = ask.Room!;
        if (clearWorkspace && room.Kind == RoomKind.Shared)
            return (Results.Problem(statusCode: 400, title: WorkspaceGoesWithRoomTitle), [], null);

        // Locked here, after the gate, not by [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not delete would take the chat's lock.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // Another delete may have closed it while this one waited for the lock: it committed its record with the close.
        if (await session.LoadAsync<ThreadDeletion>(threadId, ct) is { } raced) return (Again(raced, ask.Caller), [], null);
        var now = clock.GetUtcNow();
        if (!ThreadCloser.Close(stream, ask.Caller.Id, now)) return (Results.NotFound(), [], null);

        var deletion = await ThreadDeletions.NewAsync(session, reader, threadId, room.OrgId, room.Id, ask.Caller.Id, now, clearWorkspace, ct);
        session.Insert(deletion);
        return (Accepted(deletion), [new DeleteThread(threadId)], null);
    }

    /// <summary>
    /// What a delete asked for again answers and sends: the record as it stands (<see cref="Again"/>), and <see cref="DeleteThread"/>
    /// again with when it was sent (<see cref="ThreadEraseResent"/>) only while its erase has not finished, only to whoever may hear
    /// the answer (<see cref="DeletionAnswer.MayHear"/>), and only past the retry budget (<see cref="DeletionAnswer.MayResend"/>).
    /// </summary>
    private static (IResult, OutgoingMessages, ThreadEraseResent?) AskedAgain(ThreadDeletion asked, Person caller, DateTimeOffset now) =>
        asked.CompletedAt is null && DeletionAnswer.MayHear(caller, asked.RequestedBy, asked.OrgId)
                                  && DeletionAnswer.MayResend(asked.RequestedAt, asked.ResentAt, now)
            ? (Again(asked, caller), [new DeleteThread(asked.Id)], new ThreadEraseResent(asked.Id, now))
            : (Again(asked, caller), [], null);

    /// <summary>A delete already asked for: as it answered, to whoever asked or an admin of its org; 404 to anyone else.</summary>
    private static IResult Again(ThreadDeletion asked, Person caller) =>
        DeletionAnswer.MayHear(caller, asked.RequestedBy, asked.OrgId) ? Accepted(asked) : Results.NotFound();

    private static IResult Accepted(ThreadDeletion d) => Results.Accepted((string?)null, ThreadDeletionView.Of(d));
}
