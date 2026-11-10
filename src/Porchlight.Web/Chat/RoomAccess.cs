using Marten;
using Porchlight.Circles;
using Porchlight.Rooms;

namespace Porchlight.Web.Chat;

/// <summary>
/// Membership gate for every room and thread endpoint. A room the caller is not currently in is
/// indistinguishable from one that does not exist (404), so room ids don't leak.
/// </summary>
internal static class RoomAccess
{
    public static async Task<Room?> MemberRoomAsync(this IQuerySession session, Guid roomId, Person caller, CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(roomId, ct);
        return room is not null && room.CircleId == caller.CircleId && room.People.Contains(caller.Id) ? room : null;
    }

    public static async Task<(ConversationThread Thread, Room Room)?> MemberThreadAsync(this IQuerySession session, Guid threadId, Person caller, CancellationToken ct)
    {
        var thread = await session.LoadAsync<ConversationThread>(threadId, ct);
        if (thread is null) return null;
        var room = await session.MemberRoomAsync(thread.RoomId, caller, ct);
        return room is null ? null : (thread, room);
    }
}
