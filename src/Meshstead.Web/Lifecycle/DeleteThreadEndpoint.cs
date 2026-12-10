using Marten;
using Marten.Patching;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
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
/// What <see cref="DeleteThreadEndpoint.LoadAsync"/> decided, for the endpoint method to act on: an earlier
/// <see cref="ThreadDeletion"/> when there is one (then <see cref="Room"/> is that record's room, read only for an admin who did not ask, as
/// it decides whether they hear the answer, and null for anyone else or when it no longer loads); otherwise the chat's room. On a refusal it holds only
/// what was read before the refusal: <see cref="Asked"/> as read, and <see cref="Room"/> only if the gate got as far as reading it. The
/// caller is not in it: the endpoint method takes the caller middleware's <c>[NotBody] Person caller</c>.
/// </summary>
public sealed record ThreadDeleteAsk(ThreadDeletion? Asked, Room? Room);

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
    public const string MainThreadCannotBeDeletedTitle = "A room's main channel cannot be deleted separately; delete or archive the room instead.";

    /// <summary>
    /// The gate, in this order, stopping at the first refusal and reading nothing more: an earlier
    /// <see cref="ThreadDeletion"/> first (and its room), which whoever may hear it (<see cref="DeletionAnswer.MayHearChat"/>: its asker, or
    /// an admin of its org when its room is a shared one) continues with and anyone else is answered with the 404 problem a chat that
    /// never existed gets (the chat is not read). Otherwise: 404 for a chat that is not there or already closed; 404 for a room that is
    /// not there, being deleted or in another org; 404 for someone neither in the room nor an admin of a shared room; and only
    /// then the chat's starter is read (<see cref="ThreadStarter.OfAsync"/>) and a 403 answers someone who may not delete it
    /// (<see cref="ThreadDeleteAuthority"/>); every refusal is a problem with the fixed RFC body (<see cref="Refusals"/>). Nothing here
    /// takes the chat's lock: the endpoint method does, once this has allowed it. The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<(ProblemDetails, ThreadDeleteAsk)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (await session.LoadAsync<ThreadDeletion>(threadId, ct) is { } asked)
        {
            // What kind of room the chat was in decides whether an admin who did not ask may be told it was deleted: read only for them.
            var askedRoom = DeletionAnswer.NeedsRoom(caller, asked) ? await session.LoadAsync<Room>(asked.RoomId, ct) : null;
            return (DeletionAnswer.MayHearChat(caller, asked, askedRoom) ? WolverineContinue.NoProblems : Refusals.NotFound(),
                new ThreadDeleteAsk(asked, askedRoom));
        }

        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        if (thread is null or { Closed: true }) return (Refusals.NotFound(), new ThreadDeleteAsk(null, null));
        var room = await session.LoadAsync<Room>(thread.RoomId, ct);
        var ask = new ThreadDeleteAsk(null, room);
        if (room is null || room.Gone || room.OrgId != caller.OrgId) return (Refusals.NotFound(), ask);
        var inRoom = room.People.Contains(caller.Id);
        if (!inRoom && !(room.Kind == RoomKind.Shared && caller.Role == OrgRole.Admin)) return (Refusals.NotFound(), ask);

        var startedBy = await ThreadStarter.OfAsync(session, thread, ct);
        return (ThreadDeleteAuthority.CanDelete(caller, room, startedBy) ? WolverineContinue.NoProblems : Refusals.Forbidden(), ask);
    }

    /// <summary>
    /// After the gate: 400 for <paramref name="clearWorkspace"/> in a shared room (a room's workspace goes with the room, not with one chat).
    /// A delete already asked for (<see cref="ThreadDeleteAsk.Asked"/>) is answered as it was and is never refused here.
    /// </summary>
    public static ProblemDetails Validate(Guid threadId, [NotBody] ThreadDeleteAsk ask, bool clearWorkspace = false)
    {
        if (ask.Asked is null && ask.Room!.MainThreadId == threadId)
            return Refusals.BadRequest(MainThreadCannotBeDeletedTitle);
        return ask.Asked is null && clearWorkspace && ask.Room!.Kind == RoomKind.Shared
            ? Refusals.BadRequest(WorkspaceGoesWithRoomTitle)
            : WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Deletes a chat for everyone in it, behind <see cref="LoadAsync"/>. A delete already asked for answers 202 as it did, to
    /// whoever asked or an admin of its org when its room is a shared one, and 404 (as for a chat that never existed) to anyone else; while its erase has not finished it also sends
    /// <see cref="DeleteThread"/> again, at most once per retry budget (<see cref="DeletionAnswer.MayResend"/>), and writes when
    /// (<see cref="ThreadEraseResent"/>) in the same commit. Otherwise (after <see cref="Validate"/>'s 400 for <paramref name="clearWorkspace"/> in a shared room), in one commit
    /// under the thread's lock: the thread is closed (<see cref="ThreadCloser.Close"/>), its <see cref="ThreadDeletion"/> stored, and
    /// <see cref="DeleteThread"/> published. From that commit the chat answers 404 everywhere. 202.
    /// </summary>
    // Idiom deviation: the verdict is decided inside the write, under the chat's lock. Whether this delete wins, answers as an earlier one
    // did (202) or finds the chat already closed (404) is only known once the lock is held and the stream read, so it cannot be a
    // Validate/Load ProblemDetails (from this method it would answer 200 and cascade, skill wolverine-http-return-types "Traps"), and
    // the status is not a constant. Default 2 of plan 2026-11-16-idiom-cleanup-2: keep IResult, with the shared refusal bytes
    // (Refusals.NotFound through TypedResults.Problem, byte-identical to a Load's problem: pinned by the race tests in
    // RoomDeleteTests / ThreadCloseTests). The pre-write 400 moved to Validate.
    [WolverineDelete("/api/threads/{threadId}")]
    public static async Task<(IResult, OutgoingMessages, ThreadEraseResent?)> Delete(Guid threadId, [NotBody] ThreadDeleteAsk ask, [NotBody] Person caller,
        IDocumentSession session, Meshstead.Tools.Mcp.IMcpElicitationCoordinator elicitationCoordinator, TimeProvider clock, CancellationToken ct, bool clearWorkspace = false)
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
        if (ask.Asked is { } asked) return AskedAgain(asked, ask.Room, caller, clock.GetUtcNow());

        // The loader continues only with the room.
        var room = ask.Room!;

        // Locked here, after the gate, not by [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not delete would take the chat's lock.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // Another delete may have closed it while this one waited for the lock: it committed its record with the close.
        if (await session.LoadAsync<ThreadDeletion>(threadId, ct) is { } raced) return (Again(raced, room, caller), [], null);
        var now = clock.GetUtcNow();
        if (!ThreadCloser.Close(stream, caller.Id, now)) return (TypedResults.Problem(Refusals.NotFound()), [], null);

        elicitationCoordinator?.CancelForThread(threadId);
        var deletion = ThreadDeletions.New(threadId, room.OrgId, room.Id, caller.Id, now, clearWorkspace);
        session.Insert(deletion);
        return (Accepted(deletion), [new DeleteThread(threadId)], null);
    }

    /// <summary>
    /// What a delete asked for again answers and sends: the record as it stands (<see cref="Again"/>), and <see cref="DeleteThread"/>
    /// again with when it was sent (<see cref="ThreadEraseResent"/>) only while its erase has not finished, only to whoever may hear
    /// the answer (<see cref="DeletionAnswer.MayHearChat"/>), and only past the retry budget (<see cref="DeletionAnswer.MayResend"/>).
    /// </summary>
    private static (IResult, OutgoingMessages, ThreadEraseResent?) AskedAgain(ThreadDeletion asked, Room? room, Person caller, DateTimeOffset now) =>
        asked.CompletedAt is null && DeletionAnswer.MayHearChat(caller, asked, room)
                                  && DeletionAnswer.MayResend(asked.RequestedAt, asked.ResentAt, now)
            ? (Again(asked, room, caller), [new DeleteThread(asked.Id)], new ThreadEraseResent(asked.Id, now))
            : (Again(asked, room, caller), [], null);

    /// <summary>
    /// A delete already asked for: as it answered, to whoever asked or an admin of its org when its room is a shared one; 404, as for a chat
    /// that never existed, to anyone else.
    /// </summary>
    private static IResult Again(ThreadDeletion asked, Room? room, Person caller) =>
        DeletionAnswer.MayHearChat(caller, asked, room) ? Accepted(asked) : TypedResults.Problem(Refusals.NotFound());

    /// <summary>
    /// 202 with the record and no <c>Location</c>: a concrete <c>TypedResults.Accepted</c>, as the skill wolverine-http-fundamentals
    /// prescribes ("a 202 that should carry no Location is a TypedResults.Accepted((string?)null) case, not an IResult one", under
    /// "Return type conventions"); <c>AcceptResponse</c> would stamp a <c>Location</c> and add a <c>url</c> to this answer.
    /// </summary>
    private static Accepted<ThreadDeletionView> Accepted(ThreadDeletion d) => TypedResults.Accepted((string?)null, ThreadDeletionView.Of(d));
}
