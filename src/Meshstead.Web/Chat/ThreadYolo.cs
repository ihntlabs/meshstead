using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine;

namespace Meshstead.Web.Chat;

public enum ThreadYoloOutcome { Ok, NotFound, Archived }

/// <summary>
/// Shared chat yolo toggle logic used by both the Web API (<see cref="SetThreadYoloEndpoint"/>)
/// and inbound channel <c>/yolo</c> commands.
/// </summary>
public static class ThreadYolo
{
    public static async Task<(ThreadYoloOutcome Outcome, DateTimeOffset? Until, OutgoingMessages Cascade)> SetAsync(
        IDocumentSession session,
        Guid threadId,
        Person caller,
        bool enabled,
        TimeProvider clock,
        CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread)
            return (ThreadYoloOutcome.NotFound, null, []);

        var room = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (room is null || room.Gone || room.OrgId != caller.OrgId || !room.People.Contains(caller.Id))
            return (ThreadYoloOutcome.NotFound, null, []);
        if (room.Archived)
            return (ThreadYoloOutcome.Archived, null, []);

        var now = clock.GetUtcNow();
        if (enabled)
        {
            var until = now + ConversationThread.YoloDuration;
            stream.AppendOne(new YoloTurnedOn(caller.Id, until, now));
            return (ThreadYoloOutcome.Ok, until, [LifecycleNotice.ThreadChanged(room, threadId)]);
        }

        if (thread.YoloUntil.ContainsKey(caller.Id))
        {
            var wasActive = thread.IsYoloActive(caller.Id, now);
            stream.AppendOne(new YoloTurnedOff(caller.Id, now));
            return (ThreadYoloOutcome.Ok, null, wasActive ? [LifecycleNotice.ThreadChanged(room, threadId)] : []);
        }

        return (ThreadYoloOutcome.Ok, null, []);
    }
}
