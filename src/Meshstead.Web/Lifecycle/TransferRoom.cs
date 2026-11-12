using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record TransferRoom(Guid PersonId);

public static class TransferRoomEndpoint
{
    public const string CannotOwnTitle = "Only someone in the room, who isn't a guest, can look after it.";

    /// <summary>
    /// Hands a shared room to someone in it who isn't a guest (400 otherwise), behind <see cref="RoomAccess.ManagedRoomAsync"/>
    /// (the owner or any admin; 403 for another member, 404 for anyone else and for a private room). 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/owner")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid roomId, TransferRoom cmd, ClaimsPrincipal user, IDocumentSession session,
        TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);

        var target = await session.LoadAsync<Person>(cmd.PersonId, ct);
        var roles = target is null || target.OrgId != room.OrgId
            ? new Dictionary<PersonId, OrgRole>()
            : new Dictionary<PersonId, OrgRole> { [new PersonId(target.Id)] = target.Role };
        if (!RoomOwnership.CanOwn(room, cmd.PersonId, roles)) return (Results.Problem(statusCode: 400, title: CannotOwnTitle), none);
        if (room.Owner == cmd.PersonId) return (Results.NoContent(), none);

        room.Owner = cmd.PersonId;
        session.Store(room);
        RoomRecords.Note(session, room, RoomEventKind.OwnerChanged, caller.Id, cmd.PersonId, clock.GetUtcNow());
        return (Results.NoContent(), [new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, room.People))]);
    }
}
