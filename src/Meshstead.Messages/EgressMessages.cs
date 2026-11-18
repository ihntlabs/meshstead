using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// An admin turned the org's workspace network off, and it was stored: close every connection the org's workspaces have open at once.
/// Sent by the switch's endpoint in the commit that stores the change (a durable outbox, so it survives a restart), and run on its own
/// <see cref="Queue"/> queue so a cut waits behind no tool call. Handled by <c>CutRelaysHandler</c>. The org's id only.
/// </summary>
[MessageIdentity("meshstead.egress.workspace-network-turned-off.v1")]
public sealed record WorkspaceNetworkTurnedOff(Guid OrgId)
{
    /// <summary>The local queue this message runs on (Program.cs routes it by type).</summary>
    public const string Queue = "egress";
}
