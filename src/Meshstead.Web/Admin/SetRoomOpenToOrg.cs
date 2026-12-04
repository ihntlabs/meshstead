using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record SetRoomOpenToOrg(bool? OpenToOrg);

public sealed record OrgPeopleIds(IReadOnlyList<Guid> Ids);

public static class SetRoomOpenToOrgEndpoint
{
    public static async Task<(ProblemDetails, Room?, OrgPeopleIds)> LoadAsync(
        Guid roomId,
        SetRoomOpenToOrg? cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var (problem, room) = await session.ManagedAsync(roomId, caller, ct);
        if (room is null) return (problem, null, new OrgPeopleIds([]));

        var ids = cmd?.OpenToOrg == true
            ? await RoomRules.OrgPersonIdsAsync(session, room.OrgId, ct)
            : [];
        return (problem, room, new OrgPeopleIds(ids));
    }

    public static ProblemDetails Validate(SetRoomOpenToOrg? cmd, [NotBody] Room room, [NotBody] OrgPeopleIds orgPeople)
    {
        if (cmd?.OpenToOrg is null)
            return Refusals.BadRequest("Say whether everyone in the organization is included.");
        if (cmd.OpenToOrg == true && room.Archived && orgPeople.Ids.Except(room.People).Any())
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/rooms/{roomId}/open-to-org"), EmptyResponse]
    public static (RoomChange, OutgoingMessages) Put(
        SetRoomOpenToOrg cmd,
        [NotBody] Room room,
        [NotBody] Person caller,
        [NotBody] OrgPeopleIds orgPeople,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        List<Guid> before = [.. room.People];
        var nextOpen = cmd.OpenToOrg!.Value;
        var changed = room.OpenToOrg != nextOpen;
        room.OpenToOrg = nextOpen;

        var added = 0;
        if (nextOpen)
        {
            foreach (var pid in orgPeople.Ids)
            {
                if (!room.People.Contains(pid))
                {
                    RoomOwnership.Join(room, pid, now);
                    added++;
                }
            }
        }

        var change = RoomChange.Of(room);
        if (added > 0)
            change.Noted(RoomEventKind.PeopleChanged, caller.Id, null, now);
        OutgoingMessages cascade = changed || added > 0
            ? [LifecycleNotice.RoomChanged(room, before)]
            : [];
        return (change, cascade);
    }
}
