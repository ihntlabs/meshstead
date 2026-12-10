using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Lists;

public static class DeleteListEndpoint
{
    public static Task<(ProblemDetails, ListAccess.LoadedList?)> LoadAsync(
        Guid listId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct) =>
        ListAccess.LoadForWriteAsync(listId, caller, session, snapshots, ct);

    [WolverineDelete("/api/lists/{listId:guid}")]
    [EmptyResponse]
    public static (Delete<Meshstead.Tools.SharedList>, ListChangedNotice) Delete(
        [NotBody] Person caller,
        [NotBody] ListAccess.LoadedList loaded) =>
        (Storage.Delete(loaded.List),
         new ListChangedNotice(loaded.List.OrgId, loaded.List.Id, Meshstead.Tools.ListChangeKinds.Deleted));
}
