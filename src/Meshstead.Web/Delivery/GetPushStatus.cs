using Marten;
using Meshstead.Delivery;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Delivery;

public static class GetPushStatusEndpoint
{
    public static async Task<PushStatusView> LoadAsync([NotBody] Person caller, IQuerySession session, VapidKeyStore vapidKeys, CancellationToken ct)
    {
        var keys = await vapidKeys.GetOrCreateAsync(ct);
        var devices = await session.Query<PushDevice>()
            .Where(d => d.OrgId == caller.OrgId && d.PersonId == caller.Id)
            .OrderByDescending(d => d.AddedAt)
            .ToListAsync(ct);
        return new PushStatusView(keys.PublicKey, [.. devices.Select(PushDeviceView.Of)]);
    }

    [WolverineGet("/api/me/push")]
    public static PushStatusView Get([NotBody] PushStatusView view) => view;
}
