using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lists;

public static class ListAccess
{
    public sealed record LoadedList(
        SharedList List,
        Room? Room,
        IReadOnlyDictionary<Guid, string> Authors);

    public static async Task<(ProblemDetails, LoadedList?)> LoadForWriteAsync(
        Guid listId,
        Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var list = await ListStore.LoadForViewerAsync(session, listId, caller.OrgId, new PersonId(caller.Id), org, ct);
        if (list is null) return (Refusals.NotFound(), null);

        var (_, roomId) = ListViewSupport.ParseScope(list);
        Room? room = null;
        if (roomId is { } rid)
        {
            room = await session.LoadAsync<Room>(rid, ct);
            if (room is null || room.Gone || room.OrgId != caller.OrgId)
                return (Refusals.NotFound(), null);
            if (room.Archived)
                return (Refusals.Conflict("This room is archived."), null);
        }

        var authorIds = list.Items.Select(i => i.AddedBy).Where(id => id != Guid.Empty).Append(caller.Id).Distinct().ToArray();
        var authors = authorIds.Length > 0
            ? (await session.LoadManyAsync<Person>(ct, authorIds)).ToDictionary(p => p.Id, p => p.DisplayName)
            : new Dictionary<Guid, string>();

        return (WolverineContinue.NoProblems, new LoadedList(list, room, authors));
    }
}
