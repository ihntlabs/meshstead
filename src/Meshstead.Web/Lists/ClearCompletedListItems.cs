using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public static class ClearCompletedListItemsEndpoint
{
    public static Task<(ProblemDetails, ListAccess.LoadedList?)> LoadAsync(
        Guid listId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        ListAccess.LoadForWriteAsync(listId, caller, session, snapshots, ct);

    [WolverinePost("/api/lists/{listId:guid}/clear-completed")]
    public static (SharedListDetailView, IStorageAction<SharedList>, ListChangedNotice?) Post(
        [NotBody] Person caller,
        [NotBody] ListAccess.LoadedList loaded,
        TimeProvider clock)
    {
        var list = loaded.List;
        var removed = list.Items.RemoveAll(i => i.Done);
        if (removed == 0)
        {
            return (
                ListViewSupport.ToDetail(list, loaded.Room, loaded.Authors),
                Storage.Nothing<SharedList>(),
                null);
        }

        list.UpdatedAt = clock.GetUtcNow();
        return (
            ListViewSupport.ToDetail(list, loaded.Room, loaded.Authors),
            Storage.Update(list),
            new ListChangedNotice(list.OrgId, list.Id, ListChangeKinds.Updated));
    }
}
