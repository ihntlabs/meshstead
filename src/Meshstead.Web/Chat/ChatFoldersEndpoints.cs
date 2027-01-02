using Marten;
using Marten.Services.BatchQuerying;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

/// <summary>
/// Non-deleted rooms in the caller's org where the caller is a current participant.
/// Archived accessible rooms (<c>ArchivedAt != null</c>) ARE included so pruning never removes
/// pins or folder assignments on accessible archived rooms.
/// </summary>
public sealed class CallerLiveRooms(IReadOnlySet<Guid> roomIds)
{
    public static readonly CallerLiveRooms Empty = new(new HashSet<Guid>());
    public IReadOnlySet<Guid> RoomIds { get; } = roomIds;

    public static Task<IReadOnlyList<Guid>> QueryInBatch(IBatchedQuery batch, Person caller) =>
        batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.People.Contains(caller.Id) && r.DeletingAt == null)
            .Select(r => r.Id)
            .ToList();
}

public sealed record ChatFolderView(Guid Id, string Name)
{
    public static IReadOnlyList<ChatFolderView> SortedFrom(PersonChatOrganization? org) =>
        org is null || org.Folders.Count == 0
            ? []
            : [.. org.Folders
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.CreatedAt)
                .ThenBy(f => f.Id)
                .Select(f => new ChatFolderView(f.Id, f.Name))];
}

public sealed record ChatFolderCreated(Guid Id, string Name) : CreationResponse($"/api/me/chat-folders/{Id}");
public sealed record CreateChatFolderRequest(string? Name);
public sealed record RenameChatFolderRequest(string? Name);

public static class ListChatFoldersEndpoint
{
    public static Task<PersonChatOrganization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<PersonChatOrganization>(caller.Id, ct);

    [WolverineGet("/api/me/chat-folders")]
    public static IReadOnlyList<ChatFolderView> Get([NotBody] PersonChatOrganization? org) =>
        ChatFolderView.SortedFrom(org);
}

public static class CreateChatFolderEndpoint
{
    public static async Task<(PersonChatOrganization?, CallerLiveRooms)> LoadAsync(
        [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var existingRead = batch.Load<PersonChatOrganization>(caller.Id);
        var liveRoomsRead = CallerLiveRooms.QueryInBatch(batch, caller);
        await batch.Execute(ct);

        return (await existingRead, new CallerLiveRooms((await liveRoomsRead).ToHashSet()));
    }

    public static ProblemDetails Validate(CreateChatFolderRequest? cmd, [NotBody] PersonChatOrganization? existing)
    {
        var (trimmed, err) = PersonChatOrganization.ValidateFolderName(cmd?.Name);
        if (err is not null)
            return Refusals.BadRequest(err);

        if (existing?.HasFolderNamed(trimmed!) == true)
            return Refusals.Conflict(PersonChatOrganization.DuplicateFolderNameMessage);

        if ((existing?.Folders.Count ?? 0) >= PersonChatOrganization.MaxFolders)
            return Refusals.Conflict(PersonChatOrganization.MaxFoldersMessage);

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/me/chat-folders")]
    public static (ChatFolderCreated, IStorageAction<PersonChatOrganization>) Post(
        CreateChatFolderRequest cmd,
        [NotBody] Person caller,
        [NotBody] PersonChatOrganization? existing,
        [NotBody] CallerLiveRooms liveRooms,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var trimmed = PersonChatOrganization.ValidateFolderName(cmd.Name).Trimmed!;
        var folder = new PersonRoomFolder { Id = Guid.NewGuid(), Name = trimmed, CreatedAt = now };

        if (existing is null)
        {
            var created = PersonChatOrganization.Create(caller.Id, caller.OrgId, now);
            created.Folders.Add(folder);
            return (new ChatFolderCreated(folder.Id, folder.Name), Storage.Insert(created));
        }

        existing.PruneRooms(liveRooms.RoomIds);
        existing.Folders.Add(folder);
        existing.UpdatedAt = now;
        return (new ChatFolderCreated(folder.Id, folder.Name), Storage.Update(existing));
    }
}

public static class RenameChatFolderEndpoint
{
    public static async Task<(ProblemDetails, PersonChatOrganization?)> LoadAsync(
        Guid folderId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        return existing is null || !existing.Folders.Any(f => f.Id == folderId)
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, existing);
    }

    public static ProblemDetails Validate(
        Guid folderId, RenameChatFolderRequest? cmd, [NotBody] PersonChatOrganization? existing)
    {
        var (trimmed, err) = PersonChatOrganization.ValidateFolderName(cmd?.Name);
        if (err is not null)
            return Refusals.BadRequest(err);

        if (existing!.HasFolderNamed(trimmed!, exceptFolderId: folderId))
            return Refusals.Conflict(PersonChatOrganization.DuplicateFolderNameMessage);

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/me/chat-folders/{folderId}")]
    public static (ChatFolderView, IStorageAction<PersonChatOrganization>) Put(
        Guid folderId,
        RenameChatFolderRequest cmd,
        [NotBody] PersonChatOrganization? existing,
        TimeProvider clock)
    {
        var trimmed = PersonChatOrganization.ValidateFolderName(cmd.Name).Trimmed!;
        var folder = existing!.Folders.First(f => f.Id == folderId);
        if (string.Equals(folder.Name, trimmed, StringComparison.Ordinal))
            return (new ChatFolderView(folder.Id, folder.Name), Storage.Nothing<PersonChatOrganization>());

        folder.Name = trimmed;
        existing.UpdatedAt = clock.GetUtcNow();
        return (new ChatFolderView(folder.Id, folder.Name), Storage.Update(existing));
    }
}

public static class DeleteChatFolderEndpoint
{
    public static async Task<(ProblemDetails, PersonChatOrganization?)> LoadAsync(
        Guid folderId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        return existing is null || !existing.Folders.Any(f => f.Id == folderId)
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, existing);
    }

    [WolverineDelete("/api/me/chat-folders/{folderId}"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Delete(
        Guid folderId, [NotBody] PersonChatOrganization? existing, TimeProvider clock)
    {
        existing!.RemoveFolder(folderId);
        existing.UpdatedAt = clock.GetUtcNow();
        return Storage.Update(existing);
    }
}
