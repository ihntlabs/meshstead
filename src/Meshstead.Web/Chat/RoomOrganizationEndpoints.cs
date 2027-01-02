using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

public sealed record SetRoomFolderRequest(Guid? FolderId);

public static class PinRoomEndpoint
{
    public static async Task<(ProblemDetails, Room?, PersonChatOrganization?, CallerLiveRooms)> LoadAsync(
        Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.MemberAsync(roomId, caller, ct);
        if (problem != WolverineContinue.NoProblems)
            return (problem, null, null, CallerLiveRooms.Empty);

        var batch = session.CreateBatchQuery();
        var existingRead = batch.Load<PersonChatOrganization>(caller.Id);
        var liveRoomsRead = CallerLiveRooms.QueryInBatch(batch, caller);
        await batch.Execute(ct);

        return (WolverineContinue.NoProblems, room, await existingRead, new CallerLiveRooms((await liveRoomsRead).ToHashSet()));
    }

    public static ProblemDetails Validate(
        [NotBody] Room? room, [NotBody] PersonChatOrganization? existing, [NotBody] CallerLiveRooms liveRooms)
    {
        if (room!.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);

        var alreadyPinned = existing?.PinnedRooms.ContainsKey(room.Id) == true;
        var livePinnedCount = existing?.PinnedRooms.Keys.Count(liveRooms.RoomIds.Contains) ?? 0;
        if (!alreadyPinned && livePinnedCount >= PersonChatOrganization.MaxPinnedRooms)
            return Refusals.Conflict(PersonChatOrganization.MaxPinnedRoomsMessage);

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/rooms/{roomId}/pin"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Put(
        [NotBody] Person caller,
        [NotBody] Room? room,
        [NotBody] PersonChatOrganization? existing,
        [NotBody] CallerLiveRooms liveRooms,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (existing is null)
        {
            var created = PersonChatOrganization.Create(caller.Id, caller.OrgId, now);
            created.PinnedRooms[room!.Id] = now;
            return Storage.Insert(created);
        }

        var pruned = existing.PruneRooms(liveRooms.RoomIds);
        var added = existing.PinnedRooms.TryAdd(room!.Id, now);
        if (!added && !pruned)
            return Storage.Nothing<PersonChatOrganization>();

        existing.UpdatedAt = now;
        return Storage.Update(existing);
    }
}

public static class UnpinRoomEndpoint
{
    public static async Task<(ProblemDetails, Room?, PersonChatOrganization?)> LoadAsync(
        Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.MemberAsync(roomId, caller, ct);
        if (problem != WolverineContinue.NoProblems)
            return (problem, null, null);

        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        return (WolverineContinue.NoProblems, room, existing);
    }

    [WolverineDelete("/api/rooms/{roomId}/pin"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Delete(
        [NotBody] Room? room, [NotBody] PersonChatOrganization? existing, TimeProvider clock)
    {
        if (existing is null || !existing.PinnedRooms.Remove(room!.Id))
            return Storage.Nothing<PersonChatOrganization>();

        existing.UpdatedAt = clock.GetUtcNow();
        return Storage.Update(existing);
    }
}

public static class PutRoomFolderEndpoint
{
    public static async Task<(ProblemDetails, Room?, PersonChatOrganization?)> LoadAsync(
        Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.MemberAsync(roomId, caller, ct);
        if (problem != WolverineContinue.NoProblems)
            return (problem, null, null);

        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        return (WolverineContinue.NoProblems, room, existing);
    }

    public static ProblemDetails Validate(
        SetRoomFolderRequest? cmd, [NotBody] Room? room, [NotBody] PersonChatOrganization? existing)
    {
        if (room!.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);

        if (cmd?.FolderId is not { } folderId || folderId == Guid.Empty)
            return Refusals.BadRequest(PersonChatOrganization.FolderIdRequiredMessage);

        if (existing is null || !existing.Folders.Any(f => f.Id == folderId))
            return Refusals.NotFound();

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/rooms/{roomId}/folder"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Put(
        SetRoomFolderRequest cmd, [NotBody] Room? room, [NotBody] PersonChatOrganization? existing, TimeProvider clock)
    {
        var folderId = cmd.FolderId!.Value;
        if (existing!.RoomFolders.TryGetValue(room!.Id, out var current) && current == folderId)
            return Storage.Nothing<PersonChatOrganization>();

        existing.RoomFolders[room.Id] = folderId;
        existing.UpdatedAt = clock.GetUtcNow();
        return Storage.Update(existing);
    }
}

public static class ClearRoomFolderEndpoint
{
    public static async Task<(ProblemDetails, Room?, PersonChatOrganization?)> LoadAsync(
        Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.MemberAsync(roomId, caller, ct);
        if (problem != WolverineContinue.NoProblems)
            return (problem, null, null);

        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        return (WolverineContinue.NoProblems, room, existing);
    }

    [WolverineDelete("/api/rooms/{roomId}/folder"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Delete(
        [NotBody] Room? room, [NotBody] PersonChatOrganization? existing, TimeProvider clock)
    {
        if (existing is null || !existing.RoomFolders.Remove(room!.Id))
            return Storage.Nothing<PersonChatOrganization>();

        existing.UpdatedAt = clock.GetUtcNow();
        return Storage.Update(existing);
    }
}
