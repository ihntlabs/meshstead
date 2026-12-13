using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record SetRoomAllowMemberYolo(bool? AllowMemberYolo);

public static class SetRoomAllowMemberYoloEndpoint
{
    public static Task<(ProblemDetails, Room?)> LoadAsync(
        Guid roomId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.ManagedAsync(roomId, caller, ct);

    public static ProblemDetails Validate(SetRoomAllowMemberYolo? cmd, [NotBody] Room room)
    {
        if (cmd?.AllowMemberYolo is null)
            return Refusals.BadRequest("Say whether members can use auto-approve in this room.");
        if (room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/rooms/{roomId}/allow-member-yolo"), EmptyResponse]
    public static (RoomChange, OutgoingMessages) Put(
        SetRoomAllowMemberYolo cmd,
        [NotBody] Room room)
    {
        List<Guid> before = [.. room.People];
        var next = cmd.AllowMemberYolo!.Value;
        var changed = room.AllowMemberYolo != next;
        room.AllowMemberYolo = next;

        var change = RoomChange.Of(room);
        OutgoingMessages cascade = changed ? [LifecycleNotice.RoomChanged(room, before)] : [];
        return (change, cascade);
    }
}
