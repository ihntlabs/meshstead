using System.Collections.Frozen;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public sealed record TransferRoom(Guid PersonId);

/// <summary>
/// The org role of the person a room is being handed to, keyed as <see cref="RoomOwnership.CanOwn"/> reads it.
/// <see cref="None"/> for no such person and for one in another org, and for a caller the gate refused (nothing was read for them).
/// </summary>
public sealed record TransferTarget(IReadOnlyDictionary<PersonId, OrgRole> Roles)
{
    /// <summary>No role: what a refused caller is handed, and what a missing person or one of another org holds.</summary>
    public static TransferTarget None { get; } = new(FrozenDictionary<PersonId, OrgRole>.Empty);
}

public static class TransferRoomEndpoint
{
    public const string CannotOwnTitle = "Only someone in the room can look after it.";

    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org. Anything but
    /// a continue stops here, as a 403 problem (another member) or a 404 problem (anyone else, a private room), each with the
    /// fixed RFC body, with an empty <see cref="TransferTarget"/>: the target is read only once the gate has allowed the caller.
    /// The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static async Task<(ProblemDetails, Room?, TransferTarget)> LoadAsync(Guid roomId, TransferRoom cmd, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.ManagedAsync(roomId, caller, ct);
        if (room is null) return (problem, null, TransferTarget.None);

        var target = await session.LoadAsync<Person>(cmd.PersonId, ct);
        return (problem, room, target is null || target.OrgId != room.OrgId
            ? TransferTarget.None
            : new TransferTarget(new Dictionary<PersonId, OrgRole> { [new PersonId(target.Id)] = target.Role }));
    }

    /// <summary>After the gate: 400 unless the person is in the room and known to the org (<see cref="RoomOwnership.CanOwn"/>).</summary>
    public static ProblemDetails Validate(TransferRoom cmd, [NotBody] Room room, [NotBody] TransferTarget target) =>
        RoomOwnership.CanOwn(room, cmd.PersonId, target.Roles)
            ? WolverineContinue.NoProblems
            : Refusals.BadRequest(CannotOwnTitle);

    /// <summary>
    /// Hands a shared room to someone in it. Audited and noted as <see cref="RoomEventKind.OwnerChanged"/>,
    /// and open pages told, in the endpoint's one commit. The current owner is left exactly as is: no change and nothing
    /// sent. 204.
    /// </summary>
    [WolverinePut("/api/rooms/{roomId}/owner"), EmptyResponse]
    public static (RoomChange?, LifecycleNotice?) Put(TransferRoom cmd, [NotBody] Room room, [NotBody] Person caller, TimeProvider clock)
    {
        if (room.Owner == cmd.PersonId) return (null, null);

        room.Owner = cmd.PersonId;
        return (RoomChange.Of(room).Noted(RoomEventKind.OwnerChanged, caller.Id, cmd.PersonId, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People));
    }
}
