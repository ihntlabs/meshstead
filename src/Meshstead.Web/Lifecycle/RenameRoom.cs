using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Setup;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record RenameRoom(string Name);

public static class RenameRoomEndpoint
{
    public const string NameTitle = "A room name is required (up to 100 characters).";

    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as an empty 403 (another member) or 404 (anyone else, a private room).
    /// </summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, user, ct);

    /// <summary>After the gate: 400 for a blank name or one over <see cref="Names.MaxLength"/>.</summary>
    public static IResult Validate(RenameRoom cmd) =>
        Names.Invalid(cmd.Name) ? Results.Problem(statusCode: 400, title: NameTitle) : WolverineContinue.Result();

    /// <summary>
    /// Renames a shared room to the trimmed name, audited as <see cref="RoomEventKind.Renamed"/> and announced with
    /// <see cref="LifecycleNotice.RoomChanged"/>, in the endpoint's one commit. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/name"), EmptyResponse]
    public static (RoomChange, LifecycleNotice) Put(RenameRoom cmd, [NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        room.Name = cmd.Name.Trim();
        return (RoomChange.Of(room).Noted(RoomEventKind.Renamed, caller.Id, null, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People));
    }
}
