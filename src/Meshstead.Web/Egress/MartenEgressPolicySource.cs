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
        if (o.WorkspaceNetworkRestricted)
            return EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns(o.WorkspaceNetworkPresets, o.WorkspaceNetworkAllowedHosts));
        return new EgressPolicy(OrgOn: true);
    }

    public async Task<EgressPolicy> ReadForOrgAsync(OrgId org, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var o = await session.LoadAsync<Organization>(org.Value, ct);
        if (o is null || o.WorkspaceNetworkOff) return EgressPolicy.Off;
        if (o.WorkspaceNetworkRestricted)
            return EgressPolicy.Restricted(WorkspaceNetworkAllowlist.EffectivePatterns(o.WorkspaceNetworkPresets, o.WorkspaceNetworkAllowedHosts));
        return new EgressPolicy(OrgOn: true);
    }
}
