using Meshstead.Connections;
using Meshstead.Messages;

namespace Meshstead.Tools;

public static class CutRelaysHandler
{
    /// <summary>
    /// Cuts every open relay of the org whose workspace network was turned off. Idempotent: <see cref="EgressWindows.CutOrg"/> of an org
    /// with nothing open does nothing, so a message that is delivered twice cuts nothing more. It does not read the switch: a cut that
    /// runs after an admin has turned the network on again still cuts (closed is the safe side, and the next command opens a new window).
    /// </summary>
    public static void Handle(WorkspaceNetworkTurnedOff message, EgressWindows windows) => windows.CutOrg(new OrgId(message.OrgId));

    /// <summary>
    /// Revokes one Git connection id everywhere it is leased: <see cref="EgressWindows.CutConnection"/> tombstones it, disposes its
    /// leases and cuts its connections. Idempotent, and a message delivered twice (a redelivered outbox row) cuts nothing more.
    /// </summary>
    public static void Handle(GitConnectionRevoked message, EgressWindows windows, ConnectionTokenRefresher? refresher = null)
    {
        windows.CutConnection(message.ConnectionId);
        refresher?.Invalidate(message.ConnectionId);
    }
}
