using Meshstead.Messages;

namespace Meshstead.Tools;

public static class CutRelaysHandler
{
    /// <summary>
    /// Cuts every open relay of the org whose workspace network was turned off. Idempotent: <see cref="EgressWindows.CutOrg"/> of an org
    /// with nothing open does nothing, so a message that is delivered twice cuts nothing more. It does not read the switch: a cut that
    /// runs after an admin has turned the network on again still cuts (closed is the safe side, and the next command opens a new window).
    /// </summary>
    public static void Handle(WorkspaceNetworkTurnedOff message, IWorkspaceRelays relays) => relays.CutOrg(new OrgId(message.OrgId));
}
