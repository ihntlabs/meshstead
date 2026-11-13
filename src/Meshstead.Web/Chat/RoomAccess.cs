using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>What <see cref="RoomAccess.ManagedRoomAsync"/> decided. Endpoints answer 403 for <see cref="Forbidden"/> and 404 for <see cref="NotFound"/>.</summary>
public enum RoomGate { Allowed, Forbidden, NotFound }

/// <summary>
/// The two gates of every room and thread endpoint. Reading goes through <see cref="MemberRoomAsync"/> and
/// <see cref="MemberThreadAsync"/>: a room the caller is not currently in is indistinguishable from one that does not
/// exist (404), so room ids don't leak. Changing a shared room goes through <see cref="ManagedRoomAsync"/>, which
/// never reads its content.
/// </summary>
internal static class RoomAccess
{
    /// <summary>The title of the 409 every write into an archived room answers (restore it first).</summary>
    public const string ArchivedTitle = "This room is archived";

    /// <summary>The 409 for a write into an archived room.</summary>
    public static IResult ArchivedRefusal() => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: ArchivedTitle);

    public static async Task<Room?> MemberRoomAsync(this IQuerySession session, Guid roomId, Person caller, CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(roomId, ct);
        return room is not null && !room.Gone && room.OrgId == caller.OrgId && room.People.Contains(caller.Id) ? room : null;
    }

    public static async Task<(ConversationThread Thread, Room Room)?> MemberThreadAsync(this IQuerySession session, Guid threadId, Person caller, CancellationToken ct)
    {
        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        // A closed (deleted) thread answers as one that does not exist.
        if (thread is null or { Closed: true }) return null;
        var room = await session.MemberRoomAsync(thread.RoomId, caller, ct);
        return room is null ? null : (thread, room);
    }

    /// <summary>
    /// The gate for changing a shared room: its owner, or any admin of its org whether or not they are in it, is handed
    /// the room (<see cref="RoomGate.Allowed"/>). A member who is neither gets <see cref="RoomGate.Forbidden"/>; anyone else,
    /// and every caller for a private room, a room in another org or one being deleted, gets <see cref="RoomGate.NotFound"/>,
    /// as if it did not exist. The room is handed back only when allowed. Whoever is allowed is handed the room document
    /// only: an endpoint behind this gate answers no title, message, file name or count of them.
    /// </summary>
    public static async Task<(RoomGate Gate, Room? Room)> ManagedRoomAsync(this IQuerySession session, Guid roomId, Person caller, CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null || room.Gone || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared) return (RoomGate.NotFound, null);
        if (room.Owner == caller.Id || caller.Role == OrgRole.Admin) return (RoomGate.Allowed, room);
        return room.People.Contains(caller.Id) ? (RoomGate.Forbidden, null) : (RoomGate.NotFound, null);
    }

    /// <summary>The answer for a gate that did not allow: 403 or 404.</summary>
    public static IResult Refusal(this RoomGate gate) =>
        gate == RoomGate.Forbidden ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NotFound();
}
