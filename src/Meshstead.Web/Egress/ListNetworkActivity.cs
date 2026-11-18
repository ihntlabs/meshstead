using Meshstead.Orgs;
using Meshstead.Tools;
using Wolverine.Http;

namespace Meshstead.Web.Egress;

public static class ListNetworkActivityEndpoint
{
    /// <summary>
    /// What the caller may read (<see cref="NetworkUseStore.ListAsync"/>, the only reader of the rows), against the org as it is now.
    /// The caller is the caller middleware's (<c>[NotBody] Person caller</c>). No gate beyond signing in: every person of the org has a
    /// page, of what they may see, and an admin's is the same page as a member's.
    /// </summary>
    public static async Task<NetworkUsePage> LoadAsync([NotBody] Person caller, NetworkUseStore network, IOrgSnapshotSource snapshots, CancellationToken ct) =>
        await network.ListAsync(new PersonId(caller.Id), await snapshots.GetAsync(new OrgId(caller.OrgId), ct), ct);

    /// <summary>
    /// The caller's network activity, newest first, one block per command: when, which agent, whose workspace, the chat's id and the
    /// hosts it connected to. Ids only: no chat title, no room name. A row the caller may not read is not in the answer, as if it did not
    /// exist. No parameters.
    /// </summary>
    [WolverineGet("/api/network-activity")]
    public static NetworkActivity Get([NotBody] NetworkUsePage page) => NetworkActivityView.Of(page);
}
