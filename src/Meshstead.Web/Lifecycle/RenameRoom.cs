using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Setup;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record RenameRoom(string Name);

public static class RenameRoomEndpoint
{
    public const string NameTitle = "A room name is required (up to 100 characters).";

    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as a 403 problem (another member) or a 404 problem (anyone else, a private room), each with the
    /// fixed RFC body (<see cref="Refusals"/>). The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, caller, ct);

    /// <summary>After the gate: 400 for a blank name or one over <see cref="Names.MaxLength"/>.</summary>
    public static ProblemDetails Validate(RenameRoom cmd) =>
        Names.Invalid(cmd.Name) ? Refusals.BadRequest(NameTitle) : WolverineContinue.NoProblems;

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
