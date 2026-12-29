using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

/// <summary>Loaded target person for a 1:1 direct room, distinct from <see cref="Person"/> caller.</summary>
public sealed record DirectRoomTarget(Person Person);

public static class DirectRoomEndpoint
{
    /// <summary>
    /// Validates the target person id and loads the target person and any existing direct room in one batch.
    /// Refuses with 400 when targeting self, or 404 when missing or in another org.
    /// </summary>
    public static async Task<(ProblemDetails, DirectRoomTarget?, Room?)> LoadAsync(
        Guid personId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        if (personId == caller.Id)
            return (Refusals.BadRequest("Cannot open a direct room with yourself."), null, null);

        var roomId = Room.DirectRoomId(new PersonId(caller.Id), new PersonId(personId));
        var batch = session.CreateBatchQuery();
        var targetRead = batch.Load<Person>(personId);
        var roomRead = batch.Load<Room>(roomId);
        await batch.Execute(ct);

        var target = await targetRead;
        if (target is null || target.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        return (WolverineContinue.NoProblems, new DirectRoomTarget(target), await roomRead);
    }

    public static ProblemDetails Validate([NotBody] DirectRoomTarget target, [NotBody] Room? existing) =>
        existing is null && (target.Person.DisabledAt is not null || target.Person.ErasedAt is not null)
            ? Refusals.Conflict("Cannot start a direct chat with a deactivated or erased member.")
            : WolverineContinue.NoProblems;

    /// <summary>
    /// Opens (creating on first call) the caller's deterministic 1:1 direct room with another person in the org.
    /// </summary>
    [WolverinePost("/api/people/{personId}/direct-room")]
    public static (RoomCreated, IStorageAction<Room>) Post(
        [NotBody] DirectRoomTarget target, [NotBody] Room? existing, [NotBody] Person caller)
    {
        if (existing is not null)
            return (new RoomCreated(existing.Id), Storage.Nothing<Room>());

        var id = Room.DirectRoomId(new PersonId(caller.Id), new PersonId(target.Person.Id));
        return (new RoomCreated(id), Storage.Store(new Room
        {
            Id = id,
            OrgId = caller.OrgId,
            Kind = RoomKind.Direct,
            Name = "",
            People = [caller.Id, target.Person.Id],
            Agents = [],
        }));
    }
}
