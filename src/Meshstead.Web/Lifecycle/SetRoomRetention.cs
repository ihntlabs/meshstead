using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record SetRoomRetentionRequest(int? Days);

public static class SetRoomRetentionEndpoint
{
    public const string InvalidRetentionMessage = "Chat retention must be between 1 and 3,650 days, or 0 to keep indefinitely.";

    /// <summary>
    /// Inline authority gate across all three <see cref="RoomKind"/>s before body validation so invalid payloads never leak room
    /// existence: <see cref="RoomKind.Shared"/> requires owner or org admin (member gets 403, outsider gets 404);
    /// <see cref="RoomKind.Direct"/> and <see cref="RoomKind.Private"/> require room membership (everyone else, including
    /// non-participant admins, gets 404).
    /// </summary>
    public static async Task<(ProblemDetails, Room?)> LoadAsync(
        Guid roomId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null || room.Gone || room.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);

        var gate = room.Kind switch
        {
            RoomKind.Shared when room.Owner == caller.Id || caller.Role == OrgRole.Admin => RoomGate.Allowed,
            RoomKind.Shared when room.People.Contains(caller.Id) => RoomGate.Forbidden,
            RoomKind.Direct or RoomKind.Private when room.People.Contains(caller.Id) => RoomGate.Allowed,
            _ => RoomGate.NotFound,
        };

        return gate == RoomGate.Allowed
            ? (WolverineContinue.NoProblems, room)
            : (gate.Problem(), null);
    }

    public static ProblemDetails Validate(SetRoomRetentionRequest? cmd, [NotBody] Room room)
    {
        if (room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (cmd?.Days is not { } days || days < 0 || days > Room.MaxChatRetentionDays)
            return Refusals.BadRequest(InvalidRetentionMessage);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Updates the room's optional chat retention window (0 = keep indefinitely, 1..3650 = delete expired chats and messages on the
    /// daily sweep). Writes both <see cref="RoomAudit"/> and <see cref="RoomNotice"/> on shared rooms, only a member-visible
    /// <see cref="RoomNotice"/> on direct chats, and neither on private 1:1 chats.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/retention"), EmptyResponse]
    public static (RoomChange?, OutgoingMessages) Put(
        SetRoomRetentionRequest cmd,
        [NotBody] Room room,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var days = cmd.Days!.Value;
        if (room.ChatRetentionDays == days)
            return (null, []);

        var now = clock.GetUtcNow();
        room.ChatRetentionDays = days;

        var change = room.Kind switch
        {
            RoomKind.Shared => RoomChange.Of(room).Noted(RoomEventKind.RetentionChanged, caller.Id, null, now, days),
            RoomKind.Direct => RoomChange.Of(room).AnnouncedOnly(RoomEventKind.RetentionChanged, caller.Id, null, now, days),
            _ => RoomChange.Quiet(room),
        };

        return (change, [LifecycleNotice.RoomChanged(room, room.People)]);
    }
}
