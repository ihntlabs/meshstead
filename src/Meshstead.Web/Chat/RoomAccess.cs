using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

/// <summary>What <see cref="RoomAccess.ManagedRoomAsync"/> decided. Endpoints answer 403 for <see cref="Forbidden"/> and 404 for <see cref="NotFound"/>.</summary>
public enum RoomGate { Allowed, Forbidden, NotFound }

/// <summary>
/// The two gates of every room and thread endpoint. Reading goes through <see cref="MemberRoomAsync"/> and
/// <see cref="MemberThreadAsync"/>: a room the caller is not currently in is indistinguishable from one that does not
/// exist (404), so room ids don't leak. Changing a shared room goes through <see cref="ManagedRoomAsync"/>, which
/// never reads its content.
/// <para>
/// Most write endpoints' <c>LoadAsync</c> is, or starts with, <see cref="ManagedAsync"/>, <see cref="MemberAsync"/> or
/// <see cref="MemberOfThreadAsync"/>, which load the caller, ask the gate, and hand Wolverine the refusal (<see cref="Answer"/>),
/// so the endpoint method runs only for an allowed caller. The two deletes gate in their own loaders, because an earlier
/// deletion record decides first: the room delete then asks <see cref="ManagedRoomAsync"/> itself, and the chat delete has
/// rules of its own (<c>ThreadDeleteAuthority</c>).
/// </para>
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

    /// <summary>
    /// A <c>LoadAsync</c> for an endpoint that changes a shared room: the caller, then <see cref="ManagedRoomAsync"/>. The
    /// <see cref="IResult"/> is first, so Wolverine stops the request on anything but a continue; the room is null then,
    /// and the caller is always the one loaded.
    /// </summary>
    public static async Task<(IResult, Room?, Person)> ManagedAsync(this IQuerySession session, Guid roomId, ClaimsPrincipal user, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        return (gate.Answer(), room, caller);
    }

    /// <summary>
    /// A <c>LoadAsync</c> for an endpoint that acts in a room the caller is in (<see cref="MemberRoomAsync"/>): a continue,
    /// or an empty 404 with a null room.
    /// </summary>
    public static async Task<(IResult, Room?, Person)> MemberAsync(this IQuerySession session, Guid roomId, ClaimsPrincipal user, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var room = await session.MemberRoomAsync(roomId, caller, ct);
        return ((room is null ? RoomGate.NotFound : RoomGate.Allowed).Answer(), room, caller);
    }

    /// <summary>
    /// A <c>LoadAsync</c> for an endpoint that acts in a chat of a room the caller is in (<see cref="MemberThreadAsync"/>): a
    /// continue, or an empty 404 with a null room. The room is the chat's own.
    /// </summary>
    public static async Task<(IResult, Room?, Person)> MemberOfThreadAsync(this IQuerySession session, Guid threadId, ClaimsPrincipal user, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var found = await session.MemberThreadAsync(threadId, caller, ct);
        return ((found is null ? RoomGate.NotFound : RoomGate.Allowed).Answer(), found?.Room, caller);
    }

    /// <summary>What a loader hands Wolverine for a gate: a continue when allowed, otherwise <see cref="Refusal"/>.</summary>
    public static IResult Answer(this RoomGate gate) => gate == RoomGate.Allowed ? WolverineContinue.Result() : gate.Refusal();

    /// <summary>The answer for a gate that did not allow: 403 or 404.</summary>
    public static IResult Refusal(this RoomGate gate) =>
        gate == RoomGate.Forbidden ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NotFound();
}
