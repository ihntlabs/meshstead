using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Setup;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record RenameRoom(string Name);

public static class RenameRoomEndpoint
{
    public const string NameTitle = "A room name is required (up to 100 characters).";

    /// <summary>
    /// Renames a shared room, behind <see cref="RoomAccess.ManagedRoomAsync"/> (the owner or any admin; 403 for another
    /// member, 404 for anyone else and for a private room). 400 for a blank name or one longer than
    /// <see cref="Names.MaxLength"/> characters; the stored name is the trimmed one. Audited as
    /// <see cref="RoomEventKind.Renamed"/> and announced with <see cref="HubRoomNotifier.RoomChanged"/>. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/name")]
    public static async Task<(IResult, OutgoingMessages)> Put(Guid roomId, RenameRoom cmd, ClaimsPrincipal user, IDocumentSession session,
        TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        if (room is null) return (gate.Refusal(), none);
        if (Names.Invalid(cmd.Name)) return (Results.Problem(statusCode: 400, title: NameTitle), none);

        room.Name = cmd.Name.Trim();
        session.Store(room);
        RoomRecords.Note(session, room, RoomEventKind.Renamed, caller.Id, null, clock.GetUtcNow());
        return (Results.NoContent(), [new LifecycleNotice(HubRoomNotifier.RoomChanged, room.Id, null, HubRoomNotifier.Audience(room, room.People))]);
    }
}
