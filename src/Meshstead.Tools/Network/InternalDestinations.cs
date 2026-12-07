using Marten;

namespace Meshstead.Tools;

/// <summary>
/// The org's internal destinations, read: the one reader of <see cref="InternalDestination"/>. A lookup matches exactly one host
/// and one port in one org, never a neighbour: the host is normalised as the entries are, and the port must be equal.
/// </summary>
public sealed class InternalDestinations(IQuerySession q) : INetworkDestinationReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<NetworkDestinationLine>> ListForOrgAsync(OrgId org, CancellationToken ct) =>
        [.. (await ListAsync(org, ct)).Select(d => new NetworkDestinationLine(d.Host, d.Port, d.Alias, d.SshUser, d.Notes, d.AllowSelfHost, d.SshKey))];
    /// <summary>
    /// The unique index on (org, host, port), under a fixed name, so a writer can tell "another admin listed it at the same moment"
    /// (<see cref="StoreRaces.IsUniqueViolationOn"/>) from any other violation.
    /// </summary>
    public const string UniqueIndex = "internal_destination_org_host_port";

    /// <summary>The entry for exactly <paramref name="host"/> on <paramref name="port"/> in <paramref name="org"/>, or null.</summary>
    public async Task<InternalDestination?> FindAsync(OrgId org, string host, int port, CancellationToken ct)
    {
        // Normalised as InternalDestination.Of normalised the entry's, so two spellings of one host find one entry, and nothing else does.
        if (GuardedConnector.NormaliseHost(host) is not { } normal) return null;
        return await q.Query<InternalDestination>()
            .Where(d => d.OrgId == org.Value && d.Host == normal && d.Port == port)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>The org's entries, by host (ordinal) and port.</summary>
    public async Task<IReadOnlyList<InternalDestination>> ListAsync(OrgId org, CancellationToken ct)
    {
        var entries = await q.Query<InternalDestination>().Where(d => d.OrgId == org.Value).ToListAsync(ct);
        // Sorted here, by character value, rather than by the database's collation; an org has a handful.
        return [.. entries.OrderBy(d => d.Host, StringComparer.Ordinal).ThenBy(d => d.Port)];
    }
}
