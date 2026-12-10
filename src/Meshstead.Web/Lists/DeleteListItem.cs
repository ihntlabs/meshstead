using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public static class DeleteListItemEndpoint
{
    public sealed record PreparedDelete(ListAccess.LoadedList Loaded, Guid ItemId);

    public static async Task<(ProblemDetails, PreparedDelete?)> LoadAsync(
        Guid listId,
        Guid itemId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, loaded) = await ListAccess.LoadForWriteAsync(listId, caller, session, snapshots, ct);
        if (loaded is null) return (problem, null);

        if (loaded.List.Items.All(i => i.Id != itemId))
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, new PreparedDelete(loaded, itemId));
    }

    [WolverineDelete("/api/lists/{listId:guid}/items/{itemId:guid}")]
    public static (SharedListDetailView, Update<SharedList>, ListChangedNotice) Delete(
        [NotBody] Person caller,
        [NotBody] PreparedDelete prepared,
        TimeProvider clock)
    {
        var list = prepared.Loaded.List;
        list.Items.RemoveAll(i => i.Id == prepared.ItemId);
        list.UpdatedAt = clock.GetUtcNow();

        return (
            ListViewSupport.ToDetail(list, prepared.Loaded.Room, prepared.Loaded.Authors),
            Storage.Update(list),
            new ListChangedNotice(list.OrgId, list.Id, ListChangeKinds.Updated));
    }
}
