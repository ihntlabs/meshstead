using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools.Git;

/// <summary>
/// One workspace command's resolution of a registered Git provider: the non-secret transport descriptor a run carries, the
/// provider it names, the connection's id (what revocation and audit key by; <see cref="Guid.Empty"/>-less, null when the store
/// could not say), and the in-memory lease that alone holds the secret. The lease is null when the provider's connection exists
/// but cannot be used now (its secret no longer opens, it was revoked late, or the store could not be read): the window then
/// fails closed for that provider instead of mistaking it for "no connection". A provider the speaker has not connected names no
/// option at all, so anonymous Git stays available.
/// </summary>
public enum GitBrokerGuardrail
{
    Unrestricted = 0,
    UnattendedGuard = 1,
}

public sealed record GitTransportOption(
    GitTransport Transport, IGitConnectionKind Provider, Guid? ConnectionId, GitConnectionLease? Lease, IReadOnlyList<string>? SignedHosts = null,
    GitBrokerGuardrail Guardrail = GitBrokerGuardrail.Unrestricted)
{
    /// <summary>The provider's API hosts this connection's credential may be sent to: those among the origins it recorded. Never null;
    /// empty signs for none. The descriptor names the same ones.</summary>
    public IReadOnlyList<string> SignedHosts { get; init; } = SignedHosts ?? [];

    /// <summary>Every member; the provider by its kind id and the lease by its own token-free form, so no printed option can
    /// hold anything but ids and the descriptor.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Transport = ").Append(Transport).Append(", Provider = ").Append(Provider.Id)
            .Append(", ConnectionId = ").Append(ConnectionId).Append(", Lease = ").Append(Lease);
        return true;
    }
}
