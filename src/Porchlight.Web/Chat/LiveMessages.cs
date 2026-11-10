using Marten;
using Microsoft.AspNetCore.SignalR;
using Porchlight.Rooms;
using Porchlight.Turns;

namespace Porchlight.Web.Chat;

/// <summary>Broadcast a stored person's message, after its transaction committed (cascaded through the outbox).</summary>
public sealed record BroadcastMessage(Guid MessageId);

/// <summary>A thread's listening agents changed (engaged, sent away, idle, drift).</summary>
public sealed record EngagementChanged(Guid ThreadId);

/// <summary>Published when a room's people change, so removed people's connections leave its threads.</summary>
public sealed record RoomPeopleChanged(Guid RoomId, List<Guid> Removed);

public static class BroadcastMessageHandler
{
    public static async Task Handle(BroadcastMessage m, IDocumentStore store, ITurnNotifier notifier, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        if (await q.LoadAsync<MessageRecord>(m.MessageId, ct) is { } record)
            await notifier.MessagePosted(record);
    }
}

public static class RoomPeopleChangedHandler
{
    public static async Task Handle(RoomPeopleChanged m, IDocumentStore store, ConnectionRegistry registry, IHubContext<ChatHub> hub, RoomMembershipCache membership, CancellationToken ct)
    {
        // First, so deltas stop at once; the connections below are dropped from the groups right after.
        membership.Evict(m.RoomId);
        await using var q = store.QuerySession();
        var threads = await q.Query<ConversationThread>().Where(t => t.RoomId == m.RoomId).Select(t => t.Id).ToListAsync(ct);

        foreach (var person in m.Removed)
        foreach (var connection in registry.ConnectionsOf(new PersonId(person)))
        foreach (var thread in threads)
        {
            registry.Leave(connection, thread);
            await hub.Groups.RemoveFromGroupAsync(connection, ChatHub.Group(thread), ct);
        }
    }
}

public static class EngagementChangedHandler
{
    public static Task Handle(EngagementChanged m, HubTurnNotifier hub) => hub.ListeningChanged(m.ThreadId);
}
