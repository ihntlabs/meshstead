using Marten;
using Meshstead.Rooms;
using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Chat;

/// <summary>
/// Pushes <c>threadActivityChanged</c> (thread id only) to connections currently joined to the thread
/// whose person is still a current member of its room.
/// </summary>
public sealed class HubThreadActivityNotifier(
    IHubContext<ChatHub> hub,
    ConnectionRegistry registry,
    IDocumentStore store,
    ILogger<HubThreadActivityNotifier> logger) : IThreadActivityNotifier
{
    public const string ThreadActivityChanged = "threadActivityChanged";

    public async Task ActivityChangedAsync(Guid threadId, Guid roomId, CancellationToken ct = default)
    {
        try
        {
            var joined = registry.InThread(threadId);
            if (joined.Count == 0) return;

            await using var q = store.QuerySession();
            var room = await q.LoadAsync<Room>(roomId, ct);
            if (room is null || room.Gone) return;

            var recipients = joined
                .Where(c => room.People.Contains(c.Person.Value))
                .Select(c => c.ConnectionId)
                .ToList();
            if (recipients.Count > 0)
                await hub.Clients.Clients(recipients).SendAsync(ThreadActivityChanged, new { threadId }, ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Thread activity notification could not be sent for thread {ThreadId}.", threadId);
        }
    }
}
