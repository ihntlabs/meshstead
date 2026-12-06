using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Chat;

public sealed record MainThreadOpened(Guid ThreadId);

public static class MainThreadEndpoint
{
    public static async Task<(ProblemDetails, Room?, ConversationThread?)> LoadAsync(
        Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var (problem, room) = await session.MemberAsync(roomId, caller, ct);
        if (room is null)
            return (problem, null, null);

        var candidateId = room.MainThreadId ?? Room.MainThreadIdFor(room.Id);
        var existingThread = await session.LoadAsync<ConversationThread>(candidateId, ct);
        return (WolverineContinue.NoProblems, room, existingThread);
    }

    public static ProblemDetails Validate([NotBody] Room room, [NotBody] ConversationThread? existingThread)
    {
        if (room.Kind == RoomKind.Private)
            return Refusals.BadRequest("Private rooms do not have a main channel stream.");
        if ((existingThread is null or { Closed: true }) && room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Opens (creating on first call) the deterministic primary channel stream for a Shared or Direct room.
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/main-thread")]
    public static (MainThreadOpened, IStorageAction<Room>, IMartenOp?) Post(
        [NotBody] Room room, [NotBody] ConversationThread? existingThread, [NotBody] Person caller)
    {
        if (existingThread is { Closed: false })
        {
            if (room.MainThreadId != existingThread.Id)
            {
                room.MainThreadId = existingThread.Id;
                return (new MainThreadOpened(existingThread.Id), Storage.Store(room), null);
            }

            return (new MainThreadOpened(existingThread.Id), Storage.Nothing<Room>(), null);
        }

        var threadId = Room.MainThreadIdFor(room.Id);
        var title = room.Kind == RoomKind.Direct ? "Direct messages" : room.Name;
        room.MainThreadId = threadId;
        return (
            new MainThreadOpened(threadId),
            Storage.Store(room),
            MartenOps.StartStream<ConversationThread>(threadId, new ThreadStarted(threadId, room.Id, room.OrgId, title, caller.Id))
        );
    }
}
