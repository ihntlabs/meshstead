using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Attributes;

namespace Meshstead.Web.Lifecycle;

/// <summary>A room was archived: its waiting turns are skipped and its waiting cards declined. Published in the archive's commit.</summary>
[MessageIdentity("meshstead.room.archived.v1")]
public sealed record RoomArchived(Guid RoomId);

/// <summary>
/// Quietens an archived room's chats. For each chat, under its lock (<see cref="TurnWriter"/>, the one write path), every turn
/// still waiting to start is skipped as "room-archived"; then each pending approval is sent to be declined for the same reason
/// (<see cref="ExpireApproval"/>, which declines only while the room is still archived). Turns that are running or parked are
/// not touched here: a running one ends at its next step, a parked one when its card is declined, and a turn waiting to carry
/// on after its card was answered when it is handed the thread (<see cref="TurnLoader"/> refuses the archived room).
/// Safe to run again: a second run finds nothing waiting.
/// <para>
/// It reads through the handler's own session, so Wolverine makes the chain transactional: the declines it returns go out
/// through the Marten outbox, after a commit that has nothing staged (each chat's skips are <see cref="TurnWriter"/>'s own
/// commits).
/// </para>
/// </summary>
public static class RoomArchivedHandler
{
    public static async Task<OutgoingMessages> Handle(RoomArchived m, IQuerySession q, TurnWriter writer, ILogger<RoomArchived> log, CancellationToken ct)
    {
        if (await q.LoadAsync<Room>(m.RoomId, ct) is not { Archived: true })
        {
            // Restored (or deleted) before this ran: nothing to quieten.
            log.LogInformation("Room {RoomId} is no longer archived; leaving its turns alone.", m.RoomId);
            return [];
        }
        var threads = await q.Query<ConversationThread>().Where(t => t.RoomId == m.RoomId && t.ClosedAt == null).ToListAsync(ct);

        var cascade = new OutgoingMessages();
        foreach (var thread in threads)
        {
            if (thread.Waiting.Any(w => !w.Resume))
            {
                // The turn id is only for the guard's record read, which this write has no use for. The next commit replaces
                // this call with a thread write that takes no turn id and asks no guard.
                await writer.WriteAsync(thread.Id, Guid.Empty, _ => true, w =>
                {
                    foreach (var waiting in w.Stream.Aggregate!.Waiting.Where(x => !x.Resume))
                        w.Stream.AppendOne(new TurnSkipped(waiting.TurnId, waiting.Agent, waiting.TriggerMessageId, Approvals.RoomArchivedReason));
                    return ValueTask.CompletedTask;
                }, ct);
            }
            foreach (var approval in thread.PendingApprovals.Values)
                cascade.Add(new ExpireApproval(thread.Id, approval.TurnId, approval.CallId, Approvals.RoomArchivedReason));
        }
        return cascade;
    }
}
