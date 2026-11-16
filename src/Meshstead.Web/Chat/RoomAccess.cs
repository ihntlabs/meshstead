using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Mvc;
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
/// Each gate a <c>LoadAsync</c> starts with comes in two shapes while the idiom rollout runs (plan 2026-11-16, Tasks 1.3-1.4).
/// The new one takes the caller the caller middleware loaded and answers with a <see cref="ProblemDetails"/> first:
/// <see cref="ManagedAsync(IQuerySession, Guid, Person, CancellationToken)"/>,
/// <see cref="MemberAsync(IQuerySession, Guid, Person, CancellationToken)"/> and
/// <see cref="MemberOfThreadAsync(IQuerySession, Guid, Person, CancellationToken)"/> (which also hands on the chat), with the
/// verdict as <see cref="Problem(RoomGate)"/>: <c>WolverineContinue.NoProblems</c>, or a 403/404 problem with the fixed RFC body.
/// The old one, which converted endpoints leave behind and Task 1.4 deletes, loads the caller from the principal itself and
/// answers with an <see cref="IResult"/> (<see cref="Answer(RoomGate)"/>, an empty 403/404):
/// <see cref="ManagedAsync(IQuerySession, Guid, ClaimsPrincipal, CancellationToken)"/>,
/// <see cref="MemberAsync(IQuerySession, Guid, ClaimsPrincipal, CancellationToken)"/> and
/// <see cref="MemberOfThreadAsync(IQuerySession, Guid, ClaimsPrincipal, CancellationToken)"/>. Both shapes ask the same three
/// decisions above, so they cannot disagree; either way the endpoint method runs only for an allowed caller. The two deletes
/// gate in their own loaders, because an earlier deletion record decides first: the room delete then asks
/// <see cref="ManagedRoomAsync"/> itself, and the chat delete has rules of its own (<c>ThreadDeleteAuthority</c>).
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

    // The gates for the caller the caller middleware loaded (Auth/CallerMiddleware): an endpoint's LoadAsync takes
    // `[NotBody] Person caller` and returns one of these, the ProblemDetails first, so Wolverine stops the request on anything
    // but WolverineContinue.NoProblems and writes the refusal (skill wolverine-http-return-types, decision table row 1 and
    // "Verified example"). They read nothing but what the gate needs, the caller never. The ClaimsPrincipal overloads above go
    // in Task 1.4, once every endpoint has moved to these.

    /// <summary>
    /// A <c>LoadAsync</c> for an endpoint that changes a shared room (<see cref="ManagedRoomAsync"/>): a continue with the room
    /// for its owner or any admin of its org, a 403 for another member, a 404 for anyone else; the room is null on a refusal.
    /// </summary>
    public static async Task<(ProblemDetails, Room?)> ManagedAsync(this IQuerySession session, Guid roomId, Person caller, CancellationToken ct)
    {
        var (gate, room) = await session.ManagedRoomAsync(roomId, caller, ct);
        return (gate.Problem(), room);
    }

    /// <summary>
    /// A <c>LoadAsync</c> for an endpoint that reads or acts in a room the caller is in (<see cref="MemberRoomAsync"/>): a continue
    /// with the room, or a 404 with none.
    /// </summary>
    public static async Task<(ProblemDetails, Room?)> MemberAsync(this IQuerySession session, Guid roomId, Person caller, CancellationToken ct)
    {
        var room = await session.MemberRoomAsync(roomId, caller, ct);
        return ((room is null ? RoomGate.NotFound : RoomGate.Allowed).Problem(), room);
    }

    /// <summary>
    /// A <c>LoadAsync</c> for an endpoint that reads or acts in a chat of a room the caller is in (<see cref="MemberThreadAsync"/>):
    /// a continue with the chat and its own room, so the endpoint need not read the chat again, or a 404 with neither.
    /// </summary>
    public static async Task<(ProblemDetails, ConversationThread?, Room?)> MemberOfThreadAsync(this IQuerySession session, Guid threadId, Person caller, CancellationToken ct)
    {
        var found = await session.MemberThreadAsync(threadId, caller, ct);
        return ((found is null ? RoomGate.NotFound : RoomGate.Allowed).Problem(), found?.Thread, found?.Room);
    }

    /// <summary>
    /// A gate's verdict as Wolverine reads it: <see cref="WolverineContinue.NoProblems"/> (by reference) for
    /// <see cref="RoomGate.Allowed"/> alone, a 403 for <see cref="RoomGate.Forbidden"/>, and a 404 for anything else, so a
    /// verdict nobody named refuses (skill wolverine-handlers-railway-programming, "Excluding the bad states instead of
    /// requiring the good one").
    /// </summary>
    public static ProblemDetails Problem(this RoomGate gate) => gate switch
    {
        RoomGate.Allowed => WolverineContinue.NoProblems,
        RoomGate.Forbidden => Refusals.Forbidden(),
        _ => Refusals.NotFound(),
    };

    /// <summary>What a loader hands Wolverine for a gate: a continue when allowed, otherwise <see cref="Refusal"/>.</summary>
    public static IResult Answer(this RoomGate gate) => gate == RoomGate.Allowed ? WolverineContinue.Result() : gate.Refusal();

    /// <summary>The answer for a gate that did not allow: 403 or 404.</summary>
    public static IResult Refusal(this RoomGate gate) =>
        gate == RoomGate.Forbidden ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NotFound();
}
