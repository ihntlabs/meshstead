using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public sealed record UpdateListItemInput(string? Text = null, bool? Done = null);

public static class UpdateListItemEndpoint
{
    public sealed record PreparedUpdate(ListAccess.LoadedList Loaded, Guid ItemId, string? Text, bool? Done);

    public static async Task<(ProblemDetails, PreparedUpdate?)> LoadAsync(
        Guid listId,
        Guid itemId,
        UpdateListItemInput cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, loaded) = await ListAccess.LoadForWriteAsync(listId, caller, session, snapshots, ct);
        if (loaded is null) return (problem, null);

        if (loaded.List.Items.All(i => i.Id != itemId))
            return (Refusals.NotFound(), null);

        if (cmd is null || (cmd.Text is null && cmd.Done is null))
            return (Refusals.BadRequest("Provide text or done state to update."), null);

        string? text = null;
        if (cmd.Text is not null)
        {
            text = cmd.Text.Trim();
            if (text.Length == 0)
                return (Refusals.BadRequest("Item text cannot be blank."), null);
            if (text.Length > ListStore.MaxItemChars)
                return (Refusals.BadRequest($"An item can be at most {ListStore.MaxItemChars} characters."), null);
        }

        return (WolverineContinue.NoProblems, new PreparedUpdate(loaded, itemId, text, cmd.Done));
    }

    [WolverinePatch("/api/lists/{listId:guid}/items/{itemId:guid}")]
    public static (SharedListDetailView, Update<SharedList>, ListChangedNotice) Patch(
        UpdateListItemInput cmd,
        [NotBody] Person caller,
        [NotBody] PreparedUpdate prepared,
        TimeProvider clock)
    {
        var list = prepared.Loaded.List;
        var item = list.Items.First(i => i.Id == prepared.ItemId);
        if (prepared.Text is not null) item.Text = prepared.Text;
        if (prepared.Done is { } done) item.Done = done;
        list.UpdatedAt = clock.GetUtcNow();

        return (
            ListViewSupport.ToDetail(list, prepared.Loaded.Room, prepared.Loaded.Authors),
            Storage.Update(list),
            new ListChangedNotice(list.OrgId, list.Id, ListChangeKinds.Updated));
    }
}
