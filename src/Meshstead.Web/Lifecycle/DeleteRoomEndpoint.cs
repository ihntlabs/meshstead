using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Runtime;

namespace Meshstead.Web.Lifecycle;

/// <summary>What a room delete answers: when it was asked for, and when it finished (null while the erase is still to run).</summary>
public sealed record RoomDeletionView(Guid RoomId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)
{
    public static RoomDeletionView Of(RoomDeletion d) => new(d.Id, d.RequestedAt, d.CompletedAt);
}

/// <summary>
/// What <see cref="DeleteRoomEndpoint.LoadAsync"/> decided, for the endpoint method to act on: an earlier
/// <see cref="RoomDeletion"/> when there is one (the room is then not read); otherwise the room, and the chats counted. The caller is
/// not in it: the endpoint method takes the caller middleware's <c>[NotBody] Person caller</c>.
/// </summary>
public sealed record RoomDeleteAsk(RoomDeletion? Asked, Room? Room, int Chats);

public static class DeleteRoomEndpoint
{
    /// <summary>
    /// The gate, in this order: an earlier <see cref="RoomDeletion"/> first. If there is one, whoever may hear it
    /// (<see cref="DeletionAnswer.MayHear"/>) continues and anyone else is answered with a 404 problem, with the room gate not
    /// consulted. Otherwise <see cref="RoomAccess.ManagedRoomAsync"/> decides (the owner or any admin; a 403 problem for another
    /// member, a 404 problem for anyone else and for a private room, each with the fixed RFC body), and only an allowed caller has
    /// the room's chats counted. A refusal reads nothing more: its <see cref="RoomDeleteAsk"/> has no room and no chats. The caller is
    /// the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<(ProblemDetails, RoomDeleteAsk)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (await session.LoadAsync<RoomDeletion>(roomId, ct) is { } asked)
            return (DeletionAnswer.MayHear(caller, asked.RequestedBy, asked.OrgId) ? WolverineContinue.NoProblems : Refusals.NotFound(),
                new RoomDeleteAsk(asked, null, 0));

        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Problem(), new RoomDeleteAsk(null, null, 0));
        var chats = await session.Query<ConversationThread>().CountAsync(t => t.RoomId == room.Id, ct);
        return (WolverineContinue.NoProblems, new RoomDeleteAsk(null, room, chats));
    }

    /// <summary>
    /// Deletes a shared room for everyone in it, behind <see cref="LoadAsync"/>, archived or not. A delete already asked for
    /// answers 202 as it did, to whoever asked or an admin of its org; while its erase has not finished it also sends
    /// <see cref="DeleteRoom"/> again, at most once per retry budget (<see cref="DeletionAnswer.MayResend"/>), and stores when
    /// (<see cref="RoomDeletion.ResentAt"/>) in the same commit. Otherwise, in one commit: the room is marked gone (<see cref="Room.DeletingAt"/>: both
    /// gates answer 404 from here, so nothing can be posted, read or changed), its <see cref="RoomDeletion"/> is stored with the
    /// chats counted, the deletion is noted for the audit, and cascaded are <see cref="RoomPeopleChanged"/> (connections leave
    /// its chats and the membership cache is evicted), <c>roomDeleted</c> for open pages, and <see cref="DeleteRoom"/>, which
    /// does the erase. 202.
    /// </summary>
    /// <remarks>
    /// The bus stays <see cref="IMessageBus"/>, not the <see cref="MessageContext"/> it is: Wolverine adds its request-id middleware
    /// (the request's X-Correlation-ID onto the messages sent) only to a chain that takes <see cref="IMessageBus"/>, and the
    /// generated chain then writes the 202 before the outbox flush, as it always has. The cast on the lost-race path always holds:
    /// Wolverine hands the chain's own <see cref="MessageContext"/>, the one the session's outbox and the flush use.
    /// </remarks>
    // Idiom deviation: the verdict is decided inside the write. A delete that loses the commit race answers 202 as the winner did
    // (or 404 to someone who may not hear the winner's record), and that is only known after SaveChangesAsync fails, so it cannot be a
    // Validate/Load ProblemDetails (a ProblemDetails from this method would answer 200, skill wolverine-http-return-types "Traps") and
    // the status is not a constant. Default 2 of plan 2026-11-16-idiom-cleanup-2: keep IResult, with the shared refusal bytes
    // (Refusals.NotFound through TypedResults.Problem, byte-identical to a Load's problem: pinned by the race tests in
    // RoomDeleteTests / ThreadCloseTests). The manual commit and the eject are audit A H3,
    // Tier 3's DeleteRoom rewrite, not this task's.
    [WolverineDelete("/api/rooms/{roomId}")]
    public static async Task<IResult> Delete([NotBody] RoomDeleteAsk ask, [NotBody] Person caller, IDocumentSession session, IDocumentStore store, IMessageBus bus,
        TimeProvider clock, CancellationToken ct, bool forgetLearned = false)
    {
        IResult answer;
        Guid roomId;
        var now = clock.GetUtcNow();
        if (ask.Asked is { } asked)
        {
            // Asked for again: the answer is the record as it stands. An erase that has not finished is sent again (it may have run
            // out of its retries, with no one else to start it; sending it twice is safe), but only once its retries have had their
            // time since it was last sent, and when is stored with it. A rate limit: it does not end the room erase's own 720 s
            // loop for a chat that is stuck for good. The record is stored by the session that loaded it, so the store is
            // version-checked: a re-send that loses to another, or to the erase completing the record, loses the commit below.
            // Unlike the chat delete's, this branch does not ask MayHear again: it relies on the loader, which answered 404 to
            // anyone who may not hear the record, so whoever reaches here may.
            roomId = asked.Id;
            if (asked.CompletedAt is null && DeletionAnswer.MayResend(asked.RequestedAt, asked.ResentAt, now))
            {
                asked.ResentAt = now;
                session.Store(asked);
                await bus.PublishAsync(new DeleteRoom(asked.Id));
            }
            answer = Accepted(asked);
        }
        else
        {
            // The loader continues only with the room.
            var room = ask.Room!;
            roomId = room.Id;
            room.DeletingAt = now;
            // Run here, not returned: this endpoint makes its own commit, below, and a returned RoomChange would run after it.
            RoomChange.Of(room).Noted(RoomEventKind.Deleted, caller.Id, null, now).Execute(session);
            var deletion = new RoomDeletion
            {
                Id = room.Id,
                OrgId = room.OrgId,
                RequestedBy = caller.Id,
                RequestedAt = now,
                Chats = ask.Chats,
                ForgetLearned = forgetLearned,
                KnownTo = [.. room.People],
            };
            session.Insert(deletion);
            await bus.PublishAsync(new RoomPeopleChanged(room.Id, [.. room.People]));
            await bus.PublishAsync(LifecycleNotice.RoomDeleted(room));
            await bus.PublishAsync(new DeleteRoom(room.Id));
            answer = Accepted(deletion);
        }

        // The one commit this endpoint makes itself, for both branches. A delete that loses a race with another delete must answer 202 as
        // the winner did (RoomDeleteTests: two_deletes_at_the_same_moment_answer_the_same), and that is decided only after a failed commit.
        // Wolverine's catch blocks are ordered by inheritance (the 409 mapping's ConcurrencyException catch runs first) and cannot hand on,
        // so the docs' advice applies: "Write an explicit try/catch in your handler or endpoint method instead" (wolverinefx.net/guide/
        // http/exception-handling). The messages above were published before this commit, so they are in its outbox; a lost commit stored
        // none of them, and ClearAllAsync drops them from the context the generated flush would send. Any other failure is not ours.
        try
        {
            await session.SaveChangesAsync(ct);
            return answer;
        }
        catch (Exception e) when (DeletionAnswer.IsLostRace(e))
        {
            if (await AskedAsync(store, roomId, ct) is not { } won) throw;
            session.EjectAllPendingChanges();
            if (bus is MessageContext context) await context.ClearAllAsync();
            return Again(won, caller);
        }
    }

    private static async Task<RoomDeletion?> AskedAsync(IDocumentStore store, Guid roomId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<RoomDeletion>(roomId, ct);
    }

    /// <summary>A delete already asked for: as it answered, to whoever asked or an admin of its org; 404 to anyone else.</summary>
    private static IResult Again(RoomDeletion asked, Person caller) =>
        DeletionAnswer.MayHear(caller, asked.RequestedBy, asked.OrgId) ? Accepted(asked) : TypedResults.Problem(Refusals.NotFound());

    /// <summary>
    /// 202 with the record and no <c>Location</c>: a concrete <c>TypedResults.Accepted</c>, as the skill wolverine-http-fundamentals
    /// prescribes ("a 202 that should carry no Location is a TypedResults.Accepted((string?)null) case, not an IResult one", under
    /// "Return type conventions"); <c>AcceptResponse</c> would stamp a <c>Location</c> and add a <c>url</c> to this answer.
    /// </summary>
    private static Accepted<RoomDeletionView> Accepted(RoomDeletion d) => TypedResults.Accepted((string?)null, RoomDeletionView.Of(d));
}
