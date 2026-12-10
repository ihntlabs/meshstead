using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public sealed record AddListItemInput(string Text);

public static class AddListItemEndpoint
{
    public sealed record PreparedAdd(ListAccess.LoadedList Loaded, string Text);

    public static async Task<(ProblemDetails, PreparedAdd?)> LoadAsync(
        Guid listId,
        AddListItemInput cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, loaded) = await ListAccess.LoadForWriteAsync(listId, caller, session, snapshots, ct);
        if (loaded is null) return (problem, null);

        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Text))
            return (Refusals.BadRequest("Item text is required."), null);

        var text = cmd.Text.Trim();
        if (text.Length > ListStore.MaxItemChars)
            return (Refusals.BadRequest($"An item can be at most {ListStore.MaxItemChars} characters."), null);

        if (loaded.List.Items.Count >= ListStore.MaxItemsPerList)
            return (Refusals.Conflict($"A list can hold at most {ListStore.MaxItemsPerList} items."), null);

        return (WolverineContinue.NoProblems, new PreparedAdd(loaded, text));
    }

    [WolverinePost("/api/lists/{listId:guid}/items")]
    public static (SharedListDetailView, Update<SharedList>, ListChangedNotice) Post(
        AddListItemInput cmd,
        [NotBody] Person caller,
        [NotBody] PreparedAdd prepared,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var list = prepared.Loaded.List;
        foreach (var existing in list.Items)
        {
            if (existing.Id == Guid.Empty) existing.Id = Guid.NewGuid();
        }
        list.Items.Add(new ListItem
        {
            Id = Guid.NewGuid(),
            Text = prepared.Text,
            Done = false,
            AddedAt = now,
            AddedBy = caller.Id,
        });
        list.UpdatedAt = now;

        return (
            ListViewSupport.ToDetail(list, prepared.Loaded.Room, prepared.Loaded.Authors),
            Storage.Update(list),
            new ListChangedNotice(list.OrgId, list.Id, ListChangeKinds.Updated));
    }
}
