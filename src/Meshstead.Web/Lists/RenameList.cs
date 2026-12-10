using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Tools;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public sealed record RenameListInput(string Name);

public static class RenameListEndpoint
{
    public sealed record PreparedRename(ListAccess.LoadedList Loaded, string Name, string NameKey);

    public static async Task<(ProblemDetails, PreparedRename?)> LoadAsync(
        Guid listId,
        RenameListInput cmd,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (problem, loaded) = await ListAccess.LoadForWriteAsync(listId, caller, session, snapshots, ct);
        if (loaded is null) return (problem, null);

        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Name))
            return (Refusals.BadRequest("List name is required."), null);

        var name = cmd.Name.Trim();
        if (name.Length > ListStore.MaxNameChars)
            return (Refusals.BadRequest($"A list name can be at most {ListStore.MaxNameChars} characters."), null);

        var key = ListStore.KeyFor(name);
        if (await ListStore.NameExistsInScopeAsync(session, caller.OrgId, loaded.List.Scope, key, loaded.List.Id, ct))
            return (Refusals.Conflict($"A list named “{name}” already exists in this scope."), null);

        return (WolverineContinue.NoProblems, new PreparedRename(loaded, name, key));
    }

    [WolverinePatch("/api/lists/{listId:guid}")]
    public static (SharedListDetailView, Update<SharedList>, ListChangedNotice) Patch(
        RenameListInput cmd,
        [NotBody] Person caller,
        [NotBody] PreparedRename prepared,
        TimeProvider clock)
    {
        var list = prepared.Loaded.List;
        list.Name = prepared.Name;
        list.NameKey = prepared.NameKey;
        list.UpdatedAt = clock.GetUtcNow();
        return (
            ListViewSupport.ToDetail(list, prepared.Loaded.Room, prepared.Loaded.Authors),
            Storage.Update(list),
            new ListChangedNotice(list.OrgId, list.Id, ListChangeKinds.Updated));
    }
}
