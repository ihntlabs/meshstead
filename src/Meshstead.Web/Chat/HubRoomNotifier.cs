using Microsoft.AspNetCore.SignalR;

namespace Meshstead.Web.Chat;

/// <summary>
/// Tells people's open pages that a room or a chat changed (<see cref="LifecycleNotice"/>). It sends the ids alone, to
/// every connection of each listed person whether or not it has joined a thread; what changed is read back through the
/// usual gates, so a notice tells nobody anything they could not already read.
/// </summary>
public sealed class HubRoomNotifier(IHubContext<ChatHub> hub, ConnectionRegistry registry)
{
    public const string RoomChanged = "roomChanged";
    public const string RoomDeleted = "roomDeleted";
    public const string ThreadDeleted = "threadDeleted";

    public async Task Send(LifecycleNotice notice)
    {
        var connections = notice.People.Distinct().SelectMany(p => registry.ConnectionsOf(new PersonId(p))).ToList();
        if (connections.Count > 0)
            await hub.Clients.Clients(connections).SendAsync(notice.Event, new { roomId = notice.RoomId, threadId = notice.ThreadId });
    }
}
