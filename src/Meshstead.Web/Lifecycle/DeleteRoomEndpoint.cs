using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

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
    /// answers 202 as it did, to whoever asked or an admin of its org, and 404 to anyone else. Otherwise, in one commit: the
    /// room is marked gone (<see cref="Room.DeletingAt"/>: both gates answer 404 from here, so nothing can be posted, read or
    /// changed), its <see cref="RoomDeletion"/> is stored with the chats counted, the deletion is noted for the audit, and
    /// cascaded are <see cref="RoomPeopleChanged"/> (connections leave its chats and the membership cache is evicted),
    /// <c>roomDeleted</c> for open pages, and <see cref="DeleteRoom"/>, which does the erase. 202.
    /// </summary>
    [WolverineDelete("/api/rooms/{roomId}")]
    public static async Task<(IResult, OutgoingMessages)> Delete(Guid roomId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock,
        CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.LoadAsync<RoomDeletion>(roomId, ct) is { } asked) return (Again(asked, caller), none);

        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);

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
        return (Accepted(deletion),
        [
            new RoomPeopleChanged(room.Id, [.. room.People]),
            new LifecycleNotice(HubRoomNotifier.RoomDeleted, room.Id, null, HubRoomNotifier.Audience(room, room.People)),
            new DeleteRoom(room.Id),
        ]);
    }

    /// <summary>A delete already asked for: as it answered, to whoever asked or an admin of its org; 404 to anyone else.</summary>
    private static IResult Again(RoomDeletion asked, Person caller) =>
        asked.RequestedBy == caller.Id || (caller.Role == OrgRole.Admin && caller.OrgId == asked.OrgId) ? Accepted(asked) : Results.NotFound();

    private static IResult Accepted(RoomDeletion d) => Results.Accepted((string?)null, RoomDeletionView.Of(d));
}
