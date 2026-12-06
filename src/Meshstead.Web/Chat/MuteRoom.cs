using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

public static class MuteRoomEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync"/>): continues for someone in the room,
    /// otherwise returns 404.
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(
        Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    public static ProblemDetails Validate(SetMuteRequest? cmd) => MuteThreadEndpoint.Validate(cmd);

    /// <summary>
    /// Sets the caller's per-room notification preference (All, MentionsOnly, or Muted with optional duration).
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/mute"), EmptyResponse]
    public static Store<RoomNotificationPref> Put(
        Guid roomId,
        SetMuteRequest cmd,
        [NotBody] Room room,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var level = cmd.Level!.Value;
        DateTimeOffset? mutedUntil = level != NotificationLevel.All && cmd.DurationMinutes is { } mins
            ? clock.GetUtcNow().AddMinutes(mins)
            : null;

        return Storage.Store(new RoomNotificationPref
        {
            Id = RoomNotificationPref.IdFor(caller.Id, room.Id),
            PersonId = caller.Id,
            RoomId = room.Id,
            Level = level,
            MutedUntil = mutedUntil,
        });
    }
}
