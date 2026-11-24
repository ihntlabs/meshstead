using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// An admin turned the org's workspace network off, and it was stored: close every connection the org's workspaces have open at once.
/// Sent by the switch's endpoint in the commit that stores the change (a durable outbox, so it survives a restart), and run on its own
/// <see cref="Queue"/> queue so a cut waits behind no tool call. Handled by <c>CutRelaysHandler</c>. The org's id only.
/// </summary>
[MessageIdentity("meshstead.egress.network-turned-off.v1")]
public sealed record WorkspaceNetworkTurnedOff(Guid OrgId)
{
    /// <summary>The local queue this message runs on (Program.cs routes it by type).</summary>
    public const string Queue = "egress";
}

/// <summary>
/// A Git connection was replaced or removed, and the store commit landed: revoke that connection id everywhere it is leased.
/// The id only - never an account, a provider answer or any part of the secret. Sent by the Git connections endpoints in the same
/// commit that stores the replacement or removal (a durable outbox, so it survives a restart); a commit that fails sends none, so a
/// connection a person still has is never cut. Run on the cut's own <see cref="Queue"/> so it waits behind no tool call. Handled by
/// <c>CutRelaysHandler</c>.
/// </summary>
[MessageIdentity("meshstead.egress.git-connection-revoked.v1")]
public sealed record GitConnectionRevoked(Guid ConnectionId)
{
    /// <summary>The egress queue this message runs on (Program.cs routes it by type): the network cut's own.</summary>
    public const string Queue = WorkspaceNetworkTurnedOff.Queue;
}
