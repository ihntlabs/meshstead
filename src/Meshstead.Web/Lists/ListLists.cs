using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Http;

namespace Meshstead.Web.Lists;

public static class ListListsEndpoint
{
    public static async Task<IReadOnlyList<SharedListSummaryView>> LoadAsync(
        Guid? roomId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var lists = await ListStore.VisibleForViewerAsync(session, caller.OrgId, new PersonId(caller.Id), org, ct);
        if (roomId is { } rid)
        {
            var roomScope = Scope.Room(new RoomId(rid)).ToString();
            lists = [.. lists.Where(l => string.Equals(l.Scope, roomScope, StringComparison.Ordinal))];
        }

        var roomIds = lists
            .Select(l => ListViewSupport.ParseScope(l).RoomId)
            .OfType<Guid>()
            .Distinct()
            .ToArray();
        var rooms = roomIds.Length > 0
            ? (await session.LoadManyAsync<Room>(ct, roomIds)).ToDictionary(r => r.Id)
            : new Dictionary<Guid, Room>();

        return [.. lists.Select(l => ListViewSupport.ToSummary(l, rooms))];
    }

    [WolverineGet("/api/lists")]
    public static IReadOnlyList<SharedListSummaryView> Get(
        [NotBody] IReadOnlyList<SharedListSummaryView> lists) => lists;
}
