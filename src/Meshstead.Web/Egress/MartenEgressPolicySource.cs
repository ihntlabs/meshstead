using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Web.Egress;

/// <summary>
/// The egress gate's policy from the stored <see cref="Organization"/> and <see cref="Room"/>, read in one round trip of its own query
/// session (a singleton: the singleton <see cref="EgressWindows"/> reads it once per command window). Network is on for the org unless an
/// admin turned it off (<see cref="Organization.WorkspaceNetworkOff"/>, so an org stored before the field is on), for a private chat and
/// a shared room alike: the room's kind is not read. A missing org, a missing or deleted room, or a room of another org reads as
/// <see cref="EgressPolicy.Off"/>.
/// </summary>
public sealed class MartenEgressPolicySource(IDocumentStore store) : IEgressPolicySource
{
    public async Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(org.Value);
        var roomRead = batch.Load<Room>(room.Value);
        await batch.Execute(ct);
        var (o, r) = (await orgRead, await roomRead);
        if (o is null || r is null || r.OrgId != o.Id || r.Gone || o.WorkspaceNetworkOff) return EgressPolicy.Off;
        var destinations = await LoadDestinationsAsync(session, org, ct);
        if (o.WorkspaceNetworkRestricted)
            return EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns(o.WorkspaceNetworkPresets, o.WorkspaceNetworkAllowedHosts), destinations);
        return new EgressPolicy(OrgOn: true, Destinations: destinations);
    }

    public async Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var o = await session.LoadAsync<Organization>(org.Value, ct);
        if (o is null || o.WorkspaceNetworkOff) return EgressPolicy.Off;
        var destinations = await LoadDestinationsAsync(session, org, ct);
        if (o.WorkspaceNetworkRestricted)
            return EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns(o.WorkspaceNetworkPresets, o.WorkspaceNetworkAllowedHosts), destinations);
        return new EgressPolicy(OrgOn: true, Destinations: destinations);
    }

    private static async Task<IReadOnlyDictionary<(string Host, int Port), ApprovedDestination?>?> LoadDestinationsAsync(
        IQuerySession session, OrgId org, CancellationToken ct)
    {
        var entries = await new InternalDestinations(session).ListAsync(org, ct);
        if (entries.Count == 0) return null;
        var map = new Dictionary<(string Host, int Port), ApprovedDestination?>(entries.Count);
        foreach (var e in entries)
            map[(e.Host, e.Port)] = e.Addresses.Count > 0 ? ApprovedDestination.Of(e) : null;
        return map;
    }
}
