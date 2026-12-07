using Meshstead.Orgs;

namespace Meshstead.Tools;

/// <summary>Secret-free summary of an org-approved non-HTTPS/LAN endpoint surfaced to workspace agents in turn context.</summary>
public sealed record NetworkDestinationLine(
    string Host,
    int Port,
    string? Alias,
    string? SshUser,
    string? Notes,
    bool AllowSelfHost,
    string? SshKey = null);

/// <summary>Reads an org's approved network endpoints for agent turn prompts without coupling <c>Meshstead.Agent</c> to <c>Meshstead.Tools</c>.</summary>
public interface INetworkDestinationReader
{
    Task<IReadOnlyList<NetworkDestinationLine>> ListForOrgAsync(OrgId org, CancellationToken ct);
}
