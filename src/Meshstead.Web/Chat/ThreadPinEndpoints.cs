using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

/// <summary>
/// Open (<c>ClosedAt == null</c>) threads belonging to non-deleted rooms in the caller's org where
/// the caller is a participant (archived accessible rooms included).
/// </summary>
public sealed class CallerLiveThreads(IReadOnlySet<Guid> threadIds)
{
    public static readonly CallerLiveThreads Empty = new(new HashSet<Guid>());
    public IReadOnlySet<Guid> ThreadIds { get; } = threadIds;

    public static bool IsMainThread(Room room, Guid threadId) =>
        room.MainThreadId == threadId
        || (room.Kind is RoomKind.Shared or RoomKind.Direct && Room.MainThreadIdFor(room.Id) == threadId);

    public static async Task<CallerLiveThreads> LoadAsync(IQuerySession session, Person caller, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var roomsTask = CallerLiveRooms.QueryInBatch(batch, caller);
        var threadsTask = batch.Query<ConversationThread>()
            .Where(t => t.OrgId == caller.OrgId && t.ClosedAt == null)
            .Select(t => new { t.Id, t.RoomId })
            .ToList();
        await batch.Execute(ct);

        var liveRoomIds = (await roomsTask).ToHashSet();
        var liveThreadIds = (await threadsTask)
            .Where(t => liveRoomIds.Contains(t.RoomId))
            .Select(t => t.Id)
            .ToHashSet();
        return new CallerLiveThreads(liveThreadIds);
    }
}

public static class PinThreadEndpoint
{
    public static async Task<(ProblemDetails, ConversationThread?, Room?, PersonChatOrganization?, CallerLiveThreads)> LoadAsync(
        Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (problem != WolverineContinue.NoProblems)
            return (problem, null, null, null, CallerLiveThreads.Empty);

        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        var liveThreads = existing is not null && existing.PinnedThreads.Count > 0
            ? await CallerLiveThreads.LoadAsync(session, caller, ct)
            : CallerLiveThreads.Empty;

        return (WolverineContinue.NoProblems, thread, room, existing, liveThreads);
    }

    public static ProblemDetails Validate(
        [NotBody] ConversationThread? thread,
        [NotBody] Room? room,
        [NotBody] PersonChatOrganization? existing,
        [NotBody] CallerLiveThreads liveThreads)
    {
        if (room!.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);

        if (CallerLiveThreads.IsMainThread(room, thread!.Id))
            return Refusals.BadRequest(PersonChatOrganization.MainChannelAlreadyAnchoredMessage);

        var alreadyPinned = existing?.PinnedThreads.ContainsKey(thread.Id) == true;
        var livePinnedCount = existing?.PinnedThreads.Keys.Count(liveThreads.ThreadIds.Contains) ?? 0;
        if (!alreadyPinned && livePinnedCount >= PersonChatOrganization.MaxPinnedThreads)
            return Refusals.Conflict(PersonChatOrganization.MaxPinnedThreadsMessage);

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/threads/{threadId}/pin"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Put(
        [NotBody] Person caller,
        [NotBody] ConversationThread? thread,
        [NotBody] PersonChatOrganization? existing,
        [NotBody] CallerLiveThreads liveThreads,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (existing is null)
        {
            var created = PersonChatOrganization.Create(caller.Id, caller.OrgId, now);
            created.PinnedThreads[thread!.Id] = now;
            return Storage.Insert(created);
        }

        var pruned = existing.PinnedThreads.Count > 0 && existing.PruneThreads(liveThreads.ThreadIds);
        var added = existing.PinnedThreads.TryAdd(thread!.Id, now);
        if (!added && !pruned)
            return Storage.Nothing<PersonChatOrganization>();

        existing.UpdatedAt = now;
        return Storage.Update(existing);
    }
}

public static class UnpinThreadEndpoint
{
    public static async Task<(ProblemDetails, ConversationThread?, Room?, PersonChatOrganization?)> LoadAsync(
        Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (problem != WolverineContinue.NoProblems)
            return (problem, null, null, null);

        var existing = await session.LoadAsync<PersonChatOrganization>(caller.Id, ct);
        return (WolverineContinue.NoProblems, thread, room, existing);
    }

    [WolverineDelete("/api/threads/{threadId}/pin"), EmptyResponse]
    public static IStorageAction<PersonChatOrganization> Delete(
        [NotBody] ConversationThread? thread, [NotBody] PersonChatOrganization? existing, TimeProvider clock)
    {
        if (existing is null || !existing.PinnedThreads.Remove(thread!.Id))
            return Storage.Nothing<PersonChatOrganization>();

        existing.UpdatedAt = clock.GetUtcNow();
        return Storage.Update(existing);
    }
}
