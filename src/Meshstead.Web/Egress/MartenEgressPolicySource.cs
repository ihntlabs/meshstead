using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Web.Egress;

/// <summary>
/// The egress gate's policy from the stored <see cref="Organization"/> and <see cref="Room"/>, read in one round trip of its own query
/// session (a singleton: the singleton <see cref="EgressWindows"/> reads it once per command window). Network is on for the org unless an
/// admin turned it off (<see cref="Organization.WorkspaceNetworkOff"/>, so an org stored before the field is on); the room is a private
/// chat when its kind is <see cref="RoomKind.Private"/>. A missing org, a missing or deleted room, or a room of another org reads as
/// <see cref="EgressPolicy.Off"/>. <c>RoomOn</c> is false until rooms have a switch of their own.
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
        if (o is null || r is null || r.OrgId != o.Id || r.Gone) return EgressPolicy.Off;
        return new EgressPolicy(OrgOn: !o.WorkspaceNetworkOff, PrivateRoom: r.Kind == RoomKind.Private, RoomOn: false);
    }
}
