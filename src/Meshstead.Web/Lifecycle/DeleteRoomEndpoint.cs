using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;
using Wolverine.Runtime;

namespace Meshstead.Web.Lifecycle;

/// <summary>What a room delete answers: when it was asked for, and when it finished (null while the erase is still to run).</summary>
public sealed record RoomDeletionView(Guid RoomId, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt)
{
    public static RoomDeletionView Of(RoomDeletion d) => new(d.Id, d.RequestedAt, d.CompletedAt);
}

public static class DeleteRoomEndpoint
{
    /// <summary>
    /// Deletes a shared room for everyone in it, behind <see cref="RoomAccess.ManagedRoomAsync"/> (the owner or any admin;
    /// 403 for another member, 404 for anyone else and for a private room), archived or not. A delete already asked for
    /// answers 202 as it did, to whoever asked or an admin of its org, and 404 to anyone else; while its erase has not finished
    /// it also sends <see cref="DeleteRoom"/> again. Otherwise, in one commit: the
    /// room is marked gone (<see cref="Room.DeletingAt"/>: both gates answer 404 from here, so nothing can be posted, read or
    /// changed), its <see cref="RoomDeletion"/> is stored with the chats counted, the deletion is noted for the audit, and
    /// cascaded are <see cref="RoomPeopleChanged"/> (connections leave its chats and the membership cache is evicted),
    /// <c>roomDeleted</c> for open pages, and <see cref="DeleteRoom"/>, which does the erase. 202.
    /// </summary>
    [WolverineDelete("/api/rooms/{roomId}")]
    public static async Task<IResult> Delete(Guid roomId, ClaimsPrincipal user, IDocumentSession session, IDocumentStore store, IMessageBus bus,
        TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.LoadAsync<RoomDeletion>(roomId, ct) is { } asked) return await AgainAsync(asked, caller, bus);

        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return gate.Refusal();

        var now = clock.GetUtcNow();
        room.DeletingAt = now;
        session.Store(room);
        var deletion = new RoomDeletion
        {
            Id = room.Id,
            OrgId = room.OrgId,
            RequestedBy = caller.Id,
            RequestedAt = now,
            Chats = await session.Query<ConversationThread>().CountAsync(t => t.RoomId == room.Id, ct),
        };
        session.Insert(deletion);
        RoomRecords.Note(session, room, RoomEventKind.Deleted, caller.Id, null, now);
        // Published through the bus before the commit, so they go in its outbox: a commit that fails sends none of them.
        await bus.PublishAsync(new RoomPeopleChanged(room.Id, [.. room.People]));
        await bus.PublishAsync(new LifecycleNotice(HubRoomNotifier.RoomDeleted, room.Id, null, HubRoomNotifier.Audience(room, room.People)));
        await bus.PublishAsync(new DeleteRoom(room.Id));
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception)
        {
            // Another delete may have got in between the read and the commit (the room's version, or the record, was taken): it won,
            // and this one is the same ask again. Its commit stored and sends the messages; the ones published above were never
            // stored. Anything else is not ours to answer.
            if (await AskedAsync(store, roomId, ct) is not { } won) throw;
            // Nothing of the lost commit is left for the commit that follows the endpoint to try again, and the messages it
            // published are dropped from the bus's context, which the generated code would otherwise send after the endpoint.
            session.EjectAllPendingChanges();
            if (bus is MessageContext context) await context.ClearAllAsync();
            return Again(won, caller);
        }
        return Accepted(deletion);
    }

    private static async Task<RoomDeletion?> AskedAsync(IDocumentStore store, Guid roomId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<RoomDeletion>(roomId, ct);
    }

    /// <summary>
    /// A delete already asked for, asked for again: as it answered (<see cref="Again"/>), and, when its erase has not finished,
    /// the erase is sent again. An erase that ran out of its retries has no one else to start it, and sending it twice is safe.
    /// </summary>
    private static async Task<IResult> AgainAsync(RoomDeletion asked, Person caller, IMessageBus bus)
    {
        var answer = Again(asked, caller);
        if (asked.CompletedAt is null && MayHear(asked, caller)) await bus.PublishAsync(new DeleteRoom(asked.Id));
        return answer;
    }

    /// <summary>A delete already asked for: as it answered, to whoever asked or an admin of its org; 404 to anyone else.</summary>
    private static IResult Again(RoomDeletion asked, Person caller) => MayHear(asked, caller) ? Accepted(asked) : Results.NotFound();

    private static bool MayHear(RoomDeletion asked, Person caller) =>
        asked.RequestedBy == caller.Id || (caller.Role == OrgRole.Admin && caller.OrgId == asked.OrgId);

    private static IResult Accepted(RoomDeletion d) => Results.Accepted((string?)null, RoomDeletionView.Of(d));
}
